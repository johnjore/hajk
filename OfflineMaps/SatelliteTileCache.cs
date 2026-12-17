using hajk.Models;
using Serilog;
using SQLite;
using SharpGPX;
using System.Globalization;

namespace hajk
{
    /// <summary>Provider-isolated Mapbox satellite imagery cache for offline routes and the 3D viewer.</summary>
    internal static class SatelliteTileCache
    {
        // Keep satellite providers in separate MBTiles files; rendered Mapbox styles use Mapbox.mbtiles.
        internal const string MapboxDatabaseFileName = "MapboxSatellite.mbtiles";
        internal const string DownloadPreferenceKey = "DownloadMapboxSatellite";
        internal const string UseMapboxSatellitePreferenceKey = "ThreeDMapSatellite";
        internal static bool HasMapboxToken => !string.IsNullOrWhiteSpace(GetMapboxToken());
        internal static bool IsSatelliteOnlyOfflineSource =>
            Preferences.Get(DownloadPreferenceKey, false) &&
            TileCache.GetBrowseSourceName().Equals(TileCache.OpenStreetMapSourceName, StringComparison.OrdinalIgnoreCase);

        private static string GetMapboxToken() =>
            Preferences.Get(Fragment_Preferences.MapboxTokenPreferenceKey, string.Empty);
        private const int MinZoom = TileCache.ThreeDDetailZoom;
        private const int MaxZoom = TileCache.ThreeDHighZoom;
        private const int CacheMaxAgeDays = 30;
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };
        private static readonly SemaphoreSlim DownloadLimit = new(6);
        private static readonly object DatabaseSync = new();

        internal static bool IsValidJpeg(byte[]? data) =>
            data is { Length: >= 4 } && data[0] == 0xFF && data[1] == 0xD8 &&
            data[2] == 0xFF && data[^2] == 0xFF && data[^1] == 0xD9;

        /// <summary>Removes expired imagery before it can be used by the 3D renderer.</summary>
        internal static void PurgeExpiredTiles()
        {
            string databasePath = Path.Combine(Fragment_Preferences.MapFolder, MapboxDatabaseFileName);
            if (!File.Exists(databasePath))
                return;

            try
            {
                using var database = new SQLiteConnection(databasePath,
                    SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex, true);
                lock (DatabaseSync)
                {
                    int deleted = DeleteExpiredTiles(database);
                    if (deleted > 0)
                        Log.Information("Removed {ExpiredTileCount} expired Mapbox satellite tiles", deleted);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Unable to remove expired Mapbox satellite tiles");
            }
        }

        private static int DeleteExpiredTiles(SQLiteConnection database) =>
            database.Execute("DELETE FROM tiles WHERE createDate <= ?", DateTime.UtcNow.AddDays(-CacheMaxAgeDays));

        private static async Task<bool> EnsureTilesAsync(
            IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> routeSegments,
            int zoom, Action<int>? progress = null, bool missingOnly = false)
        {
            if (zoom < MinZoom || zoom > MaxZoom || routeSegments.Count == 0)
                return false;

            string token = GetMapboxToken();
            if (string.IsNullOrWhiteSpace(token))
            {
                Log.Warning("Mapbox satellite download requires the shared Mapbox token in Map Tile Sources settings");
                return false;
            }

            string folder = Fragment_Preferences.MapFolder;
            Directory.CreateDirectory(folder);
            string databasePath = Path.Combine(folder, MapboxDatabaseFileName);

            using var database = new SQLiteConnection(databasePath,
                SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex, true);
            lock (DatabaseSync)
            {
                database.CreateTable<MbTilesMetadata>();
                database.CreateTable<MapTile>();
                database.CreateIndex("satellite_tile_index", "tiles",
                    new[] { "zoom_level", "tile_column", "tile_row" }, true);
                string appName = Android.App.Application.Context.GetString(Resource.String.app_name);
                foreach (var metadata in new[]
                {
                    new MbTilesMetadata { Name = "name", Value = appName + " Mapbox Satellite" },
                    new MbTilesMetadata { Name = "format", Value = "jpg" },
                    new MbTilesMetadata { Name = "bounds", Value = "-180.0,-90.0,180.0,90.0" },
                    new MbTilesMetadata { Name = "center", Value = "0,0,15" },
                    new MbTilesMetadata { Name = "minzoom", Value = MinZoom.ToString(CultureInfo.InvariantCulture) },
                    new MbTilesMetadata { Name = "maxzoom", Value = MaxZoom.ToString(CultureInfo.InvariantCulture) },
                    new MbTilesMetadata { Name = "attribution", Value = "© Mapbox © Maxar" },
                    new MbTilesMetadata { Name = "description", Value = "Mapbox satellite imagery" },
                    new MbTilesMetadata { Name = "type", Value = "baselayer" },
                    new MbTilesMetadata { Name = "version", Value = "1" }
                })
                    database.InsertOrReplace(metadata);

                int expiredTiles = DeleteExpiredTiles(database);
                if (expiredTiles > 0)
                    Log.Information("Removed {ExpiredTileCount} expired Mapbox satellite tiles", expiredTiles);
            }

            var coordinates = TileCache.GetCorridorTileCoordinates(
                routeSegments, zoom, TileCache.ThreeDCorridorRadiusMeters);
            int cached = 0;
            int downloaded = 0;
            int failed = 0;
            int completed = 0;
            if (coordinates.Count == 0)
            {
                progress?.Invoke(100);
                return true;
            }

            var tasks = coordinates.Select(async coordinate =>
            {
                await DownloadLimit.WaitAsync();
                try
                {
                    int tmsY = TileCache.OsmToTms(zoom, coordinate.Y);
                    MapTile? existing;
                    lock (DatabaseSync)
                    {
                        existing = database.Query<MapTile>(
                            "SELECT * FROM tiles WHERE zoom_level = ? AND tile_column = ? AND tile_row = ?",
                            zoom, coordinate.X, tmsY).FirstOrDefault();
                    }

                    if (missingOnly
                        ? existing != null
                        : existing?.TileData is { } cachedData && IsValidJpeg(cachedData) &&
                          (DateTime.UtcNow - existing.CreateDate).TotalDays < CacheMaxAgeDays)
                    {
                        Interlocked.Increment(ref cached);
                        return;
                    }

                    string url = string.Format(CultureInfo.InvariantCulture,
                        "https://api.mapbox.com/v4/mapbox.satellite/{0}/{1}/{2}.jpg90?access_token={3}",
                        zoom, coordinate.X, coordinate.Y, Uri.EscapeDataString(token));
                    byte[] bytes = Array.Empty<byte>();
                    Exception? downloadFailure = null;
                    for (int attempt = 1; attempt <= 3; attempt++)
                    {
                        try
                        {
                            using var response = await Http.GetAsync(url);
                            if (!response.IsSuccessStatusCode)
                            {
                                string body = await response.Content.ReadAsStringAsync();
                                if (body.Length > 300) body = body[..300];
                                var requestFailure = new HttpRequestException(
                                    $"Mapbox returned HTTP {(int)response.StatusCode} ({response.StatusCode}): {body}",
                                    null, response.StatusCode);
                                if ((int)response.StatusCode != 429 && (int)response.StatusCode < 500)
                                    throw requestFailure;
                                downloadFailure = requestFailure;
                            }
                            else
                            {
                                bytes = await response.Content.ReadAsByteArrayAsync();
                                if (!IsValidJpeg(bytes))
                                    throw new InvalidDataException(
                                        $"Mapbox returned {response.Content.Headers.ContentType} with {bytes.Length} bytes, not a JPEG tile");
                                downloadFailure = null;
                                break;
                            }
                        }
                        catch (HttpRequestException ex) when (
                            attempt < 3 && (ex.StatusCode == null || ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests ||
                            (int)ex.StatusCode >= 500))
                        {
                            downloadFailure = ex;
                        }
                        catch (TaskCanceledException ex) when (attempt < 3)
                        {
                            downloadFailure = ex;
                        }
                        catch (IOException ex) when (attempt < 3)
                        {
                            downloadFailure = ex;
                        }

                        if (downloadFailure != null && attempt < 3)
                            await Task.Delay(TimeSpan.FromSeconds(attempt * 2));
                    }

                    if (downloadFailure != null)
                        throw downloadFailure;
                    if (bytes.Length == 0)
                        throw new InvalidDataException("Mapbox returned an empty satellite tile.");

                    lock (DatabaseSync)
                    {
                        // Another offline-map operation may have completed this tile while
                        // the HTTP request was in flight. Recheck before inserting so the
                        // unique tile-coordinate index remains valid across concurrent saves.
                        MapTile? saved = database.Query<MapTile>(
                            "SELECT * FROM tiles WHERE zoom_level = ? AND tile_column = ? AND tile_row = ?",
                            zoom, coordinate.X, tmsY).FirstOrDefault();

                        if (missingOnly
                            ? saved != null
                            : saved?.TileData is { } savedData && IsValidJpeg(savedData) &&
                              (DateTime.UtcNow - saved.CreateDate).TotalDays < CacheMaxAgeDays)
                        {
                            Interlocked.Increment(ref cached);
                            return;
                        }

                        var tile = saved ?? new MapTile
                        {
                            ZoomLevel = zoom,
                            TileColumn = coordinate.X,
                            TileRow = tmsY
                        };
                        tile.TileData = bytes;
                        tile.CreateDate = DateTime.UtcNow;

                        // Insert omits the unset auto-increment key. Update retains the
                        // existing row ID; InsertOrReplace can overwrite another new tile.
                        int rowsWritten = saved == null
                            ? database.Insert(tile)
                            : database.Update(tile);
                        if (rowsWritten != 1)
                            throw new IOException($"SQLite wrote {rowsWritten} rows for satellite tile {zoom}/{coordinate.X}/{coordinate.Y}.");

                        MapTile? verified = database.Query<MapTile>(
                            "SELECT * FROM tiles WHERE zoom_level = ? AND tile_column = ? AND tile_row = ?",
                            zoom, coordinate.X, tmsY).FirstOrDefault();
                        if (verified?.TileData is not { } verifiedData || !IsValidJpeg(verifiedData))
                            throw new IOException($"Satellite tile {zoom}/{coordinate.X}/{coordinate.Y} could not be verified after writing to MBTiles.");
                    }
                    Interlocked.Increment(ref downloaded);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    Log.Warning(ex, "Satellite tile download failed for {Zoom}/{X}/{Y}", zoom, coordinate.X, coordinate.Y);
                }
                finally
                {
                    DownloadLimit.Release();
                    int completedCount = Interlocked.Increment(ref completed);
                    try
                    {
                        progress?.Invoke(completedCount * 100 / coordinates.Count);
                    }
                    catch (Exception ex)
                    {
                        Log.Debug(ex, "Unable to report Mapbox satellite download progress");
                    }
                }
            });

            await Task.WhenAll(tasks);
            Log.Information(
                "Satellite cache zoom {Zoom}: {TileCount} required; {Cached} fresh JPEGs reused, {Downloaded} downloaded, {Failed} failed; database {Database}",
                zoom, coordinates.Count, cached, downloaded, failed, databasePath);
            return failed == 0;
        }


        /// <summary>
        /// Downloads Mapbox satellite imagery for the 3D corridor of a saved route or track.
        /// Mapbox imagery is stored only in MapboxSatellite.mbtiles, never in a rendered-style
        /// provider's MBTiles database.
        /// </summary>
        internal static Task<bool> EnsureRouteTilesAsync(GpxClass gpx, Action<int>? progress = null) =>
            EnsureRouteTilesAsync(gpx, missingOnly: false, progress);

        /// <summary>Downloads only absent satellite tile records for the 3D route corridor.</summary>
        internal static Task<bool> EnsureMissingRouteTilesAsync(GpxClass gpx, Action<int>? progress = null) =>
            EnsureRouteTilesAsync(gpx, missingOnly: true, progress);

        private static Task<bool> EnsureRouteTilesAsync(
            GpxClass gpx, bool missingOnly, Action<int>? progress)
        {
            var segments = new List<List<(double Latitude, double Longitude, double? Elevation)>>();

            foreach (var route in gpx.Routes)
            {
                var points = route.rtept.Select(point =>
                    (Latitude: (double)point.lat, Longitude: (double)point.lon,
                     Elevation: point.eleSpecified ? (double?)point.ele : null)).ToList();
                if (points.Count >= 2)
                    segments.Add(points);
            }

            foreach (var track in gpx.Tracks)
            {
                foreach (var trackSegment in track.trkseg)
                {
                    var points = trackSegment.trkpt.Select(point =>
                        (Latitude: (double)point.lat, Longitude: (double)point.lon,
                         Elevation: point.eleSpecified ? (double?)point.ele : null)).ToList();
                    if (points.Count >= 2)
                        segments.Add(points);
                }
            }

            return EnsureRouteTilesAsync(segments, missingOnly, progress);
        }

        /// <summary>Downloads only absent satellite tile records for the supplied 3D route segments.</summary>
        internal static Task<bool> EnsureMissingRouteTilesAsync(
            IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> routeSegments,
            Action<int>? progress = null) =>
            EnsureRouteTilesAsync(routeSegments, missingOnly: true, progress);

        private static async Task<bool> EnsureRouteTilesAsync(
            IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> segments,
            bool missingOnly, Action<int>? progress)
        {
            if (segments.Count == 0)
            {
                Log.Warning("Mapbox satellite download skipped: route or track has no segments with at least two points");
                return false;
            }

            bool zoom15Complete = await EnsureTilesAsync(segments, MinZoom,
                percent => progress?.Invoke(percent / 2), missingOnly);
            bool zoom16Complete = await EnsureTilesAsync(segments, MaxZoom,
                percent => progress?.Invoke(50 + percent / 2), missingOnly);
            progress?.Invoke(100);
            return zoom15Complete && zoom16Complete;
        }

    }
}
