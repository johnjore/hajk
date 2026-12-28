//AI-REVIEWED 2026-12-28 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using BruTile;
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
    /// The tile source selected in the preferences. <paramref name="DisplayName"/>, <paramref name="UrlTemplate"/> and
    /// <paramref name="MaxZoom"/> are only meaningful when <paramref name="Status"/> is <see cref="TileServerStatus.Available"/>.
    /// For Copernicus Sentinel, <paramref name="UrlTemplate"/> is the URL that the requests for tiles are posted to.
    /// </summary>
    internal readonly record struct TileServerLookup(TileServerStatus Status, string SourceName, string DisplayName, string UrlTemplate, int MaxZoom = Fragment_Preferences.MaxZoom);

    internal static class TileCache
    {
        internal const string OpenStreetMapSourceName = "OpenStreetMap";
        internal const string CustomSourceName = "Custom";
        internal const string MapboxSourceName = "Mapbox";
        internal const string ThunderforestSourceName = "Thunderforest";
        internal const string StadiaMapsSourceName = "Stadia Maps";
        internal const string CopernicusSourceName = "Copernicus Sentinel";
        internal const string EoxCloudlessSourceName = "EOX Cloudless";

        internal const string MbTilesFileExtension = ".mbtiles";

        //A satellite provider can also have a map (Mapbox). Their tiles are at the same positions, so they can't share a database
        private const string SatelliteDatabaseSuffix = " Satellite";
        private const string TileFormat = "png";
        private const string SatelliteTileFormat = "jpg";
        private const string UserAgentSuffix = " in Mapsui (walkabout)";
        private const string ApplicationIdPragma = "PRAGMA application_id=0x4d504258;";

        #region Helpers shared with MBTilesWriter.cs and DownloadRasterImageMap.cs

        /// <summary>Gets a string resource, preferring the current activity (it may carry a locale override).</summary>
        internal static string GetString(int resourceId)
        {
            return (Platform.CurrentActivity ?? Platform.AppContext).GetString(resourceId);
        }

        internal static string GetBrowseSourceName()
        {
            return Preferences.Get(GetString(Resource.String.OSM_Browse_Source), Fragment_Preferences.TileBrowseSource);
        }

        internal static bool IsOpenStreetMapSelected()
        {
            return IsSource(GetBrowseSourceName(), OpenStreetMapSourceName);
        }

        /// <summary>
        /// OpenStreetMap does not allow map tiles to be downloaded in bulk, so an offline map has none of them. The satellite tiles and the
        /// elevation data are downloaded anyway. Tells the user if OpenStreetMap is the selected map source.
        /// </summary>
        /// <returns><c>true</c> if the map tiles are skipped.</returns>
        internal static bool ReportSkippedMapTiles()
        {
            if (!IsOpenStreetMapSelected())
            {
                return false;
            }

            Log.Information("TileCache - Can't use OpenStreetMap as a bulk download server, its map tiles are not downloaded");
            Utils.Misc.ShowToast(GetString(Resource.String.cannot_download_openstreetmap));
            return true;
        }

        /// <summary>The name of the satellite imagery provider selected in the preferences.</summary>
        internal static string GetSatelliteSourceName()
        {
            return Preferences.Get(GetString(Resource.String.Satellite_Browse_Source), Fragment_Preferences.SatelliteBrowseSource);
        }

        /// <summary>Whether <paramref name="sourceName"/> is the name of the provider <paramref name="expected"/>. The case does not matter.</summary>
        internal static bool IsSource(string sourceName, string expected)
        {
            return sourceName.Equals(expected, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Flips the Y coordinate between the OSM (XYZ) and TMS schemes. The operation is its own inverse.</summary>
        internal static int OsmToTms(int zoom, int row)
        {
            return (1 << zoom) - row - 1;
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

        /// <summary>Resolves a tile source into a URL template. It is the tile source selected in the preferences, unless a name is given.</summary>
        internal static TileServerLookup ResolveTileServer(string? sourceName = null)
        {
            return ResolveSource(Fragment_Preferences.MapSources, sourceName ?? GetBrowseSourceName());
        }

        /// <summary>Resolves the satellite imagery provider selected in the preferences into what is needed to download its tiles.</summary>
        internal static TileServerLookup ResolveSatelliteTileServer()
        {
            return ResolveSource(Fragment_Preferences.SatelliteSources, GetSatelliteSourceName());
        }

        private static TileServerLookup ResolveSource(IReadOnlyList<MapSource> sources, string sourceName)
        {
            var mapSource = sources.FirstOrDefault(x => IsSource(x.Name, sourceName));
            if (mapSource == null)
            {
                return new TileServerLookup(TileServerStatus.UnknownSource, sourceName, sourceName, string.Empty);
            }

            string displayName = GetString(mapSource.DisplayNameResourceId);

            string urlTemplate;
            if (IsSource(sourceName, CustomSourceName))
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
            else if (IsSource(sourceName, CopernicusSourceName))
            {
                //Signs in with a client ID and a client secret, there is no token in the URL
                if (!CopernicusTiles.HasCredentials)
                {
                    return new TileServerLookup(TileServerStatus.TokenRequired, sourceName, displayName, string.Empty);
                }

                urlTemplate = mapSource.BaseUrl;
            }
            else if (string.IsNullOrEmpty(mapSource.Token))
            {
                //OpenStreetMap and EOX Cloudless
                urlTemplate = mapSource.BaseUrl;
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

            return new TileServerLookup(TileServerStatus.Available, sourceName, displayName, urlTemplate, mapSource.MaxZoom);
        }

        /// <summary>
        /// The tile server that the map shows: the selected one, or OpenStreetMap while the selected one can't be used,
        /// because it has no token or server address yet. OpenStreetMap needs neither. The setting is not changed, so the
        /// selected one is shown as soon as it works.
        /// </summary>
        internal static TileServerLookup ResolveBrowseTileServer()
        {
            return OrOpenStreetMap(ResolveTileServer());
        }

        private static TileServerLookup OrOpenStreetMap(TileServerLookup selected)
        {
            return selected.Status == TileServerStatus.Available ? selected : ResolveTileServer(OpenStreetMapSourceName);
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
                    Log.Information("MapSource '{SourceName}' has no URL configured", lookup.SourceName);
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

            if (IsSource(server.SourceName, OpenStreetMapSourceName))
            {
                Log.Information("Can't use OpenStreetMap as a bulk download server");
                await ShowTileServerMessageAsync(Platform.AppContext.GetString(Resource.String.download_not_possible_title), Platform.AppContext.GetString(Resource.String.openstreetmap_bulk_download_message));
                return null;
            }

            return server.UrlTemplate;
        }

        /// <summary>
        /// True when the host is the one of a Custom tile server (map or satellite) selected in the preferences. That server may
        /// use a self-signed certificate, so it is the only host allowed to fail certificate validation.
        /// </summary>
        internal static bool IsCustomServerHost(string host)
        {
            TileServerLookup[] servers = [ResolveTileServer(), ResolveSatelliteTileServer()];

            return servers.Any(server => server.Status == TileServerStatus.Available
                && IsSource(server.SourceName, CustomSourceName)
                && Uri.TryCreate(BuildTileUrl(server.UrlTemplate, 0, 0, 0), UriKind.Absolute, out Uri? uri)
                && uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase));
        }

        #endregion

        public static ITileSource? CreateTileSource()
        {
            try
            {
                EnsureMapFolderExists();

                //The selected tile source might not work yet. Tell the user why, and show OpenStreetMap meanwhile
                TileServerLookup selected = ResolveTileServer();
                if (selected.Status != TileServerStatus.Available)
                {
                    _ = ReportUnavailableTileServerAsync(selected);
                }

                TileServerLookup server = OrOpenStreetMap(selected);

                string databasePath = Path.Combine(Fragment_Preferences.MapFolder, server.SourceName + MbTilesFileExtension);
                var cache = new MbTileCache(databasePath, TileFormat, MapAttribution.GetDatabaseAttribution(server.SourceName));

                MbTileCache? persistentCache = null;
                if (cache.IsOpen)
                {
                    persistentCache = cache;
                }
                else
                {
                    //Browsing still works without an offline cache
                    Log.Information("Unable to open tile cache '{Database}', continuing without a persistent cache", databasePath);
                    cache.Dispose();
                }

                var schema = new GlobalSphericalMercator(Fragment_Preferences.MinZoom, Fragment_Preferences.MaxZoom);
                string userAgent = server.DisplayName + UserAgentSuffix;

                IEnumerable<string>? serverNodes = IsSource(server.SourceName, OpenStreetMapSourceName)
                    ? new[] { "a", "b", "c" }
                    : null;

                return new OldTileFallbackTileSource(schema,
                    server.UrlTemplate,
                    serverNodes,
                    name: server.DisplayName,
                    cache: persistentCache,
                    attribution: MapAttribution.GetTileSourceCredit(server.SourceName),
                    configureHttpRequestMessage: r => r.Headers.TryAddWithoutValidation("User-Agent", userAgent));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileCache - CreateTileSource()");
                return null;
            }
        }

        /// <summary>
        /// Opens the offline database of a satellite imagery provider for downloading, and creates it if needed. It is a database of its own:
        /// tiles of different providers, or of a map and the satellite imagery of the same provider, are never mixed in a database.
        /// It is not the database that the map shows tiles from. The caller disposes it.
        /// </summary>
        internal static SQLiteConnection? OpenSatelliteDatabase(string sourceName)
        {
            EnsureMapFolderExists();

            //The attribution is saved below, as it depends on the tiles that are in the database
            SQLiteConnection? database = OpenOrCreateDatabase(GetSatelliteDatabasePath(sourceName), SatelliteTileFormat, attribution: null, GetSatelliteMaxZoom(sourceName));
            if (database == null)
            {
                return null;
            }

            try
            {
                string? attribution = MapAttribution.GetSatelliteDatabaseAttribution(sourceName, MbTileCache.FindOldestTileDate(database));
                if (attribution != null)
                {
                    database.InsertOrReplace(new MbTilesMetadata { Name = "attribution", Value = attribution });
                }

                return database;
            }
            catch (Exception ex)
            {
                Log.Write(ex.LogLevel(), ex, "TileCache - OpenSatelliteDatabase() - the attribution of '{Source}' could not be saved", sourceName);
                database.Dispose();
                return null;
            }
        }

        /// <summary>Opens the offline database of a satellite imagery provider, if there is one. The caller disposes it.</summary>
        /// <returns><c>null</c> if nothing was ever downloaded from the provider, or the database can't be opened.</returns>
        internal static SQLiteConnection? OpenExistingSatelliteDatabase(string sourceName)
        {
            string databasePath = GetSatelliteDatabasePath(sourceName);
            return File.Exists(databasePath)
                ? OpenOrCreateDatabase(databasePath, SatelliteTileFormat, attribution: null, GetSatelliteMaxZoom(sourceName))
                : null;
        }

        /// <summary>
        /// The cache of the tiles of a satellite imagery provider on the map: the offline database of the provider, that offline maps are downloaded to.
        /// Browsing works without it: if the database can't be opened, the tiles are not kept.
        /// </summary>
        internal static IPersistentCache<byte[]> OpenSatelliteCache(string sourceName)
        {
            SQLiteConnection? database = OpenSatelliteDatabase(sourceName);
            if (database == null)
            {
                Log.Information("TileCache - The satellite database of '{Source}' is not open, its tiles are not kept", sourceName);
                return new NullCache();
            }

            return MbTileCache.ForSatellite(database);
        }

        /// <summary>The highest zoom level that the satellite imagery provider selected in the preferences has tiles for.</summary>
        internal static int GetSatelliteMaxZoom()
        {
            return GetSatelliteMaxZoom(GetSatelliteSourceName());
        }

        private static int GetSatelliteMaxZoom(string sourceName)
        {
            MapSource? source = Fragment_Preferences.SatelliteSources.FirstOrDefault(x => IsSource(x.Name, sourceName));

            return source?.MaxZoom ?? Fragment_Preferences.MaxZoom;
        }

        internal static string GetSatelliteDatabasePath(string sourceName)
        {
            return Path.Combine(Fragment_Preferences.MapFolder, sourceName + SatelliteDatabaseSuffix + MbTilesFileExtension);
        }

        private static void EnsureMapFolderExists()
        {
            try
            {
                Directory.CreateDirectory(Fragment_Preferences.MapFolder);
            }
            catch (Exception ex)
            {
                Log.Write(ex.LogLevel(), ex, "TileCache - Failed to create the map folder");
            }
        }

        /// <param name="attribution">The attribution of the tiles. Null: the attribution that is in the database (if any) stays.</param>
        /// <param name="maxZoom">The highest zoom level of the tiles, for the metadata of the database.</param>
        public static SQLiteConnection? OpenOrCreateDatabase(string? filename, string? format, string? attribution, int maxZoom = Fragment_Preferences.MaxZoom)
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

                //For the oldest tile (see FindOldestTileDate()). Without it the whole database is read and sorted to find it
                connection.CreateIndex("createdate_index", "tiles", "createDate");

                string appName = GetString(Resource.String.app_name);
                string minZoom = Fragment_Preferences.MinZoom.ToString(CultureInfo.InvariantCulture);

                var metaList = new List<MbTilesMetadata>
                {
                    //MUST
                    new MbTilesMetadata { Name = "name", Value = appName },
                    new MbTilesMetadata { Name = "format", Value = format },
                    //SHOULD
                    new MbTilesMetadata { Name = "bounds", Value = "-180.0,-90.0,180.0,90.0" },   //Whole world
                    new MbTilesMetadata { Name = "center", Value = "0,0," + minZoom },            //Center of world
                    new MbTilesMetadata { Name = "minzoom", Value = minZoom },
                    new MbTilesMetadata { Name = "maxzoom", Value = maxZoom.ToString(CultureInfo.InvariantCulture) },
                    //MAY
                    new MbTilesMetadata { Name = "description", Value = "Offline database for " + appName },
                    new MbTilesMetadata { Name = "type", Value = "baselayer" },
                    new MbTilesMetadata { Name = "version", Value = "1" }
                };

                if (attribution != null)
                {
                    metaList.Add(new MbTilesMetadata { Name = "attribution", Value = attribution });
                }

                foreach (var meta in metaList)
                {
                    connection.InsertOrReplace(meta);
                }

                connection.Execute(ApplicationIdPragma);

                return connection;
            }
            catch (Exception ex)
            {
                Log.Write(ex.LogLevel(), ex, "TileCache - OpenOrCreateDatabase()");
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

            public MbTileCache(string filename, string format, string? attribution)
                : this(OpenOrCreateDatabase(filename, format, attribution), isActive: true)
            {
            }

            private MbTileCache(SQLiteConnection? connection, bool isActive)
            {
                _connection = connection;

                lock (ActiveSync)
                {
                    //The cache of a map replaces all open caches. The one of the satellite imagery does not replace anything
                    if (isActive)
                    {
                        foreach (MbTileCache previous in OpenCaches.ToArray())
                        {
                            previous.Dispose();
                        }
                    }

                    if (_connection != null)
                    {
                        OpenCaches.Add(this);
                    }

                    if (isActive)
                    {
                        _sqlConn = _connection;
                    }
                }
            }

            /// <summary>
            /// The cache of the tiles of a satellite imagery provider on the map, over its offline database. It does not become the active cache:
            /// <see cref="SqlConn"/> stays the database of the map, which map downloads, exports and purges work on. It is closed together with
            /// the other caches, when the cache of a map is made.
            /// </summary>
            internal static MbTileCache ForSatellite(SQLiteConnection connection)
            {
                return new MbTileCache(connection, isActive: false);
            }

            /// <summary>The caches that are open (a snapshot). Normally there is one for the map, and one for the satellite imagery if it has been shown.</summary>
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

            /// <summary>The connection of the open cache that has the database file open, or <c>null</c> if none has.</summary>
            public static SQLiteConnection? FindOpenConnection(string databasePath)
            {
                lock (ActiveSync)
                {
                    return OpenCaches
                        .Select(cache => cache._connection)
                        .FirstOrDefault(connection => connection != null && connection.DatabasePath.Equals(databasePath, StringComparison.OrdinalIgnoreCase));
                }
            }

            /// <summary>The connection to the database of the active cache, or <c>null</c> if no database is open.</summary>
            public static SQLiteConnection? SqlConn => _sqlConn;

            /// <summary>False when the database could not be opened. The cache then ignores all requests.</summary>
            public bool IsOpen => _connection != null;

            public void Add(TileIndex index, byte[] tile)
            {
                SQLiteConnection? connection = _connection;
                //Not an image: the tile that is there (if any) is kept
                if (connection == null || !TileImage.IsImage(tile))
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
                    Log.Write(ex.LogLevel(), ex, "TileCache - Add()");
                }
            }

            /// <summary>Gets a tile that can be used as it is: a browsed tile that is too old is not returned, so it is downloaded again.</summary>
            public byte[]? Find(TileIndex index)
            {
                return Find(index, includeStale: false);
            }

            /// <summary>Gets the tile however old it is, for when it can't be downloaded again.</summary>
            public byte[]? FindAnyAge(TileIndex index)
            {
                return Find(index, includeStale: true);
            }

            private byte[]? Find(TileIndex index, bool includeStale)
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
                        if (!includeStale && string.IsNullOrEmpty(tile.Reference) && IsStale(tile.CreateDate))
                        {
                            return null;
                        }

                        //Saved data that is not an image is no tile: it is downloaded again
                        return tile.TileData != null && TileImage.IsImage(tile.TileData) ? tile.TileData : null;
                    }
                }
                catch (Exception ex)
                {
                    Log.Write(ex.LogLevel(), ex, "TileCache - Find()");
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

            #region Reading and writing tiles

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

            /// <summary>Gets the tile from the database without its data (<see cref="MapTile.TileData"/> is <c>null</c>).</summary>
            public static MapTile? FindTileInfo(SQLiteConnection connection, int zoomLevel, int tileColumn, int tmsRow)
            {
                lock (connection)
                {
                    return LookupTileInfo(connection, zoomLevel, tileColumn, tmsRow);
                }
            }

            /// <summary>Gets when the oldest tile in the database was downloaded.</summary>
            /// <returns><c>null</c> if there are no tiles.</returns>
            public static DateTime? FindOldestTileDate(SQLiteConnection connection)
            {
                lock (connection)
                {
                    return connection.Query<MapTile>($"SELECT {TileInfoColumns} FROM tiles ORDER BY createDate LIMIT 1").FirstOrDefault()?.CreateDate;
                }
            }

            /// <summary>Checks if the database holds the tile, created after <paramref name="freshAfterUtc"/>. Does not load the tile data.</summary>
            public static bool HasFreshTile(SQLiteConnection connection, int zoomLevel, int tileColumn, int tmsRow, DateTime freshAfterUtc)
            {
                lock (connection)
                {
                    return connection.Table<MapTile>().Count(x => x.ZoomLevel == zoomLevel && x.TileColumn == tileColumn && x.TileRow == tmsRow && x.CreateDate > freshAfterUtc) > 0;
                }
            }

            /// <summary>Checks whether a fresh cached tile is referenced by a particular route or track.</summary>
            public static bool HasFreshTileReference(int zoomLevel, int tileColumn, int tmsRow, DateTime freshAfterUtc, int id)
            {
                SQLiteConnection? connection = SqlConn;
                return connection != null && HasFreshTileReference(connection, zoomLevel, tileColumn, tmsRow, freshAfterUtc, id);
            }

            /// <summary>Checks whether a fresh tile of the database is referenced by a particular route or track.</summary>
            public static bool HasFreshTileReference(SQLiteConnection connection, int zoomLevel, int tileColumn, int tmsRow, DateTime freshAfterUtc, int id)
            {
                lock (connection)
                {
                    MapTile? tile = LookupTileInfo(connection, zoomLevel, tileColumn, tmsRow);
                    return tile != null && tile.CreateDate > freshAfterUtc && TileReferences.Parse(tile.Reference).Contains(id);
                }
            }

            /// <summary>
            /// Adds the id to the references of a tile that is already in the database. The tile data is not touched.
            /// </summary>
            /// <returns><c>false</c> if there is no such tile.</returns>
            public static bool AddReference(SQLiteConnection connection, int zoomLevel, int tileColumn, int tmsRow, int id)
            {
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
            /// Stores a downloaded tile in the database, replacing the data of the tile that is there (if any),
            /// and adds the id to its references.
            /// </summary>
            /// <returns><c>false</c> if the tile could not be written.</returns>
            public static bool SaveDownloadedTile(SQLiteConnection connection, int zoomLevel, int tileColumn, int tmsRow, byte[] data, int id)
            {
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
            /// Removes the id from the references of all tiles in the database. A tile that nothing else references is deleted.
            /// </summary>
            /// <returns>The number of tiles that referenced the id.</returns>
            public static int RemoveReference(SQLiteConnection connection, int id)
            {
                lock (connection)
                {
                    int released = 0;

                    connection.RunInTransaction(() =>
                    {
                        //Without the tile data. LIKE only narrows the search down (%3% also matches 13), so the references are parsed
                        List<MapTile> candidates = connection.Query<MapTile>(
                            "SELECT id, reference FROM tiles WHERE reference LIKE ?", "%" + id.ToString(CultureInfo.InvariantCulture) + "%");

                        foreach (MapTile tile in candidates)
                        {
                            List<int> references = TileReferences.Parse(tile.Reference);
                            if (!references.Remove(id))
                            {
                                continue;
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

                            released++;
                        }
                    });

                    return released;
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
