using Microsoft.Maui.Networking;
using Serilog;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace hajk
{
    /// <summary>
    /// Satellite source adapters. They contain only source identity, zoom, attribution, freshness,
    /// authentication and request construction; tile planning and storage live in TileDownloadServices.
    /// </summary>
    internal static class SatelliteTileCache
    {
        internal const string EoxDatabaseFileName = "EOXCloudless.mbtiles";
        internal const string CopernicusDatabaseFileName = "CopernicusSentinel.mbtiles";
        internal const string MapboxDatabaseFileName = "MapboxSatellite.mbtiles";
        internal const string DownloadPolicyPreferenceKey = "SatelliteDownloadPolicy";
        internal const string NeverDownloadPolicy = "never";
        internal const string AlwaysDownloadPolicy = "always";
        internal const string WifiOnlyDownloadPolicy = "wifi";
        internal const string UseMapboxSatellitePreferenceKey = "ThreeDMapSatellite";

        private const string TokenEndpoint =
            "https://identity.dataspace.copernicus.eu/auth/realms/CDSE/protocol/openid-connect/token";
        private const string ProcessEndpoint = "https://sh.dataspace.copernicus.eu/process/v1";
        private const string ProcessEvalscript =
            "//VERSION=3\n" +
            "function setup() { return { input: [\"B02\", \"B03\", \"B04\"], output: { id: \"default\", bands: 3 } }; }\n" +
            "function evaluatePixel(sample) { return [2.5 * sample.B04, 2.5 * sample.B03, 2.5 * sample.B02]; }";

        private static readonly SemaphoreSlim TokenLock = new(1, 1);
        private static string? _accessToken;
        private static string? _tokenClientId;
        private static string? _tokenCredentialFingerprint;
        private static DateTime _tokenExpiresUtc;

        private sealed class Provider
        {
            internal string Name { get; init; } = string.Empty;
            internal string DisplayName { get; init; } = string.Empty;
            internal string DatabaseFileName { get; init; } = string.Empty;
            internal int Zoom { get; init; }
            internal string Attribution { get; init; } = string.Empty;
            internal string Description { get; init; } = string.Empty;
            internal TimeSpan? CacheLifetime { get; init; }
            internal Func<int, int, CancellationToken, Task<HttpRequestMessage>> CreateRequestAsync { get; init; }
                = (_, _, _) => throw new NotImplementedException();
            internal Func<bool> IsConfigured { get; init; } = () => true;
        }

        internal static bool HasMapboxToken =>
            !string.IsNullOrWhiteSpace(Preferences.Get(Fragment_Preferences.MapboxTokenPreferenceKey, string.Empty));

        internal static bool IsSatelliteOnlyOfflineSource =>
            ShouldDownloadSatelliteTiles &&
            TileCache.GetBrowseSourceName().Equals(
                TileCache.OpenStreetMapSourceName, StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether satellite downloads are permitted by the saved policy on the current connection.</summary>
        internal static bool ShouldDownloadSatelliteTiles => IsDownloadAllowed(GetDownloadPolicy());

        internal static string GetDownloadPolicy() =>
            NormalizeDownloadPolicy(Preferences.Get(DownloadPolicyPreferenceKey, NeverDownloadPolicy));

        internal static string NormalizeDownloadPolicy(string? policy) =>
            policy?.Trim().ToLowerInvariant() switch
            {
                AlwaysDownloadPolicy => AlwaysDownloadPolicy,
                WifiOnlyDownloadPolicy => WifiOnlyDownloadPolicy,
                _ => NeverDownloadPolicy
            };

        private static bool IsDownloadAllowed(string policy) =>
            policy switch
            {
                AlwaysDownloadPolicy => true,
                WifiOnlyDownloadPolicy => HasWifiInternet(),
                _ => false
            };

        private static bool HasWifiInternet()
        {
            try
            {
                IConnectivity connectivity = Connectivity.Current;
                return HasWifiInternet(connectivity.NetworkAccess, connectivity.ConnectionProfiles);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Unable to determine Wi-Fi connectivity; skipping Wi-Fi-only satellite downloads");
                return false;
            }
        }

        private static bool HasWifiInternet(
            NetworkAccess networkAccess,
            IEnumerable<ConnectionProfile> connectionProfiles) =>
            networkAccess == NetworkAccess.Internet &&
            connectionProfiles.Contains(ConnectionProfile.WiFi);

        /// <summary>Cancels an active Wi-Fi-only download if Wi-Fi internet connectivity is lost.</summary>
        private sealed class DownloadSession : IDisposable
        {
            private readonly CancellationTokenSource _cancellation = new();
            private IConnectivity? _connectivity;
            private EventHandler<ConnectivityChangedEventArgs>? _connectivityChanged;

            internal CancellationToken Token => _cancellation.Token;

            internal DownloadSession(bool wifiOnly)
            {
                if (!wifiOnly)
                    return;

                try
                {
                    IConnectivity connectivity = Connectivity.Current;
                    _connectivity = connectivity;
                    EventHandler<ConnectivityChangedEventArgs> handler = (_, args) =>
                    {
                        if (!HasWifiInternet(args.NetworkAccess, args.ConnectionProfiles))
                        {
                            try { _cancellation.Cancel(); }
                            catch (ObjectDisposedException) { }
                        }
                    };
                    _connectivityChanged = handler;
                    connectivity.ConnectivityChanged += handler;

                    if (!HasWifiInternet(connectivity.NetworkAccess, connectivity.ConnectionProfiles))
                        _cancellation.Cancel();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Unable to monitor Wi-Fi connectivity; cancelling satellite downloads");
                    try { _cancellation.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            }

            public void Dispose()
            {
                IConnectivity? connectivity = _connectivity;
                EventHandler<ConnectivityChangedEventArgs>? handler = _connectivityChanged;
                if (connectivity != null && handler != null)
                    connectivity.ConnectivityChanged -= handler;

                _cancellation.Dispose();
            }
        }

        internal static bool HasSelectedProviderConfiguration
        {
            get
            {
                Provider provider = GetSelectedProvider();
                return provider.IsConfigured();
            }
        }

        internal static string SelectedProviderName => GetSelectedProvider().DisplayName;

        internal static bool IsValidJpeg(byte[]? data) =>
            TileDownloadServices.IsValidJpeg(data);

        internal static IReadOnlyDictionary<string, int> SatelliteDatabaseZooms =>
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                [EoxDatabaseFileName] = 14,
                [CopernicusDatabaseFileName] = 14,
                [MapboxDatabaseFileName] = 16
            };

        /// <summary>Downloads the selected provider over the same expanded bounds used for elevation and rendered maps.</summary>
        internal static async Task<bool> EnsureRouteTilesAsync(
            boundsType expandedBounds, int routeId, Action<int>? progress = null)
        {
            string policy = GetDownloadPolicy();
            if (!IsDownloadAllowed(policy))
            {
                Log.Information("Skipping satellite download because policy {Policy} does not permit downloads on this connection", policy);
                progress?.Invoke(100);
                return true;
            }

            using var downloadSession = new DownloadSession(policy == WifiOnlyDownloadPolicy);
            Provider provider = GetSelectedProvider();
            if (!provider.IsConfigured())
            {
                Log.Warning("Satellite downloads for {Provider} are not configured", provider.Name);
                return false;
            }

            AwesomeTiles.TileRange? range = GPXUtils.GPXUtils.GetTileRange(provider.Zoom, expandedBounds);
            string databasePath = Path.Combine(Fragment_Preferences.MapFolder, provider.DatabaseFileName);
            // Older Mapbox satellite caches may contain z15 and z16 tiles. The provider contract
            // is exactly one zoom per database, so remove legacy/out-of-policy rows before reuse.
            TileDownloadServices.RemoveTilesOutsideZoom(databasePath, provider.Zoom);
            TileDownloadPlan? plan = TileDownloadServices.PlanTiles(provider.Zoom, range);

            if (plan == null)
            {
                Log.Warning("No satellite tile range for {Provider} at zoom {Zoom}",
                    provider.Name, provider.Zoom);
                return false;
            }

            if (plan.Total == 0)
            {
                progress?.Invoke(100);
                return true;
            }

            Log.Information(
                "Downloading {Provider} satellite imagery at zoom {Zoom}: {TileCount} tiles for route {RouteId}",
                provider.Name, provider.Zoom, plan.Total, routeId);

            var result = await TileDownloadServices.DownloadTilesAsync(
                databasePath,
                "jpg",
                provider.DisplayName,
                provider.Attribution,
                provider.Description,
                provider.Zoom,
                provider.Zoom,
                plan,
                provider.CacheLifetime,
                TileImageFormat.Jpeg,
                routeId,
                provider.CreateRequestAsync,
                progress,
                cancellationToken: downloadSession.Token);

            Log.Information(
                "{Provider} satellite imagery for route {RouteId}: {Cached} cached, {Downloaded} downloaded, {Failed} failed",
                provider.Name, routeId, result.Cached, result.Downloaded, result.Failed);
            return result.Failed == 0;
        }

        internal static void RunDatabaseMaintenance()
        {
            foreach (Provider provider in GetProviders())
            {
                string path = Path.Combine(Fragment_Preferences.MapFolder, provider.DatabaseFileName);
                if (!File.Exists(path))
                    continue;

                try
                {
                    int outOfZoomRemoved = TileDownloadServices.RemoveTilesOutsideZoom(path, provider.Zoom);
                    int expiredRemoved = provider.CacheLifetime.HasValue
                        ? TileDownloadServices.PurgeExpiredTiles(path, provider.CacheLifetime.Value)
                        : 0;
                    using var connection = new SQLite.SQLiteConnection(path,
                        SQLite.SQLiteOpenFlags.ReadWrite | SQLite.SQLiteOpenFlags.FullMutex, true);
                    TileDownloadServices.RunMaintenance(connection, out int emptyRemoved, out int duplicatesRemoved);
                    if (emptyRemoved + duplicatesRemoved + expiredRemoved + outOfZoomRemoved > 0)
                        Log.Information(
                            "Maintained {Provider} database: {Empty} empty, {Duplicates} duplicate, {Expired} expired and {OutOfZoom} out-of-zoom tiles removed",
                            provider.DisplayName, emptyRemoved, duplicatesRemoved, expiredRemoved, outOfZoomRemoved);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Unable to maintain satellite database '{Database}'", provider.DatabaseFileName);
                }
            }
        }

        internal static async Task<int> RefreshCachedTilesAsync()
        {
            string policy = GetDownloadPolicy();
            if (!IsDownloadAllowed(policy))
            {
                Log.Debug("Skipping satellite cache refresh because policy {Policy} does not permit downloads on this connection", policy);
                return 0;
            }

            Provider provider = GetSelectedProvider();
            if (!provider.CacheLifetime.HasValue || !provider.IsConfigured())
                return 0;

            using var downloadSession = new DownloadSession(policy == WifiOnlyDownloadPolicy);
            string path = Path.Combine(Fragment_Preferences.MapFolder, provider.DatabaseFileName);
            return await TileDownloadServices.RefreshTilesAsync(
                path,
                provider.CacheLifetime.Value,
                TileImageFormat.Jpeg,
                (zoom, x, y, cancellationToken) => provider.CreateRequestAsync(x, y, cancellationToken),
                downloadSession.Token);
        }

        /// <summary>Purges provider-expired imagery; route references do not extend a provider's license cache lifetime.</summary>
        internal static void PurgeExpiredTiles()
        {
            foreach (Provider provider in GetProviders())
            {
                if (!provider.CacheLifetime.HasValue)
                    continue;

                string path = Path.Combine(Fragment_Preferences.MapFolder, provider.DatabaseFileName);
                int deleted = TileDownloadServices.PurgeExpiredTiles(path, provider.CacheLifetime.Value);
                if (deleted > 0)
                    Log.Information("Removed {Count} expired {Provider} satellite tiles", deleted, provider.Name);
            }
        }

        private static Provider GetSelectedProvider()
        {
            string key = Platform.AppContext.GetString(Resource.String.Satellite_Browse_Source);
            string selected = Preferences.Get(key, Fragment_Preferences.SatelliteBrowseSource);
            return GetProviders().FirstOrDefault(provider =>
                provider.Name.Equals(selected, StringComparison.OrdinalIgnoreCase)) ?? GetEoxProvider();
        }

        private static IReadOnlyList<Provider> GetProviders() =>
        [
            GetEoxProvider(),
            GetCopernicusProvider(),
            GetMapboxProvider()
        ];

        private static Provider GetEoxProvider()
        {
            return new Provider
            {
                Name = "EOX Cloudless",
                DisplayName = "EOX Cloudless",
                DatabaseFileName = EoxDatabaseFileName,
                Zoom = 14,
                Attribution = "EOxCloudless https://cloudless.eox.at by EOX IT Services GmbH (Contains modified Copernicus Sentinel data 2025; non-commercial use only)",
                Description = "EOX Sentinel-2 cloudless 2025 satellite imagery",
                CacheLifetime = null,
                CreateRequestAsync = (x, y, _) =>
                {
                    string url = string.Format(CultureInfo.InvariantCulture,
                        "https://tiles.maps.eox.at/wmts/1.0.0/s2cloudless-2025_3857/default/g/14/{0}/{1}.jpg",
                        y, x);
                    return Task.FromResult(new HttpRequestMessage(HttpMethod.Get, url));
                }

            };
        }

        private static Provider GetCopernicusProvider()
        {
            return new Provider
            {
                Name = "Copernicus Sentinel",
                DisplayName = "Copernicus Sentinel",
                DatabaseFileName = CopernicusDatabaseFileName,
                Zoom = 14,
                Attribution = "Contains modified Copernicus Sentinel-2 data",
                Description = "Copernicus Sentinel-2 L2A RGB satellite imagery",
                CacheLifetime = TimeSpan.FromDays(30),
                IsConfigured = () =>
                    !string.IsNullOrWhiteSpace(Preferences.Get("CopernicusClientId", string.Empty)) &&
                    !string.IsNullOrWhiteSpace(Preferences.Get("CopernicusClientSecret", string.Empty)),
                CreateRequestAsync = CreateCopernicusProcessRequestAsync
            };
        }

        private static Provider GetMapboxProvider()
        {
            return new Provider
            {
                Name = "Mapbox",
                DisplayName = "Mapbox Satellite",
                DatabaseFileName = MapboxDatabaseFileName,
                Zoom = 16,
                Attribution = "© Mapbox © Maxar",
                Description = "Mapbox satellite imagery",
                CacheLifetime = TimeSpan.FromDays(30),
                IsConfigured = () => HasMapboxToken,
                CreateRequestAsync = (x, y, _) =>
                {
                    string token = Preferences.Get(Fragment_Preferences.MapboxTokenPreferenceKey, string.Empty);
                    string url = string.Format(CultureInfo.InvariantCulture,
                        "https://api.mapbox.com/v4/mapbox.satellite/16/{0}/{1}.jpg90?access_token={2}",
                        x, y, Uri.EscapeDataString(token));
                    return Task.FromResult(new HttpRequestMessage(HttpMethod.Get, url));
                }
            };
        }

        private static async Task<HttpRequestMessage> CreateCopernicusProcessRequestAsync(
            int x, int y, CancellationToken cancellationToken)
        {
            // Copernicus uses a Process API request for the Web Mercator tile's geographic bounding box.
            const int zoom = 14;
            string token = await GetCopernicusAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            var bounds = GetTileBounds(zoom, x, y);
            DateTime now = DateTime.UtcNow;
            var requestBody = new
            {
                input = new
                {
                    bounds = new
                    {
                        bbox = new[] { bounds.West, bounds.South, bounds.East, bounds.North },
                        properties = new { crs = "http://www.opengis.net/def/crs/OGC/1.3/CRS84" }
                    },
                    data = new[]
                    {
                        new
                        {
                            type = "sentinel-2-l2a",
                            dataFilter = new
                            {
                                timeRange = new
                                {
                                    from = now.AddYears(-1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                                    to = now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
                                },
                                mosaickingOrder = "leastCC"
                            }
                        }
                    }
                },
                output = new
                {
                    width = 256,
                    height = 256,
                    responses = new[]
                    {
                        new { identifier = "default", format = new { type = "image/jpeg" } }
                    }
                },
                evalscript = ProcessEvalscript
            };

            var request = new HttpRequestMessage(HttpMethod.Post, ProcessEndpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            return request;
        }

        private static async Task<string> GetCopernicusAccessTokenAsync(CancellationToken cancellationToken)
        {
            string clientId = Preferences.Get("CopernicusClientId", string.Empty).Trim();
            string clientSecret = Preferences.Get("CopernicusClientSecret", string.Empty);
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
                throw new InvalidOperationException("Copernicus Data Space Client ID and Client Secret are required.");

            string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(clientSecret)));
            await TokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!string.IsNullOrEmpty(_accessToken) &&
                    _tokenClientId == clientId &&
                    _tokenCredentialFingerprint == fingerprint &&
                    DateTime.UtcNow < _tokenExpiresUtc.AddSeconds(-60))
                    return _accessToken;

                using HttpResponseMessage? response = await TileDownloadServices.SendWithRetryAsync(
                    _ => Task.FromResult(new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
                    {
                        Content = new FormUrlEncodedContent(new Dictionary<string, string>
                        {
                            ["grant_type"] = "client_credentials",
                            ["client_id"] = clientId,
                            ["client_secret"] = clientSecret
                        })
                    }), cancellationToken).ConfigureAwait(false);

                if (response == null || !response.IsSuccessStatusCode)
                    throw new HttpRequestException("Copernicus Data Space authentication failed.", null,
                        response?.StatusCode);

                using JsonDocument document = JsonDocument.Parse(
                    await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                string? accessToken = document.RootElement.TryGetProperty("access_token", out JsonElement tokenElement)
                    ? tokenElement.GetString() : null;
                int expiresIn = document.RootElement.TryGetProperty("expires_in", out JsonElement expiresElement)
                    ? expiresElement.GetInt32() : 1800;

                if (string.IsNullOrWhiteSpace(accessToken))
                    throw new InvalidDataException("Copernicus Data Space did not return an access token.");

                _accessToken = accessToken;
                _tokenClientId = clientId;
                _tokenCredentialFingerprint = fingerprint;
                _tokenExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn));
                return _accessToken;
            }
            finally
            {
                TokenLock.Release();
            }
        }

        private readonly record struct TileBounds(double West, double South, double East, double North);

        private static TileBounds GetTileBounds(int zoom, int x, int y)
        {
            double scale = Math.Pow(2, zoom);
            double west = x / scale * 360.0 - 180.0;
            double east = (x + 1) / scale * 360.0 - 180.0;
            double northRadians = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * y / scale)));
            double southRadians = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * (y + 1) / scale)));
            double north = northRadians * 180.0 / Math.PI;
            double south = southRadians * 180.0 / Math.PI;
            return new TileBounds(west, south, east, north);
        }

    }
}