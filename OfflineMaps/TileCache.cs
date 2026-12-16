using BruTile;
using Mapsui.Projections;
using BruTile.Cache;
using BruTile.Predefined;
using BruTile.Web;
using hajk.Models;
using Serilog;
using SQLite;
using System.Globalization;

//Based on https://github.com/spaddlewit/MBTilesPersistentCache

namespace hajk
{
    /// <summary>Result of resolving the tile source selected in the preferences into a usable URL.</summary>
    internal enum TileServerStatus
    {
        Available,
        UnknownSource,
        NotConfigured,
        TokenRequired,
    }

    /// <summary>
    /// The tile source selected in the preferences. <paramref name="DisplayName"/> and <paramref name="UrlTemplate"/>
    /// are only meaningful when <paramref name="Status"/> is <see cref="TileServerStatus.Available"/>.
    /// </summary>
    internal readonly record struct TileServerLookup(TileServerStatus Status, string SourceName, string DisplayName, string UrlTemplate);

    internal static class TileCache
    {
        internal const string OpenStreetMapSourceName = "OpenStreetMap";
        internal const string CustomSourceName = "Custom";

        internal const string MbTilesFileExtension = ".mbtiles";
        internal const int ThreeDDetailZoom = 15;
        internal const int ThreeDHighZoom = 16;
        internal const double ThreeDCorridorRadiusMeters = 3000;
        private const string TileFormat = "png";
        private const string UserAgentSuffix = " in Mapsui (walkabout)";
        private const string ApplicationIdPragma = "PRAGMA application_id=0x4d504258;";

        #region Helpers shared with MBTiles.cs and DownloadRasterImageMap.cs

        /// <summary>Gets a string resource, preferring the current activity (it may carry a locale override).</summary>
        internal static string GetString(int resourceId)
        {
            return (Platform.CurrentActivity ?? Platform.AppContext).GetString(resourceId);
        }

        internal static string GetBrowseSourceName()
        {
            return Preferences.Get(GetString(Resource.String.OSM_Browse_Source), Fragment_Preferences.TileBrowseSource);
        }

        /// <summary>Flips the Y coordinate between the OSM (XYZ) and TMS schemes. The operation is its own inverse.</summary>
        internal static int OsmToTms(int zoom, int row)
        {
            return (1 << zoom) - row - 1;
        }

        /// <summary>
        /// Selects XYZ tiles intersecting a metre-radius corridor around the GPX segments.
        /// Downloaders and renderers use this one calculation to keep MBTiles coordinates aligned.
        /// </summary>
        internal static HashSet<(int X, int Y)> GetCorridorTileCoordinates(
            IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> segments,
            int zoom, double radiusMeters)
        {
            var result = new HashSet<(int X, int Y)>();
            if (zoom < Fragment_Preferences.MinZoom || zoom > Fragment_Preferences.MaxZoom ||
                segments.Count == 0 || radiusMeters < 0)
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
                return true;

            double radiusSquared = radius * radius;
            if (PointRectangleDistanceSquared(x0, y0, minX, minY, maxX, maxY) <= radiusSquared ||
                PointRectangleDistanceSquared(x1, y1, minX, minY, maxX, maxY) <= radiusSquared)
                return true;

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

        /// <summary>A tile is stale once it is at least OfflineMaxAge days old.</summary>
        internal static bool IsStale(DateTime createDateUtc)
        {
            return (DateTime.UtcNow - createDateUtc).TotalDays >= Fragment_Preferences.OfflineMaxAge;
        }

        /// <summary>Tiles created after this moment are fresh, tiles created at or before it are stale.</summary>
        internal static DateTime GetFreshnessCutoffUtc()
        {
            return DateTime.UtcNow.AddDays(-Fragment_Preferences.OfflineMaxAge);
        }

        /// <summary>Fills the {z}/{x}/{y} placeholders. <paramref name="y"/> must be the OSM (XYZ) row, not the TMS row.</summary>
        internal static string BuildTileUrl(string urlTemplate, int zoom, int x, int y)
        {
            return urlTemplate
                .Replace("{z}", zoom.ToString(CultureInfo.InvariantCulture))
                .Replace("{x}", x.ToString(CultureInfo.InvariantCulture))
                .Replace("{y}", y.ToString(CultureInfo.InvariantCulture));
        }

        #endregion

        #region Tile source resolution

        /// <summary>Resolves the tile source selected in the preferences into a URL template.</summary>
        internal static TileServerLookup ResolveTileServer()
        {
            string sourceName = GetBrowseSourceName();

            var mapSource = Fragment_Preferences.MapSources.FirstOrDefault(x => x.Name.Equals(sourceName, StringComparison.OrdinalIgnoreCase));
            if (mapSource == null)
            {
                return new TileServerLookup(TileServerStatus.UnknownSource, sourceName, sourceName, string.Empty);
            }

            string displayName = mapSource.DisplayNameResourceId != 0 ? GetString(mapSource.DisplayNameResourceId) : mapSource.Name;

            string urlTemplate;
            if (sourceName.Equals(OpenStreetMapSourceName, StringComparison.OrdinalIgnoreCase))
            {
                urlTemplate = mapSource.BaseUrl;
            }
            else if (sourceName.Equals(CustomSourceName, StringComparison.OrdinalIgnoreCase))
            {
                //For the custom source, BaseUrl and Token are the preference keys holding the user's values
                string url = Preferences.Get(mapSource.BaseUrl, string.Empty);
                string token = Preferences.Get(mapSource.Token, string.Empty);

                if (string.IsNullOrWhiteSpace(url))
                {
                    return new TileServerLookup(TileServerStatus.NotConfigured, sourceName, displayName, string.Empty);
                }

                urlTemplate = url + token;
            }
            else //Mapbox || Thunderforest || Stadia Maps
            {
                string token = Preferences.Get(mapSource.Token, string.Empty);
                if (string.IsNullOrEmpty(token))
                {
                    return new TileServerLookup(TileServerStatus.TokenRequired, sourceName, displayName, string.Empty);
                }

                urlTemplate = mapSource.BaseUrl + token;
            }

            return new TileServerLookup(TileServerStatus.Available, sourceName, displayName, urlTemplate);
        }

        /// <summary>Tells the user (or the log) why the tile source can't be used.</summary>
        internal static async Task ReportUnavailableTileServerAsync(TileServerLookup lookup)
        {
            switch (lookup.Status)
            {
                case TileServerStatus.TokenRequired:
                    await ShowTileServerMessageAsync(Platform.AppContext.GetString(Resource.String.token_required_title), string.Format(Platform.AppContext.GetString(Resource.String.source_requires_token), lookup.DisplayName));
                    break;

                case TileServerStatus.NotConfigured:
                    Log.Error("MapSource '{SourceName}' has no URL configured", lookup.SourceName);
                    await ShowTileServerMessageAsync(Platform.AppContext.GetString(Resource.String.server_required_title), string.Format(Platform.AppContext.GetString(Resource.String.source_requires_server), lookup.DisplayName));
                    break;

                case TileServerStatus.UnknownSource:
                    Log.Error("No MapSource defined for '{SourceName}'", lookup.SourceName);
                    break;
            }
        }

        /// <summary>Shows a message with an Ok button, and completes when it is dismissed. Never throws.</summary>
        private static async Task ShowTileServerMessageAsync(string title, string message)
        {
            try
            {
                await MainThread.InvokeOnMainThreadAsync(async () =>
                {
                    var dialog = new MessageDialog(Platform.CurrentActivity);
                    await dialog.ShowAsync(title, message, Android.Resource.Attribute.DialogIcon, false, MessageDialog.MessageResult.Ok);
                });
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileCache - ShowTileServerMessageAsync()");
            }
        }

        /// <summary>
        /// Gets the URL template to use for bulk downloads, or null (after informing the user, and waiting for the
        /// message to be dismissed) when the selected source can't be used for that. OpenStreetMap does not allow bulk downloading.
        /// </summary>
        internal static async Task<string?> GetBulkDownloadUrlTemplateAsync()
        {
            TileServerLookup server = ResolveTileServer();
            if (server.Status != TileServerStatus.Available)
            {
                await ReportUnavailableTileServerAsync(server);
                return null;
            }

            if (server.SourceName.Equals(OpenStreetMapSourceName, StringComparison.OrdinalIgnoreCase))
            {
                Log.Warning("Can't use OpenStreetMap as a bulk download server");
                await ShowTileServerMessageAsync(Platform.AppContext.GetString(Resource.String.download_not_possible_title), Platform.AppContext.GetString(Resource.String.openstreetmap_bulk_download_message));
                return null;
            }

            return server.UrlTemplate;
        }

        /// <summary>
        /// True when the host is the one of the Custom tile server selected in the preferences. That server may
        /// use a self-signed certificate, so it is the only host allowed to fail certificate validation.
        /// </summary>
        internal static bool IsCustomServerHost(string host)
        {
            TileServerLookup server = ResolveTileServer();
            if (server.Status != TileServerStatus.Available || !server.SourceName.Equals(CustomSourceName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return Uri.TryCreate(BuildTileUrl(server.UrlTemplate, 0, 0, 0), UriKind.Absolute, out Uri? uri)
                && uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase);
        }

        #endregion

        public static ITileSource? CreateTileSource()
        {
            try
            {
                EnsureMapFolderExists();

                TileServerLookup server = ResolveTileServer();
                if (server.Status != TileServerStatus.Available)
                {
                    _ = ReportUnavailableTileServerAsync(server);
                    return null;
                }

                string databasePath = Path.Combine(Fragment_Preferences.MapFolder, server.SourceName + MbTilesFileExtension);
                var cache = new MbTileCache(databasePath, TileFormat);

                IPersistentCache<byte[]>? persistentCache = null;
                if (cache.IsOpen)
                {
                    persistentCache = cache;
                }
                else
                {
                    //Browsing still works without an offline cache
                    Log.Error("Unable to open tile cache '{Database}', continuing without a persistent cache", databasePath);
                    cache.Dispose();
                }

                var schema = new GlobalSphericalMercator(Fragment_Preferences.MinZoom, Fragment_Preferences.MaxZoom);
                string userAgent = server.DisplayName + UserAgentSuffix;

                IEnumerable<string>? serverNodes = server.SourceName.Equals(OpenStreetMapSourceName, StringComparison.OrdinalIgnoreCase)
                    ? new[] { "a", "b", "c" }
                    : null;

                return new HttpTileSource(schema,
                    server.UrlTemplate,
                    serverNodes,
                    name: server.DisplayName,
                    persistentCache: persistentCache,
                    attribution: GetAttribution(server),
                    configureHttpRequestMessage: r => r.Headers.TryAddWithoutValidation("User-Agent", userAgent));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileCache - CreateTileSource()");
                return null;
            }
        }

        /// <summary>Attribution supplied to BruTile and rendered by Mapsui on the map.</summary>
        private static Attribution GetAttribution(TileServerLookup server)
        {
            if (server.SourceName.Equals(OpenStreetMapSourceName, StringComparison.OrdinalIgnoreCase))
                return new Attribution("© OpenStreetMap contributors", "https://www.openstreetmap.org/copyright");

            if (server.SourceName.Equals("Mapbox", StringComparison.OrdinalIgnoreCase))
            {
                // Mapbox requires a logo and separate linked credits, rendered by MapAttribution.
                return new Attribution();
            }

            if (server.SourceName.Equals("Thunderforest", StringComparison.OrdinalIgnoreCase))
                return new Attribution("Maps © Thunderforest", "https://www.thunderforest.com/");

            if (server.SourceName.Equals("Stadia Maps", StringComparison.OrdinalIgnoreCase))
                return new Attribution("© Stadia Maps", "https://stadiamaps.com/attribution/");

            if (server.SourceName.Equals(CustomSourceName, StringComparison.OrdinalIgnoreCase))
            {
                string text = Preferences.Get("CustomAttributionText", string.Empty).Trim();
                string url = Preferences.Get("CustomAttributionUrl", string.Empty).Trim();
                if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    url = string.Empty;

                return new Attribution(text, url);
            }

            return new Attribution();
        }

        private static void EnsureMapFolderExists()
        {
            try
            {
                Directory.CreateDirectory(Fragment_Preferences.MapFolder);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileCache - Failed to create the map folder");
            }
        }

        public static SQLiteConnection? OpenOrCreateDatabase(string? filename, string? format)
        {
            if (string.IsNullOrEmpty(filename))
            {
                Log.Error("TileCache - OpenOrCreateDatabase() - no filename given");
                return null;
            }

            SQLiteConnection? connection = null;

            try
            {
                //https://github.com/mapbox/mbtiles-spec/blob/master/1.3/spec.md
                connection = new SQLiteConnection(filename, SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex, true);
                connection.CreateTable<MbTilesMetadata>();
                connection.CreateTable<MapTile>();
                connection.CreateIndex("tile_index", "tiles", new string[] { "zoom_level", "tile_column", "tile_row" }, true);

                string appName = GetString(Resource.String.app_name);
                string minZoom = Fragment_Preferences.MinZoom.ToString(CultureInfo.InvariantCulture);
                string maxZoom = Fragment_Preferences.MaxZoom.ToString(CultureInfo.InvariantCulture);

                var metaList = new List<MbTilesMetadata>
                {
                    //MUST
                    new MbTilesMetadata { Name = "name", Value = appName },
                    new MbTilesMetadata { Name = "format", Value = format },
                    //SHOULD
                    new MbTilesMetadata { Name = "bounds", Value = "-180.0,-90.0,180.0,90.0" },   //Whole world
                    new MbTilesMetadata { Name = "center", Value = "0,0," + minZoom },            //Center of world
                    new MbTilesMetadata { Name = "minzoom", Value = minZoom },
                    new MbTilesMetadata { Name = "maxzoom", Value = maxZoom },
                    //MAY
                    new MbTilesMetadata { Name = "attribution", Value = "(c) OpenStreetMap contributors https://www.openstreetmap.org/copyright" },
                    new MbTilesMetadata { Name = "description", Value = "Offline database for " + appName },
                    new MbTilesMetadata { Name = "type", Value = "baselayer" },
                    new MbTilesMetadata { Name = "version", Value = "1" }
                };

                foreach (var meta in metaList)
                {
                    connection.InsertOrReplace(meta);
                }

                connection.Execute(ApplicationIdPragma);

                return connection;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileCache - OpenOrCreateDatabase()");
                connection?.Dispose();
            }

            return null;
        }

        /// <summary>
        /// BruTile persistent cache backed by an MBTiles database. Only one cache is active at a time:
        /// creating a new one closes the previous one, and <see cref="SqlConn"/> always points at the active database
        /// (it is <c>null</c> when the database of the new cache could not be opened).
        /// The static methods work on the active database and hold its lock while they do, so they can be called from any thread.
        /// </summary>
        public sealed class MbTileCache : IPersistentCache<byte[]>, IDisposable
        {
            //Everything needed to decide what to do with a tile. The tile data is large, so it is left out
            private const string TileInfoColumns = "id, zoom_level, tile_column, tile_row, createDate, reference";

            private static readonly object ActiveSync = new();
            private static readonly List<MbTileCache> OpenCaches = new();
            private static volatile SQLiteConnection? _sqlConn;

            private SQLiteConnection? _connection;

            public MbTileCache(string filename, string format)
            {
                _connection = OpenOrCreateDatabase(filename, format);

                lock (ActiveSync)
                {
                    foreach (MbTileCache previous in OpenCaches.ToArray())
                    {
                        previous.Dispose();
                    }

                    if (_connection != null)
                    {
                        OpenCaches.Add(this);
                    }

                    _sqlConn = _connection;
                }
            }

            /// <summary>The caches that are open (a snapshot). Normally there is one, or none.</summary>
            public static IReadOnlyList<MbTileCache> OpenConnections
            {
                get
                {
                    lock (ActiveSync)
                    {
                        return OpenCaches.ToArray();
                    }
                }
            }

            /// <summary>The connection to the database of the active cache, or <c>null</c> if no database is open.</summary>
            public static SQLiteConnection? SqlConn => _sqlConn;

            /// <summary>False when the database could not be opened. The cache then ignores all requests.</summary>
            public bool IsOpen => _connection != null;

            public void Add(TileIndex index, byte[] tile)
            {
                SQLiteConnection? connection = _connection;
                if (connection == null)
                {
                    return;
                }

                try
                {
                    Upsert(connection, new MapTile
                    {
                        ZoomLevel = index.Level,
                        TileColumn = index.Col,
                        TileRow = OsmToTms(index.Level, index.Row),
                        TileData = tile,
                        CreateDate = DateTime.UtcNow,
                        Reference = string.Empty, //Blank when browsing
                    });
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "TileCache - Add()");
                }
            }

            public byte[]? Find(TileIndex index)
            {
                SQLiteConnection? connection = _connection;
                if (connection == null)
                {
                    return null;
                }

                try
                {
                    lock (connection)
                    {
                        MapTile? tile = LookupTile(connection, index.Level, index.Col, OsmToTms(index.Level, index.Row));
                        if (tile == null)
                        {
                            return null;
                        }

                        //Stale tiles are only a cache miss when browsing. Tiles belonging to a GPX/POI (reference set) are kept for offline use
                        if (string.IsNullOrEmpty(tile.Reference) && IsStale(tile.CreateDate))
                        {
                            return null;
                        }

                        return tile.TileData;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "TileCache - Find()");
                    return null;
                }
            }

            public void Remove(TileIndex index)
            {
                //Intentionally empty: stale, unreferenced tiles are a miss in Find() and get overwritten by Add(),
                //and tiles referenced by a GPX/POI are removed through RemoveReference()
            }

            public void Dispose()
            {
                SQLiteConnection? connection = Interlocked.Exchange(ref _connection, null);
                if (connection == null)
                {
                    return;
                }

                try
                {
                    lock (connection)
                    {
                        connection.Close();
                        connection.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "TileCache - Dispose()");
                }

                lock (ActiveSync)
                {
                    OpenCaches.Remove(this);

                    if (ReferenceEquals(_sqlConn, connection))
                    {
                        _sqlConn = null;
                    }
                }
            }

            #region Maintenance

            /// <summary>
            /// Cleans the active database: removes tiles without data, and keeps only the newest of tiles at the same position
            /// (the references of the removed duplicates are moved to the tile that is kept).
            /// </summary>
            /// <returns><c>false</c> if no database is open.</returns>
            public static bool TryRunMaintenance(out int emptyRemoved, out int duplicatesRemoved)
            {
                emptyRemoved = 0;
                duplicatesRemoved = 0;

                SQLiteConnection? connection = SqlConn;
                if (connection == null)
                {
                    return false;
                }

                int empty = 0;
                int duplicates = 0;

                lock (connection)
                {
                    connection.RunInTransaction(() =>
                    {
                        empty = connection.Execute("DELETE FROM tiles WHERE tile_data IS NULL");
                        duplicates = RemoveDuplicateTiles(connection);
                    });
                }

                emptyRemoved = empty;
                duplicatesRemoved = duplicates;

                Log.Information("TileCache - Maintenance removed {Empty} tiles without data and {Duplicates} duplicate tiles", empty, duplicates);
                return true;
            }

            /// <summary>Keeps the tile with the highest id of every position, and gives it the references of the others.</summary>
            /// <returns>The number of tiles removed.</returns>
            private static int RemoveDuplicateTiles(SQLiteConnection connection)
            {
                //Only the tiles that have a duplicate are read, and without their data. Ordered so the tile to keep is the last of its position
                List<MapTile> rows = connection.Query<MapTile>(
                    $"SELECT {TileInfoColumns} FROM tiles WHERE EXISTS (" +
                    "SELECT 1 FROM tiles AS other WHERE other.zoom_level = tiles.zoom_level AND other.tile_column = tiles.tile_column " +
                    "AND other.tile_row = tiles.tile_row AND other.id <> tiles.id) " +
                    "ORDER BY zoom_level, tile_column, tile_row, id");

                int removed = 0;
                int first = 0;

                while (first < rows.Count)
                {
                    int last = first;
                    while (last + 1 < rows.Count && IsSamePosition(rows[first], rows[last + 1]))
                    {
                        last++;
                    }

                    MapTile keep = rows[last];
                    bool referencesChanged = false;

                    for (int i = first; i < last; i++)
                    {
                        foreach (int id in TileReferences.Parse(rows[i].Reference))
                        {
                            referencesChanged |= TileReferences.Add(keep, id);
                        }

                        connection.Execute("DELETE FROM tiles WHERE id = ?", rows[i].Id);
                        removed++;
                    }

                    if (referencesChanged)
                    {
                        connection.Execute("UPDATE tiles SET reference = ? WHERE id = ?", keep.Reference, keep.Id);
                    }

                    first = last + 1;
                }

                return removed;
            }

            private static bool IsSamePosition(MapTile a, MapTile b)
            {
                return a.ZoomLevel == b.ZoomLevel && a.TileColumn == b.TileColumn && a.TileRow == b.TileRow;
            }

            #endregion

            #region Reading and writing tiles of the active database

            /// <summary>Gets the tile from the active database. <paramref name="tmsRow"/> is the TMS row, as stored.</summary>
            public static MapTile? FindTile(int zoomLevel, int tileColumn, int tmsRow)
            {
                SQLiteConnection? connection = SqlConn;
                if (connection == null)
                {
                    return null;
                }

                lock (connection)
                {
                    return LookupTile(connection, zoomLevel, tileColumn, tmsRow);
                }
            }

            /// <summary>Gets the tile from the active database without its data (<see cref="MapTile.TileData"/> is <c>null</c>).</summary>
            public static MapTile? FindTileInfo(int zoomLevel, int tileColumn, int tmsRow)
            {
                SQLiteConnection? connection = SqlConn;
                if (connection == null)
                {
                    return null;
                }

                lock (connection)
                {
                    return LookupTileInfo(connection, zoomLevel, tileColumn, tmsRow);
                }
            }

            /// <summary>Checks if the active database holds the tile, created after <paramref name="freshAfterUtc"/>. Does not load the tile data.</summary>
            public static bool HasFreshTile(int zoomLevel, int tileColumn, int tmsRow, DateTime freshAfterUtc)
            {
                SQLiteConnection? connection = SqlConn;
                if (connection == null)
                {
                    return false;
                }

                lock (connection)
                {
                    return connection.Table<MapTile>().Count(x => x.ZoomLevel == zoomLevel && x.TileColumn == tileColumn && x.TileRow == tmsRow && x.CreateDate > freshAfterUtc) > 0;
                }
            }

            /// <summary>Checks whether a fresh cached tile is referenced by a particular route or track.</summary>
            public static bool HasFreshTileReference(int zoomLevel, int tileColumn, int tmsRow, DateTime freshAfterUtc, int id)
            {
                SQLiteConnection? connection = SqlConn;
                if (connection == null)
                {
                    return false;
                }

                lock (connection)
                {
                    MapTile? tile = LookupTileInfo(connection, zoomLevel, tileColumn, tmsRow);
                    return tile != null && tile.CreateDate > freshAfterUtc && TileReferences.Parse(tile.Reference).Contains(id);
                }
            }

            /// <summary>
            /// Adds the id to the references of a tile that is already in the active database. The tile data is not touched.
            /// </summary>
            /// <returns><c>false</c> if there is no such tile.</returns>
            public static bool AddReference(int zoomLevel, int tileColumn, int tmsRow, int id)
            {
                SQLiteConnection? connection = SqlConn;
                if (connection == null)
                {
                    return false;
                }

                //Reading and writing the references is done under one lock, so a reference added by another download is never lost
                lock (connection)
                {
                    MapTile? tile = LookupTileInfo(connection, zoomLevel, tileColumn, tmsRow);
                    if (tile == null)
                    {
                        return false;
                    }

                    if (TileReferences.Add(tile, id))
                    {
                        connection.Execute("UPDATE tiles SET reference = ? WHERE id = ?", tile.Reference, tile.Id);
                    }

                    return true;
                }
            }

            /// <summary>
            /// Stores a downloaded tile in the active database, replacing the data of the tile that is there (if any),
            /// and adds the id to its references.
            /// </summary>
            /// <returns><c>false</c> if no database is open.</returns>
            public static bool SaveDownloadedTile(int zoomLevel, int tileColumn, int tmsRow, byte[] data, int id)
            {
                SQLiteConnection? connection = SqlConn;
                if (connection == null)
                {
                    return false;
                }

                lock (connection)
                {
                    MapTile? tile = LookupTileInfo(connection, zoomLevel, tileColumn, tmsRow);
                    if (tile == null)
                    {
                        tile = new MapTile
                        {
                            ZoomLevel = zoomLevel,
                            TileColumn = tileColumn,
                            TileRow = tmsRow,
                            TileData = data,
                            CreateDate = DateTime.UtcNow,
                            Reference = string.Empty,
                        };
                        TileReferences.Add(tile, id);

                        return connection.Insert(tile) > 0;
                    }

                    //The tile is updated in place, so it keeps its id and the references of other GPX files
                    TileReferences.Add(tile, id);

                    return connection.Execute("UPDATE tiles SET tile_data = ?, createDate = ?, reference = ? WHERE id = ?", data, DateTime.UtcNow, tile.Reference, tile.Id) > 0;
                }
            }

            /// <summary>
            /// Removes the id from the references of a tile in the active database. The tile is deleted when nothing else references it.
            /// </summary>
            /// <returns><c>true</c> if the tile was in the database and referenced the id.</returns>
            public static bool RemoveReference(int zoomLevel, int tileColumn, int tmsRow, int id)
            {
                SQLiteConnection? connection = SqlConn;
                if (connection == null)
                {
                    Log.Warning("TileCache - The tile cache database is not open, the reference to tile {Zoom}/{Column}/{Row} was not removed", zoomLevel, tileColumn, tmsRow);
                    return false;
                }

                lock (connection)
                {
                    //A tile that is not there is normal: its map may never have been downloaded, or only in part
                    MapTile? tile = LookupTileInfo(connection, zoomLevel, tileColumn, tmsRow);
                    if (tile == null)
                    {
                        return false;
                    }

                    List<int> references = TileReferences.Parse(tile.Reference);
                    if (!references.Remove(id))
                    {
                        return false;
                    }

                    if (references.Count == 0)
                    {
                        //Nothing else uses the tile
                        connection.Execute("DELETE FROM tiles WHERE id = ?", tile.Id);
                    }
                    else
                    {
                        //Still used by other GPX files: only remove the reference
                        connection.Execute("UPDATE tiles SET reference = ? WHERE id = ?", TileReferences.Serialize(references), tile.Id);
                    }

                    return true;
                }
            }

            /// <summary>Gets the tile from the database. The caller holds the lock of the connection.</summary>
            internal static MapTile? LookupTile(SQLiteConnection connection, int zoomLevel, int tileColumn, int tmsRow)
            {
                return connection.Table<MapTile>().Where(x => x.ZoomLevel == zoomLevel && x.TileColumn == tileColumn && x.TileRow == tmsRow).FirstOrDefault();
            }

            private static MapTile? LookupTileInfo(SQLiteConnection connection, int zoomLevel, int tileColumn, int tmsRow)
            {
                return connection.Query<MapTile>(
                    $"SELECT {TileInfoColumns} FROM tiles WHERE zoom_level = ? AND tile_column = ? AND tile_row = ? LIMIT 1",
                    zoomLevel, tileColumn, tmsRow).FirstOrDefault();
            }

            /// <summary>Adds the tile, or replaces the data of the tile that is there while keeping its references.</summary>
            private static void Upsert(SQLiteConnection connection, MapTile mbtile)
            {
                lock (connection)
                {
                    MapTile? oldTile = LookupTile(connection, mbtile.ZoomLevel, mbtile.TileColumn, mbtile.TileRow);
                    if (oldTile == null)
                    {
                        connection.Insert(mbtile);
                    }
                    else
                    {
                        mbtile.Id = oldTile.Id;
                        mbtile.Reference = oldTile.Reference;
                        connection.Update(mbtile);
                    }
                }
            }

            #endregion
        }
    }
}
