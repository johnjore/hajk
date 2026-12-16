using hajk.Models;
using Mapsui.Projections;
using Serilog;
using SQLite;
using System.Globalization;

namespace hajk
{
    /// <summary>Experimental Mapbox satellite imagery cache used only by the 3D viewer.</summary>
    internal static class SatelliteTileCache
    {
        internal const string DatabaseFileName = "MapboxSatellite.mbtiles";
        private const int MinZoom = 15;
        private const int MaxZoom = 16;
        private const int CacheMaxAgeDays = 30;
        private const double WorldSize = 40075016.68557849;
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };
        private static readonly SemaphoreSlim DownloadLimit = new(6);

        internal static bool IsValidJpeg(byte[]? data) =>
            data is { Length: >= 4 } && data[0] == 0xFF && data[1] == 0xD8 &&
            data[2] == 0xFF && data[^2] == 0xFF && data[^1] == 0xD9;

        internal static async Task<bool> EnsureTilesAsync(
            IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> routeSegments,
            int zoom, Action<int>? progress = null)
        {
            if (zoom < MinZoom || zoom > MaxZoom || routeSegments.Count == 0)
                return false;

            string token = Preferences.Get("MapboxToken", string.Empty);
            if (string.IsNullOrWhiteSpace(token))
                return false;

            string folder = Fragment_Preferences.MapFolder;
            Directory.CreateDirectory(folder);
            string databasePath = Path.Combine(folder, DatabaseFileName);

            using var database = new SQLiteConnection(databasePath,
                SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex, true);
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
                new MbTilesMetadata { Name = "attribution", Value = "© Mapbox" },
                new MbTilesMetadata { Name = "description", Value = "Experimental Mapbox satellite imagery cache" },
                new MbTilesMetadata { Name = "type", Value = "baselayer" },
                new MbTilesMetadata { Name = "version", Value = "1" }
            })
                database.InsertOrReplace(metadata);

            var coordinates = GetCorridorBounds(routeSegments, zoom);
            int cached = 0;
            int downloaded = 0;
            int failed = 0;
            int completed = 0;
            var tasks = coordinates.Select(async coordinate =>
            {
                await DownloadLimit.WaitAsync();
                try
                {
                    int tmsY = TileCache.OsmToTms(zoom, coordinate.Y);
                    MapTile? existing;
                    lock (database)
                    {
                        existing = database.Query<MapTile>(
                            "SELECT * FROM tiles WHERE zoom_level = ? AND tile_column = ? AND tile_row = ?",
                            zoom, coordinate.X, tmsY).FirstOrDefault();
                    }

                    if (existing?.TileData is { } cachedData && IsValidJpeg(cachedData) &&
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

                    var tile = existing ?? new MapTile
                    {
                        ZoomLevel = zoom,
                        TileColumn = coordinate.X,
                        TileRow = tmsY
                    };
                    tile.TileData = bytes;
                    tile.CreateDate = DateTime.UtcNow;
                    lock (database)
                    {
                        database.InsertOrReplace(tile);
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
                    catch (Exception progressException)
                    {
                        Log.Debug(progressException, "Unable to report satellite tile download progress");
                    }
                }
            });

            await Task.WhenAll(tasks);
            Log.Information(
                "Satellite cache zoom {Zoom}: {TileCount} required; {Cached} fresh JPEGs reused, {Downloaded} downloaded, {Failed} failed; database {Database}",
                zoom, coordinates.Count, cached, downloaded, failed, databasePath);
            return failed == 0;
        }

        private static HashSet<(int X, int Y)> GetCorridorBounds(
            IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> segments,
            int zoom)
        {
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            double maxAbsLatitude = 0;
            foreach (var segment in segments)
            {
                foreach (var point in segment)
                {
                    var projected = SphericalMercator.FromLonLat(point.Longitude, point.Latitude);
                    minX = Math.Min(minX, projected.x);
                    minY = Math.Min(minY, projected.y);
                    maxX = Math.Max(maxX, projected.x);
                    maxY = Math.Max(maxY, projected.y);
                    maxAbsLatitude = Math.Max(maxAbsLatitude, Math.Abs(point.Latitude));
                }
            }

            var result = new HashSet<(int X, int Y)>();
            if (!double.IsFinite(minX) || !double.IsFinite(minY))
                return result;

            double cosine = Math.Max(0.08, Math.Cos(Math.Min(maxAbsLatitude, 85) * Math.PI / 180));
            double padding = 3000 / cosine;
            minX -= padding; maxX += padding;
            minY -= padding; maxY += padding;

            int tileCount = 1 << zoom;
            double halfWorld = WorldSize / 2;
            int minTileX = Math.Clamp((int)Math.Floor((minX + halfWorld) / WorldSize * tileCount), 0, tileCount - 1);
            int maxTileX = Math.Clamp((int)Math.Floor((maxX + halfWorld) / WorldSize * tileCount), 0, tileCount - 1);
            int minTileY = Math.Clamp((int)Math.Floor((halfWorld - maxY) / WorldSize * tileCount), 0, tileCount - 1);
            int maxTileY = Math.Clamp((int)Math.Floor((halfWorld - minY) / WorldSize * tileCount), 0, tileCount - 1);

            for (int y = minTileY; y <= maxTileY; y++)
                for (int x = minTileX; x <= maxTileX; x++)
                    result.Add((x, y));

            return result;
        }
    }
}
