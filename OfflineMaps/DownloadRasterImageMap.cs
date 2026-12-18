using hajk.Models;
using Mapsui.Tiling.Layers;
using Serilog;
using SharpGPX;
using SharpGPX.GPX1_1;
using SQLite;
using System.Net;
using static hajk.OSMTileCache;

namespace hajk
{
    internal static class DownloadRasterImageMap
    {
                        private const string ExportTileFormat = "png";

        //One shared instance: creating a HttpClient per request exhausts sockets
        private static readonly HttpClient SharedHttpClient = OSMTileCache.CreateDownloadHttpClient();

        /// <summary>Downloads all missing/stale tiles for the bounds, and adds the id to the reference of every tile.</summary>
        /// <returns><c>true</c> if the map is complete. <c>false</c> if the tile source can't be used for downloading (the user is told why),
        /// the database is not open, or tiles could not be downloaded.</returns>
        public static async Task<bool> DownloadMapAsync(boundsType bounds, int id)
        {
            string? urlTemplate = await GetBulkDownloadUrlTemplateAsync();
            if (urlTemplate == null)
            {
                return false;
            }

            //Nothing can be saved without the database, so don't download anything
            if (TileDownloadServices.MbTileCache.SqlConn == null)
            {
                Log.Error("DownloadRasterImageMap - The tile cache database is not open, the map for {Id} is not downloaded", id);
                Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.map_tile_db_not_open_download));
                return false;
            }

            bool progressVisible = false;

            try
            {
                var progress = new TileProgress(showMissingCount: true);
                ShowProgress(OSMTileCache.GetString(Resource.String.DownloadTiles), progress.InitialMessage);
                progressVisible = true;

                //Count required tiles to download. Done off the calling thread, as this is a database lookup per tile
                var work = await Task.Run(() => TileDownloadServices.PlanTileRanges(
                    Fragment_Preferences.MinZoom,
                    Fragment_Preferences.MaxZoom,
                    zoom => GPXUtils.GPXUtils.GetTileRange(zoom, bounds),
                    TileDownloadServices.MbTileCache.SqlConn ?? throw new InvalidOperationException("The tile cache database is not open"),
                    TileDownloadServices.GetFreshnessCutoffUtc(Fragment_Preferences.OfflineMaxAge),
                    countMissing: true,
                    (zoom, total, missing, step, steps) =>
                    {
                        progress.AddCounts(total, missing);
                        progress.ReportCounting(step, steps);
                        Log.Information("Zoom level '{Zoom}': '{Total}' tiles, '{Missing}' to download. Totals: '{TotalSum}' tiles, '{MissingSum}' to download",
                            zoom, total, missing, progress.Total, progress.Missing);
                    }));
                if (work.Count == 0)
                {
                    Log.Information("No map tiles to download for {Id}", id);
                    return true;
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
                    Utils.Misc.ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.failed_to_download_map_tiles), failedDownloads));
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "DownloadRasterImageMap - DownloadMapAsync()");
                return false;
            }
            finally
            {
                if (progressVisible)
                {
                    Progressbar.UpdateProgressBar.Dismiss();
                }
            }
        }

        /// <summary>Counts the map tiles covering a GPX and how many are missing or stale.</summary>
        internal static (int Total, int Missing) GetTileStatus(GpxClass gpx, int id)
        {
            SQLiteConnection? database = TileDownloadServices.MbTileCache.SqlConn;
            return TileDownloadServices.GetRouteTileStatus(
                database,
                Fragment_Preferences.MinZoom,
                Fragment_Preferences.MaxZoom,
                zoom => GPXUtils.GPXUtils.GetTileRange(zoom, gpx),
                TileDownloadServices.GetFreshnessCutoffUtc(Fragment_Preferences.OfflineMaxAge),
                id);
        }

        /// <returns>The number of tiles that could not be downloaded</returns>
        private static async Task<int> DownloadTilesAsync(AwesomeTiles.TileRange range, int zoom, string urlTemplate, int id, TileProgress progress)
        {
            TileDownloadServices.Result result = await TileDownloadServices.DownloadDatabaseTilesAsync(
                TileDownloadServices.MbTileCache.SqlConn ?? throw new InvalidOperationException("The tile cache database is not open."),
                range,
                zoom,
                id,
                async (x, y) => await DownloadWithRetryAsync(TileDownloadServices.BuildTileUrl(urlTemplate, zoom, x, y))
                    ?? throw new HttpRequestException("The map tile could not be downloaded."),
                TileDownloadServices.IsValidPng,
                created => !TileDownloadServices.IsStale(created, TimeSpan.FromDays(Fragment_Preferences.OfflineMaxAge)),
                progress.TileProcessed,
                "map",
                validateCached: TileDownloadServices.IsValidPng);

            return result.Failed;
        }

        private static Task<byte[]> DownloadWithRetryAsync(string url) =>
            TileDownloadServices.DownloadWithRetryAsync(
                () => TileDownloadServices.DownloadHttpBytesAsync(SharedHttpClient, url, "map"),
                "map");

        internal static async Task<byte[]?> DownloadImageAsync(string imageUrl)
        {
            try
            {
                return await TileDownloadServices.DownloadHttpBytesAsync(
                    SharedHttpClient, imageUrl, "map").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Information(ex, "Map image download failed");
                return null;
            }
        }

        public static void LoadTileLayer()
        {
            try
            {
                var tileSource = OSMTileCache.CreateTileSource();
                if (tileSource == null)
                {
                    Log.Error("TileSource is null");
                    return;
                }

                var tileLayer = new TileLayer(tileSource)
                {
                    Name = Fragment_Preferences.TileLayerName,
                };
                Fragments.Fragment_map.Map.Layers.Insert(0, tileLayer);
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
                if (TileDownloadServices.MbTileCache.SqlConn == null)
                {
                    Log.Error("DownloadRasterImageMap - The tile cache database is not open, there are no tiles to export");
                    Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.map_tile_db_not_open_export));
                    return;
                }

                //Save tiles here
                exportDb = OpenOrCreateDatabase(fileName, ExportTileFormat);
                if (exportDb == null)
                {
                    return;
                }

                var progress = new TileProgress(showMissingCount: false);
                ShowProgress(OSMTileCache.GetString(Resource.String.ExportingTiles), progress.InitialMessage);
                progressVisible = true;

                SQLiteConnection target = exportDb;
                var work = TileDownloadServices.PlanTileRanges(
                    Fragment_Preferences.MinZoom,
                    Fragment_Preferences.MaxZoom,
                    zoom => GPXUtils.GPXUtils.GetTileRange(zoom, gpx),
                    TileDownloadServices.MbTileCache.SqlConn ?? throw new InvalidOperationException("The tile cache database is not open"),
                    TileDownloadServices.GetFreshnessCutoffUtc(Fragment_Preferences.OfflineMaxAge),
                    countMissing: false,
                    (zoom, total, missing, step, steps) =>
                    {
                        progress.AddCounts(total, missing);
                        progress.ReportCounting(step, steps);
                    });
                var result = await Task.Run(() => TileDownloadServices.ExportTiles(
                    TileDownloadServices.MbTileCache.SqlConn!, target, work, progress.TileProcessed));
                Log.Information("Exported {Exported} tiles, skipped {Skipped}", result.Exported, result.Skipped);
                if (result.Skipped > 0)
                {
                    Utils.Misc.ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.map_tiles_export_skipped), result.Skipped));
                }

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
                    Progressbar.UpdateProgressBar.Dismiss();
                }
            }
        }

        #region Progress

        //The progress bar can be used from any thread
        private static void ShowProgress(string title, string message)
        {
            _ = Progressbar.UpdateProgressBar.CreateGUIAsync(title);
            Progressbar.UpdateProgressBar.MessageBody = message;
        }

        /// <summary>
        /// Thread safe progress of a tile download/export. The first part of the progress bar is used while
        /// counting the tiles, the rest while processing them. Updates are throttled.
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

                Progressbar.UpdateProgressBar.Progress = percent;
                Progressbar.UpdateProgressBar.MessageBody = FormatMessage(done, remainingMissing);
            }

            private string FormatMessage(int done, int remainingMissing)
            {
                return _showMissingCount
                ? string.Format(OSMTileCache.GetString(Resource.String.tile_download_progress_with_missing), done, Total, remainingMissing)
                : string.Format(OSMTileCache.GetString(Resource.String.tile_download_progress), done, Total);
            }
        }

        #endregion
    }
}