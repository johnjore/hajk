using Android.App;
using Android.App.Job;
using Android.Content;
using Android.OS;
using hajk.Models;
using Serilog;
using SQLite;
using System.Net;
using Microsoft.Maui.Networking;
using Microsoft.Maui.Storage;

namespace hajk
{
    /// <summary>Schedules provider-aware refresh of expired tiles in the local MBTiles caches.</summary>
    [Service(Name = "no.johnjore.hajk.TileRefreshJobService", Permission = "android.permission.BIND_JOB_SERVICE", Exported = false)]
    public sealed class TileRefreshJobService : JobService
    {
        private const int JobId = 16420;
        private CancellationTokenSource? _runCancellation;

        public static void UpdateSchedule(Context context)
        {
            var scheduler = (JobScheduler?)context.GetSystemService("jobscheduler");
            if (scheduler == null) return;

            if (!Preferences.Get("AutoRefreshMapTiles", false))
            {
                scheduler.Cancel(JobId);
                Log.Information("Automatic map tile refresh is disabled");
                return;
            }

            string network = Preferences.Get("AutoRefreshMapTilesNetwork", "wifi");
            //JobScheduler has no Wi-Fi-only constraint. Wake on connectivity, then enforce Wi-Fi
            //inside the job so metered Wi-Fi is not incorrectly excluded.
            NetworkType requiredNetwork = NetworkType.Any;

            var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(TileRefreshJobService)));
            var job = new JobInfo.Builder(JobId, component)
                .SetRequiredNetworkType(requiredNetwork)
                .SetPeriodic(TimeSpan.FromHours(24).Ticks / TimeSpan.TicksPerMillisecond)
                .SetPersisted(true)
                .Build();

            int result = scheduler.Schedule(job);
            Log.Information("Automatic map tile refresh scheduled (network: {Network}, result: {Result})", network, result);
        }

        public override bool OnStartJob(JobParameters? parameters)
        {
            _runCancellation = new CancellationTokenSource();
            _ = RunJobAsync(parameters, _runCancellation.Token);
            return true;
        }

        private async Task RunJobAsync(JobParameters? parameters, CancellationToken cancellationToken)
        {
            bool completed = false;
            try
            {
                if (!HasRequiredConnection())
                {
                    Log.Information("Tile refresh skipped: required network connection is not available");
                    completed = true;
                    return;
                }

                TileRefreshResult result = await TileRefresh.RunAsync(cancellationToken).ConfigureAwait(false);
                completed = true;

                Utils.Misc.ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.map_tiles_auto_refresh_done), result.Refreshed, result.Failed));
            }
            catch (OperationCanceledException)
            {
                Log.Information("Automatic map tile refresh was stopped");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileRefreshJobService - background refresh failed");
            }
            finally
            {
                if (parameters != null) JobFinished(parameters, !completed);
                _runCancellation?.Dispose();
                _runCancellation = null;
            }
        }

        public override bool OnStopJob(JobParameters? parameters)
        {
            _runCancellation?.Cancel();
            return true;
        }

        internal static bool HasRequiredConnection()
        {
            if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet) return false;

            string network = Preferences.Get("AutoRefreshMapTilesNetwork", "wifi");
            return network.Equals("any", StringComparison.OrdinalIgnoreCase)
                || Connectivity.Current.ConnectionProfiles.Contains(ConnectionProfile.WiFi);
        }
    }

    internal readonly record struct TileRefreshResult(int Refreshed, int Failed, int Skipped, int EmptyRemoved = 0, int DuplicatesRemoved = 0);

    /// <summary>
    /// Refreshes expired entries in each provider's own MBTiles file. Providers without an expiry policy
    /// are deliberately left alone; their normal interactive cache refresh remains in effect.
    /// </summary>
    internal static class TileRefresh
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };

        /// <summary>Runs the same provider-aware refresh as the scheduled job, then cleans every MBTiles database.</summary>
        internal static async Task<TileRefreshResult> RunMaintenanceAsync(CancellationToken cancellationToken)
        {
            TileRefreshResult refresh;
            if (TileRefreshJobService.HasRequiredConnection())
            {
                refresh = await RunAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                Log.Information("Database maintenance skipped automatic tile refresh because the required network is unavailable");
                refresh = new TileRefreshResult(0, 0, 0);
            }
            int emptyRemoved = 0, duplicatesRemoved = 0;

            foreach (string file in Directory.EnumerateFiles(Fragment_Preferences.MapFolder, "*" + TileCache.MbTilesFileExtension))
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var connection = new SQLiteConnection(file, SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex, true);
                EnsureExpiryColumn(connection);
                if (TileCache.MbTileCache.TryRunMaintenance(connection, out int empty, out int duplicates))
                {
                    emptyRemoved += empty;
                    duplicatesRemoved += duplicates;
                }
            }

            return refresh with { EmptyRemoved = emptyRemoved, DuplicatesRemoved = duplicatesRemoved };
        }

        internal static async Task<TileRefreshResult> RunAsync(CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(Fragment_Preferences.MapFolder);
            int refreshed = 0, failed = 0, skipped = 0;

            foreach (string file in Directory.EnumerateFiles(Fragment_Preferences.MapFolder, "*" + TileCache.MbTilesFileExtension))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string provider = Path.GetFileNameWithoutExtension(file);
                int? maxAgeDays = GetRefreshAgeDays(provider);
                bool usesHttpExpiry = provider.Equals("Stadia Maps", StringComparison.OrdinalIgnoreCase);

                if (maxAgeDays == null && !usesHttpExpiry)
                {
                    Log.Information("Tile refresh skipped for {Provider}: no scheduled expiry policy", provider);
                    skipped++;
                    continue;
                }

                MapSource? source = Fragment_Preferences.MapSources.FirstOrDefault(x => x.Name.Equals(provider, StringComparison.OrdinalIgnoreCase));
                if (source == null || string.IsNullOrWhiteSpace(source.Token))
                {
                    Log.Warning("Tile refresh skipped for {Provider}: provider configuration is unavailable", provider);
                    skipped++;
                    continue;
                }

                string token = Preferences.Get(source.Token, string.Empty);
                if (string.IsNullOrWhiteSpace(token))
                {
                    Log.Warning("Tile refresh skipped for {Provider}: API token is not configured", provider);
                    skipped++;
                    continue;
                }

                string urlTemplate = source.BaseUrl + token;
                using var connection = new SQLiteConnection(file, SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex, true);
                EnsureExpiryColumn(connection);

                if (usesHttpExpiry)
                {
                    const long StadiaDeviceCacheLimitBytes = 100L * 1024 * 1024;
                    long cacheBytes = connection.ExecuteScalar<long>("SELECT COALESCE(SUM(LENGTH(tile_data)), 0) FROM tiles WHERE tile_data IS NOT NULL");
                    if (cacheBytes > StadiaDeviceCacheLimitBytes)
                    {
                        Log.Warning("Stadia Maps cache is {Bytes} bytes, above the 100 MB per-device limit; automatic refresh is skipped", cacheBytes);
                        skipped++;
                        continue;
                    }
                }

                DateTime nowUtc = DateTime.UtcNow;
                List<MapTile> staleTiles;
                lock (connection)
                {
                    staleTiles = usesHttpExpiry
                        ? connection.Query<MapTile>("SELECT id, zoom_level, tile_column, tile_row, createDate, expiresDate, reference FROM tiles WHERE tile_data IS NOT NULL AND ((expiresDate IS NOT NULL AND expiresDate <= ?) OR (expiresDate IS NULL AND createDate <= ?)) ORDER BY COALESCE(expiresDate, createDate)",
                            nowUtc, nowUtc.AddDays(-Fragment_Preferences.OfflineMaxAge))
                        : connection.Query<MapTile>("SELECT id, zoom_level, tile_column, tile_row, createDate, expiresDate, reference FROM tiles WHERE tile_data IS NOT NULL AND (createDate <= ? OR (expiresDate IS NOT NULL AND expiresDate <= ?)) ORDER BY createDate",
                            nowUtc.AddDays(-maxAgeDays!.Value), nowUtc);
                }
                Log.Information("Tile refresh for {Provider}: {Count} expired tiles queued", provider, staleTiles.Count);

                foreach (MapTile tile in staleTiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int xyzY = TileCache.OsmToTms(tile.ZoomLevel, tile.TileRow);
                    string url = TileCache.BuildTileUrl(urlTemplate, tile.ZoomLevel, tile.TileColumn, xyzY);

                    try
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, url);
                        request.Headers.UserAgent.ParseAdd("hajk/1.0");
                        using HttpResponseMessage response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);

                        if (response.StatusCode != HttpStatusCode.OK)
                        {
                            failed++;
                            Log.Warning("Tile refresh failed for {Provider} {Zoom}/{X}/{Y}: HTTP {Status}", provider, tile.ZoomLevel, tile.TileColumn, xyzY, (int)response.StatusCode);
                            continue;
                        }

                        if (response.Headers.CacheControl?.NoStore == true)
                        {
                            failed++;
                            Log.Warning("Tile refresh skipped for {Provider} {Zoom}/{X}/{Y}: response is no-store", provider, tile.ZoomLevel, tile.TileColumn, xyzY);
                            continue;
                        }

                        byte[] data = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                        DateTime? expiresUtc = GetCacheExpiryUtc(response);
                        int updated;
                        lock (connection)
                        {
                            updated = connection.Execute("UPDATE tiles SET tile_data = ?, createDate = ?, expiresDate = ? WHERE id = ?",
                                data, DateTime.UtcNow, expiresUtc, tile.Id);
                        }
                        if (updated == 1)
                        {
                            refreshed++;
                        }
                        else
                        {
                            failed++;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        failed++;
                        Log.Warning(ex, "Tile refresh failed for {Provider} {Zoom}/{X}/{Y}", provider, tile.ZoomLevel, tile.TileColumn, xyzY);
                    }
                }
            }

            Log.Information("Automatic tile refresh completed: {Refreshed} refreshed, {Failed} failed, {Skipped} provider caches skipped", refreshed, failed, skipped);
            return new TileRefreshResult(refreshed, failed, skipped);
        }

        private static void EnsureExpiryColumn(SQLiteConnection connection)
        {
            try
            {
                connection.Execute("ALTER TABLE tiles ADD COLUMN expiresDate DATETIME NULL");
            }
            catch (SQLiteException)
            {
                //The column already exists.
            }
        }

        private static DateTime? GetCacheExpiryUtc(HttpResponseMessage response)
        {
            var cacheControl = response.Headers.CacheControl;
            if (cacheControl?.NoCache == true) return DateTime.UtcNow;
            if (cacheControl?.MaxAge is TimeSpan maxAge)
            {
                DateTimeOffset responseDate = response.Headers.Date ?? DateTimeOffset.UtcNow;
                TimeSpan age = response.Headers.Age ?? TimeSpan.Zero;
                return (responseDate + maxAge - age).UtcDateTime;
            }

            DateTimeOffset? expires = response.Content.Headers.Expires;
            return expires?.UtcDateTime;
        }

        /// <summary>Mapbox has a 30-day cache limit. Stadia uses the XYZ response's HTTP expiry.</summary>
        private static int? GetRefreshAgeDays(string provider)
        {
            return provider.Equals("Mapbox", StringComparison.OrdinalIgnoreCase) ? 30 : null;
        }
    }
}
