using SQLite;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace hajk.Data
{
    /// <summary>Persistent cache for deterministic 3D route preparation results.</summary>
    public static class ThreeDPreflightCache
    {
        private sealed class CacheRow
        {
            [PrimaryKey]
            public string Key { get; set; } = string.Empty;
            public string Payload { get; set; } = string.Empty;
        }

        private static readonly object Sync = new();
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };
        private static SQLiteConnection? _database;
        private static string DatabasePath => Path.Combine(Fragment_Preferences.LiveData, "3d_preflight_cache.sqlite");

        private static SQLiteConnection Open()
        {
            Directory.CreateDirectory(Fragment_Preferences.LiveData);
            if (_database == null)
            {
                _database = new SQLiteConnection(DatabasePath);
                _database.CreateTable<CacheRow>();
            }
            return _database;
        }

        public static T? Get<T>(string key) where T : class
        {
            lock (Sync)
            {
                try
                {
                    CacheRow? row = Open().Find<CacheRow>(key);
                    return row == null ? null : JsonSerializer.Deserialize<T>(row.Payload, JsonOptions);
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "3D preflight cache read failed for {CacheKey}", key);
                    return null;
                }
            }
        }

        public static void Put<T>(string key, T value)
        {
            lock (Sync)
            {
                try
                {
                    Open().InsertOrReplace(new CacheRow
                    {
                        Key = key,
                        Payload = JsonSerializer.Serialize(value, JsonOptions)
                    });
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "3D preflight cache write failed for {CacheKey}", key);
                }
            }
        }

        /// <summary>The start of every key. Change it when what is cached changes.</summary>
        public const string KeyVersion = "3d-preflight-v3";

        /// <summary>
        /// Removes what can't be used any more: the other entries of the route or track, and the entries with the previous kind of key.
        /// </summary>
        /// <param name="keepKey">The entry to keep. Empty: the route or track is deleted, all its entries are removed.</param>
        public static void RemoveOtherEntries(int routeId, string keepKey)
        {
            lock (Sync)
            {
                try
                {
                    Open().Execute($"DELETE FROM {nameof(CacheRow)} WHERE (instr(Key, ?) = 1 AND Key <> ?) OR instr(Key, '3d-preflight-v2|') = 1",
                        $"{KeyVersion}|{routeId}|", keepKey);
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "3D preflight cache clean-up failed");
                }
            }
        }
    }

    public sealed class ThreeDPreflightCachePayload
    {
        public string Name { get; set; } = string.Empty;
        public int RouteId { get; set; }
        public int GpxType { get; set; }
        public List<List<ThreeDPreflightPoint>> Segments { get; set; } = new();
        public double[] Bounds { get; set; } = Array.Empty<double>();
        public int PointCount { get; set; }
        public int GpxElevationCount { get; set; }
        public double MaximumAbsoluteLatitude { get; set; }
        public double MinX { get; set; }
        public double MinY { get; set; }
        public double MaxX { get; set; }
        public double MaxY { get; set; }
        public double[] XCoordinates { get; set; } = Array.Empty<double>();
        public double[] ZCoordinates { get; set; } = Array.Empty<double>();
        public float[] Heights { get; set; } = Array.Empty<float>();
        public List<int[]> MapTilesZoom14 { get; set; } = new();
        public List<int[]> MapTilesZoom15 { get; set; } = new();
        public List<int[]> MapTilesZoom16 { get; set; } = new();
        public List<int[]> MissingElevationTiles { get; set; } = new();
        public List<int[]> CorruptElevationTiles { get; set; } = new();
        public List<int[]> OpenedElevationTiles { get; set; } = new();
        public int MissingElevationTileCount { get; set; }
        public int CorruptElevationTileCount { get; set; }
        public List<ThreeDPreflightRouteSegment>? RouteGeometrySegments { get; set; }
        public int RouteGeometryPointCount { get; set; }
        public int RouteTerrainElevationCount { get; set; }
        public int RouteInterpolatedElevationCount { get; set; }
        public int RouteSurfaceCorrectionCount { get; set; }
    }

    public sealed class ThreeDPreflightPoint
    {
        public double Latitude { get; set; }
        public double Longitude { get; set; }
        public double? Elevation { get; set; }
    }
}

namespace hajk.Data
{
    public sealed class ThreeDPreflightRouteSegment
    {
        public float[] coordinates { get; set; } = Array.Empty<float>();
    }
}
