using Mapsui.Projections;
using Serilog;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace hajk
{
    /// <summary>
    /// Sentinel-2 imagery from the Copernicus Data Space Ecosystem. It is not a tile server: every tile is rendered on request by the
    /// Sentinel Hub Process API. That API does not take a key in the URL, it requires an OAuth2 access token that is requested with
    /// the client ID and client secret of the user.
    /// </summary>
    internal static class CopernicusTiles
    {
        private const string TokenUrl = "https://identity.dataspace.copernicus.eu/auth/realms/CDSE/protocol/openid-connect/token";
        private const string DataType = "sentinel-2-l2a";
        private const string WebMercatorCrs = "http://www.opengis.net/def/crs/EPSG/0/3857";
        private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";
        private const int TileSizePixels = 256;

        //A tile shows the pixels of the least cloudy images of this period
        private const int CompositeMonths = 12;

        //A token that is about to expire is replaced, so it does not expire while a request is on its way
        private static readonly TimeSpan TokenExpiryMargin = TimeSpan.FromSeconds(60);

        //True color, see https://documentation.dataspace.copernicus.eu/APIs/SentinelHub/Process/Examples/S2L2A.html
        private const string EvalScript = """
            //VERSION=3
            function setup() {
              return { input: ["B02", "B03", "B04"], output: { bands: 3 } };
            }
            function evaluatePixel(sample) {
              return [2.5 * sample.B04, 2.5 * sample.B03, 2.5 * sample.B02];
            }
            """;

        private sealed record AccessToken(string ClientId, string ClientSecret, string Value, DateTime ExpiresUtc);

        //Tiles are downloaded in parallel, but the token is requested once. Token requests are rate limited
        private static readonly SemaphoreSlim TokenLock = new(1, 1);
        private static AccessToken? _token;

        private static string ClientId => Preferences.Get(TileCache.GetString(Resource.String.CopernicusClientId), string.Empty).Trim();

        private static string ClientSecret => Preferences.Get(TileCache.GetString(Resource.String.CopernicusClientSecret), string.Empty).Trim();

        /// <summary>Whether the client ID and the client secret are set in the preferences.</summary>
        internal static bool HasCredentials => ClientId.Length > 0 && ClientSecret.Length > 0;

        /// <summary>
        /// The credit that the Copernicus Sentinel data licence and Sentinel Hub require. The year is the year of the data: that of a tile is
        /// in the period before the tile was downloaded, so it is every year from the oldest tile on.
        /// </summary>
        /// <param name="oldestTileUtc">When the oldest tile was downloaded. Null if there are no tiles.</param>
        internal static string GetAttribution(DateTime? oldestTileUtc)
        {
            DateTime now = DateTime.UtcNow;
            int firstYear = (oldestTileUtc ?? now).AddMonths(-CompositeMonths).Year;

            string[] years = [.. Enumerable.Range(firstYear, now.Year - firstYear + 1).Select(year => year.ToString(CultureInfo.InvariantCulture))];
            string yearText = years.Length == 1 ? years[0] : string.Join(", ", years[..^1]) + " & " + years[^1];

            return $"Contains modified Copernicus Sentinel data {yearText} processed by Sentinel Hub";
        }

        /// <summary>Creates the request for a tile. <paramref name="y"/> must be the OSM (XYZ) row, not the TMS row.</summary>
        /// <param name="processUrl">The URL of the Process API.</param>
        internal static async Task<HttpRequestMessage> CreateRequestAsync(string processUrl, int zoom, int x, int y)
        {
            string accessToken = await GetAccessTokenAsync().ConfigureAwait(false)
                ?? throw new HttpRequestException("There is no access token for Copernicus Data Space");

            var request = new HttpRequestMessage(HttpMethod.Post, processUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(CreateProcessRequest(zoom, x, y)), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            return request;
        }

        /// <summary>
        /// Gets the access token. A token that is still valid is reused, as long as the client ID and the client secret are the same.
        /// </summary>
        /// <returns>The token, or <c>null</c> if signing in failed (it is logged).</returns>
        internal static async Task<string?> GetAccessTokenAsync()
        {
            string clientId = ClientId;
            string clientSecret = ClientSecret;

            await TokenLock.WaitAsync().ConfigureAwait(false);
            try
            {
                AccessToken? current = _token;
                if (current != null
                    && current.ClientId == clientId
                    && current.ClientSecret == clientSecret
                    && current.ExpiresUtc - TokenExpiryMargin > DateTime.UtcNow)
                {
                    return current.Value;
                }

                _token = await RequestAccessTokenAsync(clientId, clientSecret).ConfigureAwait(false);
                return _token?.Value;
            }
            finally
            {
                TokenLock.Release();
            }
        }

        private static async Task<AccessToken?> RequestAccessTokenAsync(string clientId, string clientSecret)
        {
            byte[]? response = await DownloadRasterImageMap.DownloadWithRetryAsync(() => Task.FromResult(new HttpRequestMessage(HttpMethod.Post, TokenUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = clientId,
                    ["client_secret"] = clientSecret,
                }),
            })).ConfigureAwait(false);

            if (response == null)
            {
                Log.Error("Copernicus - Unable to get an access token");
                return null;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(response);
                JsonElement root = document.RootElement;

                if (root.TryGetProperty("access_token", out JsonElement token)
                    && token.GetString() is { Length: > 0 } value
                    && root.TryGetProperty("expires_in", out JsonElement expiresIn)
                    && expiresIn.TryGetInt32(out int seconds))
                {
                    return new AccessToken(clientId, clientSecret, value, DateTime.UtcNow.AddSeconds(seconds));
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                Log.Error(ex, "Copernicus - The response to the access token request can't be read");
                return null;
            }

            Log.Error("Copernicus - The response to the access token request has no access token or expiry");
            return null;
        }

        /// <summary>The body of the Process API request: the least cloudy Sentinel-2 image of a Web Mercator tile.</summary>
        private static object CreateProcessRequest(int zoom, int x, int y)
        {
            (double minX, double minY, double maxX, double maxY) = GetTileBounds(zoom, x, y);
            DateTime now = DateTime.UtcNow;

            return new
            {
                input = new
                {
                    bounds = new
                    {
                        bbox = new[] { minX, minY, maxX, maxY },
                        properties = new { crs = WebMercatorCrs },
                    },
                    data = new[]
                    {
                        new
                        {
                            type = DataType,
                            dataFilter = new
                            {
                                timeRange = new
                                {
                                    from = now.AddMonths(-CompositeMonths).ToString(TimeFormat, CultureInfo.InvariantCulture),
                                    to = now.ToString(TimeFormat, CultureInfo.InvariantCulture),
                                },
                                mosaickingOrder = "leastCC",
                            },
                        },
                    },
                },
                output = new
                {
                    width = TileSizePixels,
                    height = TileSizePixels,
                    responses = new[] { new { identifier = "default", format = new { type = "image/jpeg" } } },
                },
                evalscript = EvalScript,
            };
        }

        /// <summary>The bounds of the tile in Web Mercator meters. <paramref name="y"/> is the OSM (XYZ) row, counted from the top.</summary>
        private static (double MinX, double MinY, double MaxX, double MaxY) GetTileBounds(int zoom, int x, int y)
        {
            (double halfWorld, _) = SphericalMercator.FromLonLat(180, 0);
            double tileSize = 2 * halfWorld / (1 << zoom);

            double minX = -halfWorld + x * tileSize;
            double maxY = halfWorld - y * tileSize;

            return (minX, maxY - tileSize, minX + tileSize, maxY);
        }
    }
}
