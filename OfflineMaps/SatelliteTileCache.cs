using hajk.Models;
using Serilog;
using SharpGPX;
using SharpGPX.GPX1_1;
using SQLite;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace hajk
{
    /// <summary>
    /// Downloads the selected satellite provider into its own MBTiles database.
    /// Provider databases are intentionally isolated from each other and from rendered map tiles.
    /// </summary>
    internal static class SatelliteTileCache
    {
        private const string EoxFile = "EOXCloudless.mbtiles";
        private const string CopernicusFile = "CopernicusSentinel.mbtiles";
        private const string MapboxFile = "MapboxSatellite.mbtiles";
        private const int EoxZoom = 14;
        private const int CopernicusZoom = 14;
        private const int MapboxZoom = 16;
        private const int MapboxMaxAgeDays = 30;
        private const string EoxAttribution = "EOxCloudless https://cloudless.eox.at by EOX IT Services GmbH (Contains modified Copernicus Sentinel data 2025)";
        private const string CopernicusAttribution = "Contains modified Copernicus Sentinel data";
        private const string MapboxAttribution = "© Mapbox © Maxar";
        private const string CopernicusTokenUrl = "https://identity.dataspace.copernicus.eu/auth/realms/CDSE/protocol/openid-connect/token";
        private const string CopernicusProcessUrl = "https://sh.dataspace.copernicus.eu/process/v1";
        private const string CopernicusEvalscript = "//VERSION=3\nfunction setup(){return {input:[{bands:[\"B04\",\"B03\",\"B02\"]}],output:{bands:3}};}\nfunction evaluatePixel(s){return [2.5*s.B04,2.5*s.B03,2.5*s.B02];}";
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };
        private static readonly SemaphoreSlim TokenLock = new(1, 1);
        private static string? _copernicusAccessToken;
        private static DateTime _copernicusTokenExpiryUtc;

        private sealed record Provider(string Name, int Zoom, string FileName, string Format, string Attribution);

        private static string SelectedSource =>
            Preferences.Get(Platform.AppContext.GetString(Resource.String.Satellite_Browse_Source),
                Fragment_Preferences.SatelliteBrowseSource);

        private static Provider? GetProvider() => SelectedSource switch
        {
            "EOX Cloudless" => new Provider("EOX Cloudless", EoxZoom, EoxFile, "jpg", EoxAttribution),
            "Copernicus Sentinel" => new Provider("Copernicus Sentinel", CopernicusZoom, CopernicusFile, "jpg", CopernicusAttribution),
            "Mapbox" => new Provider("Mapbox", MapboxZoom, MapboxFile, "jpg", MapboxAttribution),
            _ => null
        };

        internal static bool ValidateSelectedProvider(out string error)
        {
            error = string.Empty;
            Provider? provider = GetProvider();
            if (provider == null)
            {
                error = $"Unknown satellite imagery provider: {SelectedSource}";
                return false;
            }
            if (provider.Name == "Mapbox" &&
                string.IsNullOrWhiteSpace(Preferences.Get("MapboxToken", string.Empty)))
            {
                error = "Mapbox Satellite requires the Mapbox token in Settings → Map Tile Sources.";
                return false;
            }
            if (provider.Name == "Copernicus Sentinel")
            {
                string id = Preferences.Get("CopernicusClientId", string.Empty);
                string secret = Preferences.Get("CopernicusClientSecret", string.Empty);
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secret))
                {
                    error = "Copernicus Sentinel requires both Client ID and Client Secret in Settings → Satellite Imagery.";
                    return false;
                }
            }
            return true;
        }

        internal static async Task<bool> DownloadRouteAsync(GpxClass gpx, int routeId, boundsType tileBounds)
        {
            if (!ValidateSelectedProvider(out string error))
            {
                Log.Information("Satellite download skipped: {Reason}", error);
                return false;
            }

            Provider provider = GetProvider()!;
            AwesomeTiles.TileRange? tileRange = GPXUtils.GPXUtils.GetTileRange(provider.Zoom, tileBounds);
            if (tileRange == null || tileRange.Count == 0)
            {
                Log.Information("Satellite download skipped: no tile range could be determined for the GPX");
                return false;
            }

            string databasePath = Path.Combine(Fragment_Preferences.MapFolder, provider.FileName);
            TileDownloadServices.Result result = await TileDownloadServices.DownloadProviderTilesAsync(
                databasePath,
                provider.Format,
                Platform.AppContext.GetString(Resource.String.app_name) + " " + provider.Name,
                provider.Zoom,
                provider.Attribution,
                provider.Name + " satellite imagery",
                tileRange,
                routeId,
                (x, y) => TileDownloadServices.DownloadWithRetryAsync(
                    () => DownloadTileAsync(provider, x, y), provider.Name),
                TileDownloadServices.IsValidJpeg,
                created => provider.Name != "Mapbox" ||
                    (DateTime.UtcNow - created).TotalDays < MapboxMaxAgeDays,
                provider.Name);

            Log.Information(
                "Satellite {Provider} z{Zoom}: {Required} required, {Cached} reused, {Downloaded} downloaded, {Failed} failed; {Database}",
                provider.Name, provider.Zoom, tileRange.Count, result.Cached, result.Downloaded, result.Failed, databasePath);

            return result.Failed == 0;
        }

        private static readonly string[] SatelliteDatabaseFiles = { EoxFile, CopernicusFile, MapboxFile };

        internal static bool IsSatelliteDatabaseFile(string fileName)
        {
            return SatelliteDatabaseFiles.Any(name =>
                fileName.StartsWith(name, StringComparison.OrdinalIgnoreCase));
        }

        internal static void BackupDatabases(string destinationFolder) =>
            TileDownloadServices.BackupDatabases(
                Fragment_Preferences.MapFolder, destinationFolder, SatelliteDatabaseFiles);

        /// <summary>Releases this route's references from every satellite provider database.</summary>
        internal static void RemoveRouteReferences(GpxClass gpx, int routeId)
        {
            var databases = new[]
            {
                (EoxFile, EoxZoom),
                (CopernicusFile, CopernicusZoom),
                (MapboxFile, MapboxZoom)
            };
            TileDownloadServices.RemoveRouteReferences(
                Fragment_Preferences.MapFolder,
                databases,
                GpxImporter.ExpandTileBounds(gpx.GetBounds()),
                routeId);
        }

        private static Task<byte[]> DownloadTileAsync(Provider provider, int x, int y) =>
            provider.Name switch
            {
                "EOX Cloudless" => DownloadEoxAsync(provider.Zoom, x, y),
                "Mapbox" => DownloadMapboxAsync(provider.Zoom, x, y),
                "Copernicus Sentinel" => DownloadCopernicusAsync(provider.Zoom, x, y),
                _ => throw new InvalidOperationException("Unsupported satellite provider")
            };

        private static async Task<byte[]> DownloadEoxAsync(int z,int x,int y)
        {
            string layer=Fragment_Preferences.DefaultEoxCloudlessLayer+"_3857";
            string url=$"https://tiles.maps.eox.at/wmts/1.0.0/{layer}/default/g/{z}/{y}/{x}.jpg";
            using var response=await Http.GetAsync(url);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync();
        }

        private static async Task<byte[]> DownloadMapboxAsync(int z,int x,int y)
        {
            string token=Preferences.Get("MapboxToken",string.Empty);
            string url=$"https://api.mapbox.com/v4/mapbox.satellite/{z}/{x}/{y}.jpg90?access_token={Uri.EscapeDataString(token)}";
            using var response=await Http.GetAsync(url);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync();
        }

        private static async Task<byte[]> DownloadCopernicusAsync(int z,int x,int y)
        {
            string token=await GetCopernicusTokenAsync();
            const double world=40075016.68557849;
            double size=world/(1<<z), half=world/2;
            double minX=x*size-half, maxX=minX+size;
            double maxY=half-y*size, minY=maxY-size;
            var request=new
            {
                input=new
                {
                    bounds=new { bbox=new[]{minX,minY,maxX,maxY}, properties=new { crs="http://www.opengis.net/def/crs/EPSG/0/3857" } },
                    data=new[]{ new { type="sentinel-2-l2a", dataFilter=new {
                        timeRange=new { from=DateTime.UtcNow.AddMonths(-12).ToString("yyyy-MM-ddTHH:mm:ssZ",CultureInfo.InvariantCulture),
                                        to=DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ",CultureInfo.InvariantCulture) },
                        maxCloudCoverage=60, mosaickingOrder="leastCC"
                    } } }
                },
                output=new { width=256,height=256,responses=new[]{new { identifier="default",format=new { type="image/jpeg" } }} },
                evalscript=CopernicusEvalscript
            };
            using var message=new HttpRequestMessage(HttpMethod.Post,CopernicusProcessUrl);
            message.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
            message.Content=new StringContent(JsonSerializer.Serialize(request),Encoding.UTF8,"application/json");
            using var response=await Http.SendAsync(message);
            if(!response.IsSuccessStatusCode)
            {
                string body=await response.Content.ReadAsStringAsync();
                if(body.Length>400) body=body[..400];
                throw new HttpRequestException($"Copernicus Process API returned HTTP {(int)response.StatusCode}: {body}",null,response.StatusCode);
            }
            return await response.Content.ReadAsByteArrayAsync();
        }

        private static async Task<string> GetCopernicusTokenAsync()
        {
            await TokenLock.WaitAsync();
            try
            {
                if(!string.IsNullOrEmpty(_copernicusAccessToken) && DateTime.UtcNow<_copernicusTokenExpiryUtc)
                    return _copernicusAccessToken;
                string clientId=Preferences.Get("CopernicusClientId",string.Empty);
                string clientSecret=Preferences.Get("CopernicusClientSecret",string.Empty);
                using var content=new FormUrlEncodedContent(new Dictionary<string,string>
                {
                    ["grant_type"]="client_credentials",["client_id"]=clientId,["client_secret"]=clientSecret
                });
                using var response=await Http.PostAsync(CopernicusTokenUrl,content);
                if(!response.IsSuccessStatusCode)
                {
                    string body=await response.Content.ReadAsStringAsync();
                    if(body.Length>300) body=body[..300];
                    throw new HttpRequestException($"Copernicus OAuth returned HTTP {(int)response.StatusCode}: {body}",null,response.StatusCode);
                }
                using JsonDocument json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                _copernicusAccessToken=json.RootElement.GetProperty("access_token").GetString()
                    ?? throw new InvalidDataException("Copernicus OAuth response did not contain an access token.");
                int expires=json.RootElement.TryGetProperty("expires_in",out var exp)?exp.GetInt32():1800;
                _copernicusTokenExpiryUtc=DateTime.UtcNow.AddSeconds(Math.Max(60,expires-60));
                return _copernicusAccessToken;
            }
            finally { TokenLock.Release(); }
        }
    }
}
