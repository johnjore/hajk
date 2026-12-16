using hajk.Models;
using Mapsui.Projections;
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
        private const int MinZoom = 15;
        private const int MaxZoom = 16;
        private const int CacheMaxAgeDays = 30;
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
            {
                Log.Warning("Mapbox satellite download requires the shared Mapbox token in Map Tile Sources settings");
                return false;
            }

            string folder = Fragment_Preferences.MapFolder;
            Directory.CreateDirectory(folder);
            string databasePath = Path.Combine(folder, MapboxDatabaseFileName);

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
                new MbTilesMetadata { Name = "description", Value = "Mapbox satellite imagery" },
                new MbTilesMetadata { Name = "type", Value = "baselayer" },
                new MbTilesMetadata { Name = "version", Value = "1" }
            })
                database.InsertOrReplace(metadata);

            var coordinates = GetCorridorTileCoordinates(routeSegments, zoom, 3000);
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
                        // InsertOrReplace includes an unset auto-increment primary key in
                        // sqlite-net. New tiles all have Id=0, so each one can replace the
                        // previous tile with Id=0. Insert omits the auto-increment key;
                        // Update preserves the existing row's actual Id.
                        if (existing == null)
                            database.Insert(tile);
                        else
                            database.Update(tile);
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
        internal static async Task<bool> EnsureRouteTilesAsync(GpxClass gpx, Action<int>? progress = null)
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

            if (segments.Count == 0)
            {
                Log.Warning("Mapbox satellite download skipped: route or track has no segments with at least two points");
                return false;
            }

            bool zoom15Complete = await EnsureTilesAsync(segments, 15,
                percent => progress?.Invoke(percent / 2));
            bool zoom16Complete = await EnsureTilesAsync(segments, 16,
                percent => progress?.Invoke(50 + percent / 2));
            progress?.Invoke(100);
            return zoom15Complete && zoom16Complete;
        }

        /// <summary>
        /// Returns the exact XYZ tile coordinates used by the 3D renderer's GPX corridor.
        /// The downloader and renderer must share this calculation so every requested tile
        /// is addressable by the same zoom/X/Y key in the MBTiles cache.
        /// </summary>
        internal static HashSet<(int X, int Y)> GetCorridorTileCoordinates(
            IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> segments,
            int zoom, double radiusMeters)
        {
            var result = new HashSet<(int X, int Y)>();
            if (zoom < MinZoom || zoom > MaxZoom || segments.Count == 0 || radiusMeters < 0)
                return result;

            const double worldSize = 40075016.68557849;
            int tileCount = 1 << zoom;
            double tileSize = worldSize / tileCount;
            double halfWorld = worldSize / 2;

            foreach (var segment in segments)
            {
                for (int i = 1; i < segment.Count; i++)
                {
                    var start = segment[i - 1];
                    var end = segment[i];
                    var (startX, startY) = SphericalMercator.FromLonLat(start.Longitude, start.Latitude);
                    var (endX, endY) = SphericalMercator.FromLonLat(end.Longitude, end.Latitude);

                    double maximumLatitude = Math.Max(Math.Abs(start.Latitude), Math.Abs(end.Latitude));
                    double cosine = Math.Cos(maximumLatitude * Math.PI / 180);
                    if (!double.IsFinite(cosine) || cosine <= 0) continue;
                    double projectedRadius = radiusMeters / cosine;

                    int minTileX = Math.Clamp((int)Math.Floor((Math.Min(startX, endX) - projectedRadius + halfWorld) / tileSize), 0, tileCount - 1);
                    int maxTileX = Math.Clamp((int)Math.Floor((Math.Max(startX, endX) + projectedRadius + halfWorld) / tileSize), 0, tileCount - 1);
                    int minTileY = Math.Clamp((int)Math.Floor((halfWorld - Math.Max(startY, endY) - projectedRadius) / tileSize), 0, tileCount - 1);
                    int maxTileY = Math.Clamp((int)Math.Floor((halfWorld - Math.Min(startY, endY) + projectedRadius) / tileSize), 0, tileCount - 1);

                    for (int tileY = minTileY; tileY <= maxTileY; tileY++)
                    {
                        double tileMaxY = halfWorld - tileY * tileSize;
                        double tileMinY = tileMaxY - tileSize;
                        for (int tileX = minTileX; tileX <= maxTileX; tileX++)
                        {
                            double tileMinX = tileX * tileSize - halfWorld;
                            double tileMaxX = tileMinX + tileSize;
                            if (SegmentWithinDistanceOfRectangle(
                                startX, startY, endX, endY,
                                tileMinX, tileMinY, tileMaxX, tileMaxY,
                                projectedRadius))
                            {
                                result.Add((tileX, tileY));
                            }
                        }
                    }
                }
            }

            return result;
        }

        private static bool SegmentWithinDistanceOfRectangle(
            double x0, double y0, double x1, double y1,
            double minX, double minY, double maxX, double maxY,
            double radius)
        {
            double dx = x1 - x0;
            double dy = y1 - y0;
            double tMin = 0;
            double tMax = 1;

            bool Clip(double p, double q)
            {
                if (Math.Abs(p) < 1e-12) return q >= 0;
                double ratio = q / p;
                if (p < 0)
                {
                    if (ratio > tMax) return false;
                    if (ratio > tMin) tMin = ratio;
                }
                else
                {
                    if (ratio < tMin) return false;
                    if (ratio < tMax) tMax = ratio;
                }

                return true;
            }

            if (Clip(-dx, x0 - minX) &&
                Clip(dx, maxX - x0) &&
                Clip(-dy, y0 - minY) &&
                Clip(dy, maxY - y0))
            {
                return true;
            }

            double radiusSquared = radius * radius;
            if (PointRectangleDistanceSquared(x0, y0, minX, minY, maxX, maxY) <= radiusSquared ||
                PointRectangleDistanceSquared(x1, y1, minX, minY, maxX, maxY) <= radiusSquared)
            {
                return true;
            }

            return PointSegmentDistanceSquared(minX, minY, x0, y0, x1, y1) <= radiusSquared ||
                   PointSegmentDistanceSquared(minX, maxY, x0, y0, x1, y1) <= radiusSquared ||
                   PointSegmentDistanceSquared(maxX, minY, x0, y0, x1, y1) <= radiusSquared ||
                   PointSegmentDistanceSquared(maxX, maxY, x0, y0, x1, y1) <= radiusSquared;
        }

        private static double PointRectangleDistanceSquared(
            double x, double y, double minX, double minY, double maxX, double maxY)
        {
            double dx = x < minX ? minX - x : x > maxX ? x - maxX : 0;
            double dy = y < minY ? minY - y : y > maxY ? y - maxY : 0;
            return dx * dx + dy * dy;
        }

        private static double PointSegmentDistanceSquared(
            double x, double y, double x0, double y0, double x1, double y1)
        {
            double dx = x1 - x0;
            double dy = y1 - y0;
            double lengthSquared = dx * dx + dy * dy;
            double t = lengthSquared > 0
                ? Math.Clamp(((x - x0) * dx + (y - y0) * dy) / lengthSquared, 0, 1)
                : 0;
            double nearestX = x0 + t * dx;
            double nearestY = y0 + t * dy;
            double offsetX = x - nearestX;
            double offsetY = y - nearestY;
            return offsetX * offsetX + offsetY * offsetY;
        }

    }
}
