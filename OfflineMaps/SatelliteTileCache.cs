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

        internal static async Task<bool> EnsureTilesAsync(
            IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> routeSegments,
            int zoom)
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
                new MbTilesMetadata { Name = "format", Value = "png" },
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
            int failed = 0;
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

                    if (existing?.TileData is { Length: > 0 } &&
                        (DateTime.UtcNow - existing.CreateDate).TotalDays < CacheMaxAgeDays)
                        return;

                    string url = string.Format(CultureInfo.InvariantCulture,
                        "https://api.mapbox.com/v4/mapbox.satellite/{0}/{1}/{2}.pngraw?access_token={3}",
                        zoom, coordinate.X, coordinate.Y, Uri.EscapeDataString(token));
                    byte[] bytes = await Http.GetByteArrayAsync(url);
                    if (bytes.Length < 8 || bytes[0] != 0x89 || bytes[1] != 0x50 ||
                        bytes[2] != 0x4E || bytes[3] != 0x47)
                        throw new InvalidDataException("The satellite response was not a PNG tile");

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
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    Log.Warning(ex, "Satellite tile download failed for {Zoom}/{X}/{Y}", zoom, coordinate.X, coordinate.Y);
                }
                finally
                {
                    DownloadLimit.Release();
                }
            });

            await Task.WhenAll(tasks);
            Log.Information("Satellite cache zoom {Zoom}: {TileCount} tiles, {Failed} failed; database {Database}",
                zoom, coordinates.Count, failed, databasePath);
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
