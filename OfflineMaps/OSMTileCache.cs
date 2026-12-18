using BruTile;
using BruTile.Cache;
using BruTile.Predefined;
using BruTile.Web;
using hajk.Models;
using Serilog;
using SQLite;
using System.Net.Security;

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

    internal static class OSMTileCache
    {
        internal const string OpenStreetMapSourceName = "OpenStreetMap";
        internal const string CustomSourceName = "Custom";

        private const string TileFormat = "png";
        private const string UserAgentSuffix = " in Mapsui (walkabout)";

        #region UI and preference helpers

        /// <summary>Gets a string resource, preferring the current activity (it may carry a locale override).</summary>
        internal static string GetString(int resourceId)
        {
            return (Platform.CurrentActivity ?? Platform.AppContext).GetString(resourceId);
        }

        internal static string GetBrowseSourceName()
        {
            return Preferences.Get(GetString(Resource.String.OSM_Browse_Source), Fragment_Preferences.TileBrowseSource);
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
                Log.Error(ex, "OSMTileCache - ShowTileServerMessageAsync()");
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

            return Uri.TryCreate(TileDownloadServices.BuildTileUrl(server.UrlTemplate, 0, 0, 0), UriKind.Absolute, out Uri? uri)
                && uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase);
        }

        #endregion

        /// <summary>Creates the OSM download client, including the custom-server certificate exception.</summary>
        internal static HttpClient CreateDownloadHttpClient()
        {
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (request, certificate, chain, errors) =>
                    IsDownloadCertificateAcceptable(request, errors),
            };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        }

        private static bool IsDownloadCertificateAcceptable(HttpRequestMessage? request, SslPolicyErrors errors)
        {
            if (errors == SslPolicyErrors.None) return true;
            string? host = request?.RequestUri?.Host;
            if (host == null || !IsCustomServerHost(host)) return false;
            Log.Debug("Accepting an unverified certificate for the custom tile server ({SslPolicyErrors})", errors);
            return true;
        }

        public static ITileSource? CreateTileSource()
        {
            try
            {
                TileServerLookup server = ResolveTileServer();
                if (server.Status != TileServerStatus.Available)
                {
                    _ = ReportUnavailableTileServerAsync(server);
                    return null;
                }

                string databasePath = Path.Combine(Fragment_Preferences.MapFolder, server.SourceName + TileDownloadServices.MbTilesFileExtension);
                var cache = new TileDownloadServices.MbTileCache(
                    OpenOrCreateDatabase(databasePath, TileFormat),
                    TimeSpan.FromDays(Fragment_Preferences.OfflineMaxAge));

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
                Log.Error(ex, "OSMTileCache - CreateTileSource()");
                return null;
            }
        }

        public static SQLiteConnection? OpenOrCreateDatabase(string? filename, string? format)
        {
            string appName = GetString(Resource.String.app_name);
            return TileDownloadServices.OpenOrCreateDatabase(
                filename, format ?? TileFormat, appName,
                Fragment_Preferences.MinZoom, Fragment_Preferences.MaxZoom,
                "(c) OpenStreetMap contributors https://www.openstreetmap.org/copyright",
                "Offline database for " + appName);
        }

    }
}
