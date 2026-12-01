using Android.Widget;
using Dasync.Collections;
using hajk.Models;
using Mapsui.Tiling.Layers;
using Serilog;
using SharpGPX;
using SharpGPX.GPX1_1;
using SQLite;
using System.Net;
using System.Net.Security;
using static hajk.TileCache;

namespace hajk
{
    internal static class DownloadRasterImageMap
    {
        /// <summary>Reference stored on the tiles downloaded for a POI. No GPX has this id, so deleting a GPX never removes them, and they are not purged as stale.</summary>
        internal const int PoiReferenceId = 999999;

        private const int MaxDownloadAttempts = 3;
        private const int RetryDelayMilliseconds = 1000;
        private const string ExportTileFormat = "png";

        //One shared instance: creating a HttpClient per request exhausts sockets
        private static readonly HttpClient SharedHttpClient = CreateHttpClient();

        private enum DownloadOutcome
        {
            Success,
            Retryable,
            Permanent,
        }

        /// <summary>Downloads all missing/stale tiles for the bounds, and adds the id to the reference of every tile.</summary>
        public static async Task DownloadMapAsync(boundsType bounds, int id)
        {
            string? urlTemplate = await GetBulkDownloadUrlTemplateAsync();
            if (urlTemplate == null)
            {
                return;
            }

            bool progressVisible = false;

            try
            {
                var progress = new TileProgress(showMissingCount: true);
                ShowProgress(TileCache.GetString(Resource.String.DownloadTiles), progress.InitialMessage);
                progressVisible = true;

                //Count required tiles to download. Done off the calling thread, as this is a database lookup per tile
                var work = await Task.Run(() => PlanZoomLevels(zoom => GPXUtils.GPXUtils.GetTileRange(zoom, bounds), progress, countMissing: true));
                if (work.Count == 0)
                {
                    Log.Information("No map tiles to download for {Id}", id);
                    return;
                }

                //Download missing tiles
                int failedDownloads = 0;
                foreach ((int zoom, AwesomeTiles.TileRange range) in work)
                {
                    failedDownloads += await DownloadTilesAsync(range, zoom, urlTemplate, id, progress);
                }

                Log.Debug("Done downloading map for {Id}", id);

                if (failedDownloads > 0)
                {
                    ShowToast($"{failedDownloads} map tiles failed to download");
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "DownloadRasterImageMap - DownloadMapAsync()");
            }
            finally
            {
                if (progressVisible)
                {
                    DismissProgress();
                }
            }
        }

        /// <summary>Counts the tiles in the range, and how many of them are missing or stale in the tile cache.</summary>
        public static (int TotalTiles, int MissingTiles) CountTiles(AwesomeTiles.TileRange range, int zoom)
        {
            int totalTiles = 0;
            int missingTiles = 0;

            try
            {
                DateTime cutoff = GetFreshnessCutoffUtc();

                foreach (var tile in range)
                {
                    totalTiles++;

                    if (!MbTileCache.HasFreshTile(zoom, tile.X, OsmToTms(zoom, tile.Y), cutoff))
                    {
                        missingTiles++;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "DownloadRasterImageMap - CountTiles()");
            }

            return (totalTiles, missingTiles);
        }

        /// <summary>Gets the tile range for every zoom level, and adds up the number of tiles to process.</summary>
        private static List<(int Zoom, AwesomeTiles.TileRange Range)> PlanZoomLevels(Func<int, AwesomeTiles.TileRange?> getRange, TileProgress progress, bool countMissing)
        {
            var work = new List<(int Zoom, AwesomeTiles.TileRange Range)>();
            int zoomLevels = Fragment_Preferences.MaxZoom - Fragment_Preferences.MinZoom + 1;

            for (int zoom = Fragment_Preferences.MinZoom; zoom <= Fragment_Preferences.MaxZoom; zoom++)
            {
                AwesomeTiles.TileRange? range = getRange(zoom);
                if (range == null)
                {
                    Log.Warning("No tile range for zoom level {Zoom}", zoom);
                    continue;
                }

                int totalTiles = 0;
                int missingTiles = 0;
                if (countMissing)
                {
                    (totalTiles, missingTiles) = CountTiles(range, zoom);
                }
                else
                {
                    totalTiles = range.Count;
                }

                progress.AddCounts(totalTiles, missingTiles);
                progress.ReportCounting(zoom - Fragment_Preferences.MinZoom + 1, zoomLevels);
                Log.Information("Zoom level '{Zoom}': '{Total}' tiles, '{Missing}' to download. Totals: '{TotalSum}' tiles, '{MissingSum}' to download", zoom, totalTiles, missingTiles, progress.Total, progress.Missing);

                if (totalTiles > 0)
                {
                    work.Add((zoom, range));
                }
            }

            return work;
        }

        /// <returns>The number of tiles that could not be downloaded</returns>
        private static async Task<int> DownloadTilesAsync(AwesomeTiles.TileRange range, int zoom, string urlTemplate, int id, TileProgress progress)
        {
            int failedDownloads = 0;

            try
            {
                await range.ParallelForEachAsync(async tile =>
                {
                    bool wasMissing = false;

                    try
                    {
                        (bool tileWasMissing, bool failed) = await ProcessTileAsync(zoom, tile.X, tile.Y, urlTemplate, id);
                        wasMissing = tileWasMissing;

                        if (failed)
                        {
                            Interlocked.Increment(ref failedDownloads);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Failed to process tile {Zoom}/{X}/{Y}", zoom, tile.X, tile.Y);
                        Interlocked.Increment(ref failedDownloads);
                    }

                    //Update progress as the tile is processed, even if unsuccessful
                    progress.TileProcessed(wasMissing);
                });
            }
            catch (Exception ex)
            {
                Log.Error(ex, "DownloadRasterImageMap - DownloadTilesAsync()");
            }

            return failedDownloads;
        }

        /// <summary>Downloads the tile when it is missing or stale, and makes sure it references the id.</summary>
        private static async Task<(bool WasMissing, bool Failed)> ProcessTileAsync(int zoom, int x, int y, string urlTemplate, int id)
        {
            int tmsY = OsmToTms(zoom, y);
            MapTile? existing = MbTileCache.FindTile(zoom, x, tmsY);

            MapTile maptile;
            bool wasMissing;
            bool changed = false;

            if (existing != null && !IsStale(existing.CreateDate))
            {
                //Tile blob is up to date. No need to download
                maptile = existing;
                wasMissing = false;
            }
            else
            {
                wasMissing = true;

                byte[]? data = await DownloadWithRetryAsync(BuildTileUrl(urlTemplate, zoom, x, y));
                if (data == null)
                {
                    return (wasMissing, true);
                }

                //Update the existing tile (keeps id and reference), or create a new one
                maptile = existing ?? new MapTile { Reference = string.Empty, ZoomLevel = zoom, TileColumn = x, TileRow = tmsY };
                maptile.TileData = data;
                maptile.CreateDate = DateTime.UtcNow;
                changed = true;
            }

            if (TileReferences.Add(maptile, id))
            {
                changed = true;
            }

            if (changed)
            {
                if (MBTilesWriter.WriteTile(maptile) == 0)
                {
                    Log.Error("Failed to write tile {Zoom}/{X}/{Y} to the database", zoom, x, tmsY);
                }
                else
                {
                    Log.Information("Zoomindex: {Zoom}, x/y/tmsY: {X}/{Y}/{TmsY}", zoom, x, y, tmsY);
                }
            }

            return (wasMissing, false);
        }

        private static async Task<byte[]?> DownloadWithRetryAsync(string url)
        {
            for (int attempt = 1; attempt <= MaxDownloadAttempts; attempt++)
            {
                (DownloadOutcome outcome, byte[]? data) = await TryDownloadAsync(url);

                if (outcome == DownloadOutcome.Success)
                {
                    return data;
                }

                if (outcome == DownloadOutcome.Permanent || attempt == MaxDownloadAttempts)
                {
                    break;
                }

                await Task.Delay(RetryDelayMilliseconds * attempt);
            }

            return null;
        }

        public static async Task<byte[]?> DownloadImageAsync(string imageUrl)
        {
            (DownloadOutcome outcome, byte[]? data) = await TryDownloadAsync(imageUrl);
            return outcome == DownloadOutcome.Success ? data : null;
        }

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (request, certificate, chain, sslPolicyErrors) => IsCertificateAcceptable(request, sslPolicyErrors),
            };

            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        }

        /// <summary>
        /// Certificates are validated as normal. The only exception is the Custom tile server selected in the
        /// preferences, as it may use a self-signed certificate.
        /// </summary>
        private static bool IsCertificateAcceptable(HttpRequestMessage? request, SslPolicyErrors sslPolicyErrors)
        {
            if (sslPolicyErrors == SslPolicyErrors.None)
            {
                return true;
            }

            string? host = request?.RequestUri?.Host;
            if (host == null || !IsCustomServerHost(host))
            {
                return false;
            }

            Log.Debug("Accepting an unverified certificate for the custom tile server ({SslPolicyErrors})", sslPolicyErrors);
            return true;
        }

        private static async Task<(DownloadOutcome Outcome, byte[]? Data)> TryDownloadAsync(string url)
        {
            //The URL is not logged: it contains the access token
            try
            {
                using HttpResponseMessage response = await SharedHttpClient.GetAsync(url).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.OK)
                {
                    byte[] data = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    return (DownloadOutcome.Success, data);
                }

                //Retry timeouts, rate limiting and server errors. Anything else (401, 403, 404...) will not change by asking again
                bool retryable = response.StatusCode == HttpStatusCode.RequestTimeout
                    || response.StatusCode == HttpStatusCode.TooManyRequests
                    || (int)response.StatusCode >= 500;

                Log.Warning("Tile download failed with status {StatusCode}", (int)response.StatusCode);
                return (retryable ? DownloadOutcome.Retryable : DownloadOutcome.Permanent, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                Log.Warning(ex, "Tile download failed");
                return (DownloadOutcome.Retryable, null);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "DownloadRasterImageMap - TryDownloadAsync()");
                return (DownloadOutcome.Permanent, null);
            }
        }

        public static void LoadTileLayer()
        {
            try
            {
                var tileSource = TileCache.CreateTileSource();
                if (tileSource == null)
                {
                    Log.Error("TileSource is null");
                    return;
                }

                var tileLayer = new TileLayer(tileSource)
                {
                    Name = Fragment_Preferences.TileLayerName,
                };
                Fragments.Fragment_map.map.Layers.Insert(0, tileLayer);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "DownloadRasterImageMap - LoadTileLayer()");
            }
        }

        /// <summary>Copies the cached tiles covering the GPX into a new MBTiles file.</summary>
        public static async Task ExportMapTilesAsync(GpxClass gpx, string fileName)
        {
            SQLiteConnection? exportDb = null;
            bool progressVisible = false;

            try
            {
                //Save tiles here
                exportDb = OpenOrCreateDatabase(fileName, ExportTileFormat);
                if (exportDb == null)
                {
                    return;
                }

                var progress = new TileProgress(showMissingCount: false);
                ShowProgress(TileCache.GetString(Resource.String.ExportingTiles), progress.InitialMessage);
                progressVisible = true;

                SQLiteConnection target = exportDb;
                await Task.Run(() => ExportTiles(gpx, target, progress));

                Log.Debug("Done exporting tiles to '{FileName}'", fileName);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "DownloadRasterImageMap - ExportMapTilesAsync()");
            }
            finally
            {
                exportDb?.Dispose();

                if (progressVisible)
                {
                    DismissProgress();
                }
            }
        }

        private static void ExportTiles(GpxClass gpx, SQLiteConnection exportDb, TileProgress progress)
        {
            var work = PlanZoomLevels(zoom => GPXUtils.GPXUtils.GetTileRange(zoom, gpx), progress, countMissing: false);

            int exported = 0;
            int skipped = 0;

            //One transaction for the whole export, instead of one per tile
            exportDb.RunInTransaction(() =>
            {
                foreach ((int zoom, AwesomeTiles.TileRange range) in work)
                {
                    foreach (var tile in range)
                    {
                        try
                        {
                            MapTile? maptile = MbTileCache.FindTile(zoom, tile.X, OsmToTms(zoom, tile.Y));
                            if (maptile == null)
                            {
                                //Never downloaded
                                skipped++;
                                Log.Warning("Tile {Zoom}/{X}/{Y} is not in the tile cache and is not exported", zoom, tile.X, tile.Y);
                            }
                            else
                            {
                                //Clear the ID and reference
                                maptile.Id = 0;
                                maptile.Reference = string.Empty;

                                exportDb.Insert(maptile);
                                exported++;
                            }
                        }
                        catch (Exception ex)
                        {
                            skipped++;
                            Log.Error(ex, "Failed to export tile {Zoom}/{X}/{Y}", zoom, tile.X, tile.Y);
                        }

                        progress.TileProcessed(wasMissing: false);
                    }
                }
            });

            Log.Information("Exported {Exported} tiles, skipped {Skipped}", exported, skipped);

            if (skipped > 0)
            {
                ShowToast($"{skipped} map tiles were not exported");
            }
        }

        #region Progress / UI

        //Progress is reported from worker threads, so every UI call is marshalled to the main thread here
        private static void ShowProgress(string title, string message)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                _ = Progressbar.UpdateProgressBar.CreateGUIAsync(title);
                Progressbar.UpdateProgressBar.Progress = 0;
                Progressbar.UpdateProgressBar.MessageBody = message;
            });
        }

        private static void DismissProgress()
        {
            MainThread.BeginInvokeOnMainThread(() => Progressbar.UpdateProgressBar.Dismiss());
        }

        private static void ShowToast(string message)
        {
            MainThread.BeginInvokeOnMainThread(() => Toast.MakeText(Platform.AppContext, message, ToastLength.Long)?.Show());
        }

        /// <summary>
        /// Thread safe progress of a tile download/export. The first part of the progress bar is used while
        /// counting the tiles, the rest while processing them. UI updates are throttled.
        /// </summary>
        private sealed class TileProgress
        {
            private const int CountingPercent = 10;
            private const long MinReportIntervalMilliseconds = 250;

            private readonly bool _showMissingCount;
            private int _done;
            private int _remainingMissing;
            private long _lastReportTick;

            public TileProgress(bool showMissingCount)
            {
                _showMissingCount = showMissingCount;
            }

            public int Total { get; private set; }

            public int Missing { get; private set; }

            public string InitialMessage => FormatMessage(0, Missing);

            //Only called while counting, which is single threaded
            public void AddCounts(int total, int missing)
            {
                Total += total;
                Missing += missing;
                _remainingMissing += missing;
            }

            public void ReportCounting(int step, int steps)
            {
                int percent = Math.Min(CountingPercent, step * CountingPercent / Math.Max(steps, 1));
                Report(percent, 0, _remainingMissing, force: true);
            }

            public void TileProcessed(bool wasMissing)
            {
                int done = Interlocked.Increment(ref _done);
                int remainingMissing = wasMissing ? Interlocked.Decrement(ref _remainingMissing) : Volatile.Read(ref _remainingMissing);

                int percent = Total == 0 ? 100 : CountingPercent + (int)((long)done * (100 - CountingPercent) / Total);
                Report(Math.Min(percent, 100), done, remainingMissing, force: done >= Total);
            }

            private void Report(int percent, int done, int remainingMissing, bool force)
            {
                if (!force)
                {
                    long now = Environment.TickCount64;
                    long last = Interlocked.Read(ref _lastReportTick);
                    if (now - last < MinReportIntervalMilliseconds || Interlocked.CompareExchange(ref _lastReportTick, now, last) != last)
                    {
                        return;
                    }
                }

                string message = FormatMessage(done, remainingMissing);
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    Progressbar.UpdateProgressBar.Progress = percent;
                    Progressbar.UpdateProgressBar.MessageBody = message;
                });
            }

            private string FormatMessage(int done, int remainingMissing)
            {
                return _showMissingCount ? $"{done} of {Total} - ({remainingMissing})" : $"{done} of {Total}";
            }
        }

        #endregion
    }
}