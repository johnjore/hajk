using hajk.Models;
using Mapsui.Tiling.Layers;
using Serilog;
using SharpGPX;
using SharpGPX.GPX1_1;
using SQLite;
using static hajk.TileCache;

namespace hajk
{
    internal static class DownloadRasterImageMap
    {
        /// <summary>Reference stored on the tiles downloaded for a POI. No GPX has this id, so deleting a GPX never removes them, and they are not purged as stale.</summary>
        internal const int PoiReferenceId = TileDownloadServices.PoiReferenceId;

        private const string ExportTileFormat = "png";

        /// <summary>Downloads all missing/stale tiles for the bounds, and adds the id to the reference of every tile.</summary>
        /// <returns><c>true</c> if the map is complete. <c>false</c> if the tile source can't be used for downloading (the user is told why),
        /// the database is not open, or tiles could not be downloaded.</returns>
        public static Task<bool> DownloadMapAsync(boundsType bounds, int id) =>
            DownloadMapAsync(
                zoom => TileDownloadServices.PlanTiles(
                    zoom, GPXUtils.GPXUtils.GetTileRange(zoom, bounds)), id);

        /// <summary>Downloads rendered-map tiles intersecting the 3 km corridor around each GPX segment.</summary>
        public static Task<bool> DownloadMapAsync(GpxClass gpx, int id)
        {
            var segments = TileDownloadServices.GetRouteSegments(gpx);
            return DownloadMapAsync(
                zoom => TileDownloadServices.PlanCorridorTiles(zoom, segments), id);
        }

        private static async Task<bool> DownloadMapAsync(
            Func<int, TileDownloadPlan?> createPlan, int id)
        {
            string? urlTemplate = await GetBulkDownloadUrlTemplateAsync();
            if (urlTemplate == null) return false;

            string databaseName = GetBrowseSourceName() + MbTilesFileExtension;
            string databasePath = Path.Combine(Fragment_Preferences.MapFolder, databaseName);
            if (TileDownloadServices.PersistentTileCache.SqlConn == null)
            {
                Log.Error("DownloadRasterImageMap - The tile cache database is not open, the map for {Id} is not downloaded", id);
                Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.map_tile_db_not_open_download));
                return false;
            }

            bool progressVisible = false;
            try
            {
                var progress = new TileProgress(showMissingCount: true);
                ShowProgress(TileCache.GetString(Resource.String.DownloadTiles), progress.InitialMessage);
                progressVisible = true;

                TimeSpan freshness = TimeSpan.FromDays(Fragment_Preferences.OfflineMaxAge);
                var work = await Task.Run(() =>
                {
                    var plans = new List<TileDownloadPlan>();
                    int zoomLevels = Fragment_Preferences.MaxZoom - Fragment_Preferences.MinZoom + 1;
                    for (int zoom = Fragment_Preferences.MinZoom; zoom <= Fragment_Preferences.MaxZoom; zoom++)
                    {
                        TileDownloadPlan? plan = createPlan(zoom);
                        if (plan == null) continue;

                        int missing = TileDownloadServices.CountTilesToDownload(
                            databasePath, plan, freshness, TileImageFormat.Any);
                        plans.Add(plan);
                        progress.AddCounts(plan.Total, missing);
                        progress.ReportCounting(zoom - Fragment_Preferences.MinZoom + 1, zoomLevels);
                        Log.Information(
                            "Zoom {Zoom}: {Total} tiles, {Missing} require download; total {TotalSum}, missing {MissingSum}",
                            zoom, plan.Total, missing, progress.Total, progress.Missing);
                    }
                    return plans;
                });

                if (work.Count == 0)
                {
                    Log.Information("No map tiles to download for {Id}", id);
                    return true;
                }

                int failedDownloads = 0;
                foreach (TileDownloadPlan plan in work)
                {
                    var result = await TileDownloadServices.DownloadTilesAsync(
                        databasePath,
                        "png",
                        Path.GetFileNameWithoutExtension(databaseName),
                        "© OpenStreetMap contributors https://www.openstreetmap.org/copyright",
                        "Offline rendered map tiles",
                        Fragment_Preferences.MinZoom,
                        Fragment_Preferences.MaxZoom,
                        plan,
                        freshness,
                        TileImageFormat.Any,
                        id,
                        (x, y, cancellationToken) => Task.FromResult(new HttpRequestMessage(
                            HttpMethod.Get, BuildTileUrl(urlTemplate, plan.Zoom, x, y))),
                        tileProcessed: progress.TileProcessed);
                    failedDownloads += result.Failed;
                }

                if (failedDownloads > 0)
                {
                    Utils.Misc.ShowToast(string.Format(
                        Platform.AppContext.GetString(Resource.String.failed_to_download_map_tiles), failedDownloads));
                    return false;
                }

                Log.Debug("Done downloading rendered map tiles for {Id}", id);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "DownloadRasterImageMap - DownloadMapAsync()");
                return false;
            }
            finally
            {
                if (progressVisible) Progressbar.UpdateProgressBar.Dismiss();
            }
        }

        /// <summary>Counts the tile coverage and route references in the selected rendered-map database.</summary>
        internal static (int Total, int Missing) GetTileStatus(GpxClass gpx, int id)
        {
            int total = 0;
            int missing = 0;
            string databasePath = Path.Combine(Fragment_Preferences.MapFolder,
                GetBrowseSourceName() + MbTilesFileExtension);
            TimeSpan freshness = TimeSpan.FromDays(Fragment_Preferences.OfflineMaxAge);

            for (int zoom = Fragment_Preferences.MinZoom; zoom <= Fragment_Preferences.MaxZoom; zoom++)
            {
                TileDownloadPlan plan = TileDownloadServices.PlanCorridorTiles(
                    zoom, TileDownloadServices.GetRouteSegments(gpx));
                if (plan == null) continue;

                total += plan.Total;
                missing += TileDownloadServices.CountTilesToDownload(
                    databasePath, plan, freshness, TileImageFormat.Any, id);
            }

            return (total, missing);
        }

        internal static Task<byte[]?> DownloadImageAsync(string imageUrl) =>
            TileDownloadServices.DownloadImageAsync(imageUrl);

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

                Mapsui.Map map = Fragments.Fragment_map.Map;
                var tileLayer = new TileLayer(tileSource)
                {
                    Name = Fragment_Preferences.TileLayerName,
                };
                tileLayer.Attribution.Margin = new Mapsui.MRect(8, 8, 8, 8);

                // The tile layer can be reloaded after restoring map tiles. Remove our old
                // supplementary links first so they are not stacked repeatedly.
                foreach (var oldWidget in map.Widgets
                    .OfType<Mapsui.Widgets.ButtonWidgets.HyperlinkWidget>()
                    .Where(widget => widget.Text is "Data © OpenStreetMap contributors" or "© OpenMapTiles" or "© OpenStreetMap contributors")
                    .ToList())
                {
                    map.Widgets.Remove(oldWidget);
                }

                string sourceName = TileCache.GetBrowseSourceName();
                if (sourceName.Equals("Thunderforest", StringComparison.OrdinalIgnoreCase))
                {
                    AddAttributionWidget(map, "Data © OpenStreetMap contributors", "https://www.openstreetmap.org/copyright", 30);
                }
                else if (sourceName.Equals("Stadia Maps", StringComparison.OrdinalIgnoreCase))
                {
                    AddAttributionWidget(map, "© OpenMapTiles", "https://openmaptiles.org/", 30);
                    AddAttributionWidget(map, "© OpenStreetMap contributors", "https://www.openstreetmap.org/copyright", 52);
                }

                map.Layers.Insert(0, tileLayer);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "DownloadRasterImageMap - LoadTileLayer()");
            }
        }

        /// <summary>Adds an additional provider credit as a native Mapsui hyperlink widget.</summary>
        private static void AddAttributionWidget(Mapsui.Map map, string text, string url, double bottomMargin)
        {
            map.Widgets.Add(new Mapsui.Widgets.ButtonWidgets.HyperlinkWidget
            {
                Text = text,
                Url = url,
                HorizontalAlignment = Mapsui.Widgets.HorizontalAlignment.Right,
                VerticalAlignment = Mapsui.Widgets.VerticalAlignment.Bottom,
                Margin = new Mapsui.MRect(8, bottomMargin, 8, bottomMargin),
            });
        }

        /// <summary>Copies the cached tiles covering the GPX into a new MBTiles file.</summary>
        public static async Task ExportMapTilesAsync(GpxClass gpx, string fileName)
        {
            SQLiteConnection? exportDb = null;
            bool progressVisible = false;

            try
            {
                if (TileDownloadServices.PersistentTileCache.SqlConn == null)
                {
                    Log.Error("DownloadRasterImageMap - The tile cache database is not open, there are no tiles to export");
                    Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.map_tile_db_not_open_export));
                    return;
                }

                //Save tiles here
                exportDb = TileDownloadServices.OpenOrCreateDatabase(fileName, ExportTileFormat);
                if (exportDb == null)
                {
                    return;
                }

                var progress = new TileProgress(showMissingCount: false);
                int totalTiles = TileDownloadServices.CountTilesInRoute(
                    gpx, Fragment_Preferences.MinZoom, Fragment_Preferences.MaxZoom);
                progress.AddCounts(totalTiles, totalTiles);
                progress.ReportCounting(1, 1);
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
                    Progressbar.UpdateProgressBar.Dismiss();
                }
            }
        }

        private static void ExportTiles(GpxClass gpx, SQLiteConnection exportDb, TileProgress progress)
        {
            SQLiteConnection source = TileDownloadServices.PersistentTileCache.SqlConn
                ?? throw new InvalidOperationException("The map tile database is not open");
            int skipped = TileDownloadServices.ExportTiles(gpx, source, exportDb, progress.TileProcessed);
            if (skipped > 0)
            {
                Utils.Misc.ShowToast(string.Format(
                    Platform.AppContext.GetString(Resource.String.map_tiles_export_skipped), skipped));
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
                ? string.Format(TileCache.GetString(Resource.String.tile_download_progress_with_missing), done, Total, remainingMissing)
                : string.Format(TileCache.GetString(Resource.String.tile_download_progress), done, Total);
            }
        }

        #endregion
    }
}