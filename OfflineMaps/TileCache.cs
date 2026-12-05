using BruTile;
using BruTile.Cache;
using BruTile.Predefined;
using BruTile.Web;
using hajk.Models;
using hajk.Models.MapSource;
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
        private const string TileFormat = "png";
        private const string UserAgentSuffix = " in Mapsui (hajk)";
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

            string urlTemplate;
            if (sourceName.Equals(OpenStreetMapSourceName, StringComparison.OrdinalIgnoreCase))
            {
                urlTemplate = mapSource.BaseURL;
            }
            else if (sourceName.Equals(CustomSourceName, StringComparison.OrdinalIgnoreCase))
            {
                //For the custom source, BaseURL and Token are the preference keys holding the user's values
                string url = Preferences.Get(mapSource.BaseURL, string.Empty);
                string token = Preferences.Get(mapSource.Token, string.Empty);

                if (string.IsNullOrWhiteSpace(url))
                {
                    return new TileServerLookup(TileServerStatus.NotConfigured, sourceName, mapSource.Name, string.Empty);
                }

                urlTemplate = url + token;
            }
            else //Mapbox || Thunderforest || Stadia Maps
            {
                string token = Preferences.Get(mapSource.Token, string.Empty);
                if (string.IsNullOrEmpty(token))
                {
                    return new TileServerLookup(TileServerStatus.TokenRequired, sourceName, mapSource.Name, string.Empty);
                }

                urlTemplate = mapSource.BaseURL + token;
            }

            return new TileServerLookup(TileServerStatus.Available, sourceName, mapSource.Name, urlTemplate);
        }

        /// <summary>Tells the user (or the log) why the tile source can't be used.</summary>
        internal static async Task ReportUnavailableTileServerAsync(TileServerLookup lookup)
        {
            try
            {
                switch (lookup.Status)
                {
                    case TileServerStatus.TokenRequired:
                        await MainThread.InvokeOnMainThreadAsync(async () =>
                        {
                            MessageDialog dialog = new MessageDialog(Platform.CurrentActivity);
                            await dialog.ShowAsync("Token Required", $"{lookup.SourceName} requires the token to be set", Android.Resource.Attribute.DialogIcon, false, MessageDialog.MessageResult.Cancel, MessageDialog.MessageResult.None);
                        });
                        break;

                    case TileServerStatus.UnknownSource:
                        Log.Error("No MapSource defined for '{SourceName}'", lookup.SourceName);
                        break;

                    case TileServerStatus.NotConfigured:
                        Log.Error("MapSource '{SourceName}' has no URL configured", lookup.SourceName);
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileCache - ReportUnavailableTileServerAsync()");
            }
        }

        /// <summary>
        /// Gets the URL template to use for bulk downloads, or null (after informing the user) when the
        /// selected source can't be used for that. OpenStreetMap does not allow bulk downloading.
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
                Log.Error("Can't use OpenStreetMap as a bulk download server");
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

                if (server.SourceName.Equals(OpenStreetMapSourceName, StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpTileSource(schema,
                        server.UrlTemplate,
                        new[] { "a", "b", "c" },
                        name: server.DisplayName,
                        persistentCache: persistentCache,
                        attribution: new Attribution("(c) " + server.DisplayName + " contributors", "https://www.openstreetmap.org/copyright"),
                        configureHttpRequestMessage: r => r.Headers.TryAddWithoutValidation("User-Agent", userAgent));
                }

                return new HttpTileSource(schema,
                    server.UrlTemplate,
                    name: server.DisplayName,
                    persistentCache: persistentCache,
                    configureHttpRequestMessage: r => r.Headers.TryAddWithoutValidation("User-Agent", userAgent));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileCache - CreateTileSource()");
                return null;
            }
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
        /// creating a new one closes the previous one, and <see cref="SqlConn"/> always points at the active database.
        /// </summary>
        public sealed class MbTileCache : IPersistentCache<byte[]>, IDisposable
        {
            private static readonly object ActiveSync = new();

            //Public: used by other files
            public static List<MbTileCache> OpenConnections { get; } = new();
            public static SQLiteConnection? SqlConn { get; private set; }

            private SQLiteConnection? _connection;

            public MbTileCache(string filename, string format)
            {
                _connection = OpenOrCreateDatabase(filename, format);

                lock (ActiveSync)
                {
                    foreach (MbTileCache previous in OpenConnections.ToArray())
                    {
                        previous.Dispose();
                    }

                    OpenConnections.Add(this);
                    SqlConn = _connection;
                }
            }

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
                    AddTile(connection, new MapTile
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
                //and tiles referenced by a GPX/POI are removed through MBTilesWriter.PurgeMapTile()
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
                    OpenConnections.Remove(this);

                    if (ReferenceEquals(SqlConn, connection))
                    {
                        SqlConn = null;
                    }
                }
            }

            public static SQLiteConnection? GetConnection()
            {
                return SqlConn;
            }

            /// <summary>
            /// Cleans the active database: removes tiles without data, and keeps only the newest of tiles at the same position.
            /// Each is one statement, so the database is never read while tiles are removed from it.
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

                lock (connection)
                {
                    emptyRemoved = connection.Execute("DELETE FROM tiles WHERE tile_data IS NULL");
                    duplicatesRemoved = connection.Execute("DELETE FROM tiles WHERE id NOT IN (SELECT MAX(id) FROM tiles GROUP BY zoom_level, tile_column, tile_row)");
                }

                Log.Information("TileCache - Maintenance removed {Empty} tiles without data and {Duplicates} duplicate tiles", emptyRemoved, duplicatesRemoved);
                return true;
            }

            /// <summary>Adds the tile to the active database, or updates it while keeping its reference.</summary>
            public static void AddTile(MapTile mbtile)
            {
                SQLiteConnection? connection = SqlConn;
                if (connection == null)
                {
                    return;
                }

                AddTile(connection, mbtile);
            }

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

            private static void AddTile(SQLiteConnection connection, MapTile mbtile)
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

            private static MapTile? LookupTile(SQLiteConnection connection, int zoomLevel, int tileColumn, int tmsRow)
            {
                return connection.Table<MapTile>().Where(x => x.ZoomLevel == zoomLevel && x.TileColumn == tileColumn && x.TileRow == tmsRow).FirstOrDefault();
            }
        }
    }
}