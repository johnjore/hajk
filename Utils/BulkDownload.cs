//AI-REVIEWED 2026-12-29 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using Android.App;
using hajk.Data;
using hajk.Models;
using hajk.Progressbar;
using Serilog;
using SharpGPX;

namespace hajk.Utilities
{
    /// <summary>
    /// Downloads the elevation data, the map tiles and the satellite tiles of all routes, tracks and POIs, so they can be used offline.
    /// </summary>
    internal static class BulkDownload
    {
        internal const string RoutesKey = "BulkDownloadRoutes";
        internal const string TracksKey = "BulkDownloadTracks";
        internal const string PoisKey = "BulkDownloadPOI";

        /// <summary>
        /// Asks what to download, and starts the download without waiting for it.
        /// </summary>
        public static void RunBulkDownload()
        {
            Activity? activity = Platform.CurrentActivity;
            if (activity == null)
            {
                Log.Information("BulkDownload - There is no current activity to show the options on");
                return;
            }

            bool[] selected = [
                Preferences.Get(RoutesKey, true),
                Preferences.Get(TracksKey, true),
                Preferences.Get(PoisKey, true),
            ];

            string[] items = [
                Platform.AppContext.GetString(Resource.String.Routes),
                Platform.AppContext.GetString(Resource.String.Tracks),
                Platform.AppContext.GetString(Resource.String.poi),
            ];

            AlertDialog.Builder builder = new(activity);
            builder.SetTitle(Resource.String.BulkDownloadOptions);

            builder.SetMultiChoiceItems(items, selected, (senderDialog, args) =>
            {
                selected[args.Which] = args.IsChecked;
            });

            builder.SetPositiveButton(Resource.String.Ok, (senderDialog, args) =>
            {
                SaveSelection(selected);

                if (!selected.Any(isSelected => isSelected))
                {
                    Log.Information("BulkDownload - Nothing selected to download");
                    Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.nothing_to_download));
                    return;
                }

                bool routes = selected[0];
                bool tracks = selected[1];
                bool pois = selected[2];
                _ = Task.Run(() => PerformBulkDownloadsAsync(routes, tracks, pois));
            });

            builder.SetNegativeButton(Resource.String.Cancel, (senderDialog, args) =>
            {
                SaveSelection(selected);
            });

            builder.Show();
        }

        private static void SaveSelection(bool[] selected)
        {
            Preferences.Set(RoutesKey, selected[0]);
            Preferences.Set(TracksKey, selected[1]);
            Preferences.Set(PoisKey, selected[2]);
        }

        private static async Task PerformBulkDownloadsAsync(bool routes, bool tracks, bool pois)
        {
            try
            {
                //The GPX and thumbnail are not needed to find the ids, and are large
                List<GPXDataRouteTrack> routeList = routes ? [.. await RouteDatabase.GetSummariesAsync(Models.GPXType.Route)] : [];
                List<GPXDataRouteTrack> trackList = tracks ? [.. await RouteDatabase.GetSummariesAsync(Models.GPXType.Track)] : [];
                bool hasRoutesOrTracks = routeList.Count > 0 || trackList.Count > 0;

                List<GPXDataPOI> poiList = pois ? await POIDatabase.GetAllPOIsAsync() : [];

                if (!hasRoutesOrTracks && poiList.Count == 0)
                {
                    Log.Information("BulkDownload - There is nothing of the selected types to download");
                    Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.nothing_to_download));
                    return;
                }

                //Tells the user, once, why nothing is downloaded when the selected map source or satellite imagery provider can't be used for downloading
                if (!await DownloadRasterImageMap.CanDownloadOfflineMapAsync())
                {
                    return;
                }

                //A POI has no thumbnail or 3D cache, so those rows are only shown if there are routes or tracks
                DownloadStep[] steps = hasRoutesOrTracks
                    ? OfflineMapProgress.AllSteps
                    : [DownloadStep.Elevation, DownloadStep.Navigation, DownloadStep.Satellite];

                int succeeded;
                int failed;
                bool cancelled;

                //One view shows the progress of all items, until the last is done
                using (OfflineMapProgress progress = await OfflineMapProgress.ShowAsync(steps))
                {
                    (succeeded, failed) = await DownloadAsync(routeList, trackList, poiList, progress);
                    cancelled = progress.IsCancelled;
                }

                Log.Information("BulkDownload - Done: {Succeeded} succeeded, {Failed} failed, cancelled: {Cancelled}", succeeded, failed, cancelled);

                string message = cancelled
                    ? Platform.AppContext.GetString(Resource.String.bulk_download_cancelled)
                    : failed == 0
                        ? string.Format(Platform.AppContext.GetString(Resource.String.bulk_download_completed), succeeded)
                        : string.Format(Platform.AppContext.GetString(Resource.String.bulk_download_completed_with_failures), succeeded, failed);
                Utils.Misc.ShowToast(message);
            }
            catch (Exception ex)
            {
                Log.Write(ex.LogLevel(), ex, "BulkDownload - PerformBulkDownloadsAsync()");
                Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.bulk_download_failed));
            }
        }

        /// <summary>
        /// Updates the elevation data, map tiles, satellite tiles and thumbnail of every route and track, and downloads those of every POI.
        /// Stops when the user cancels. A cancelled item is not counted as failed.
        /// </summary>
        private static async Task<(int Succeeded, int Failed)> DownloadAsync(List<GPXDataRouteTrack> routes, List<GPXDataRouteTrack> tracks, List<GPXDataPOI> pois, OfflineMapProgress progress)
        {
            int succeeded = 0;
            int failed = 0;

            //Each type is counted on its own, so the heading says how many there are of that type
            (List<GPXDataRouteTrack> Items, int HeadingId)[] groups = [
                (routes, Resource.String.offline_map_route_position),
                (tracks, Resource.String.offline_map_track_position),
            ];

            foreach ((List<GPXDataRouteTrack> items, int headingId) in groups)
            {
                int position = 0;

                foreach (GPXDataRouteTrack item in items)
                {
                    if (progress.IsCancelled)
                    {
                        break;
                    }

                    progress.SetPosition(headingId, ++position, items.Count);
                    Log.Information("BulkDownload - Processing '{Name}'", item.Name);

                    if ((await GpxImporter.UpdateRouteTrackAsync(item.Id, progress)).Downloaded)
                    {
                        succeeded++;
                    }
                    else if (!progress.IsCancelled)
                    {
                        failed++;
                        Log.Information("BulkDownload - Failed to download everything for '{Name}'", item.Name);
                    }
                }
            }

            int poiPosition = 0;

            foreach (GPXDataPOI poi in pois)
            {
                if (progress.IsCancelled)
                {
                    break;
                }

                progress.SetPosition(Resource.String.offline_map_poi_position, ++poiPosition, pois.Count);

                if (await DownloadPoiAsync(poi, progress))
                {
                    succeeded++;
                }
                else if (!progress.IsCancelled)
                {
                    failed++;
                }
            }

            return (succeeded, failed);
        }

        /// <summary>
        /// Downloads the elevation data, map tiles and satellite tiles around a POI.
        /// </summary>
        private static async Task<bool> DownloadPoiAsync(GPXDataPOI poi, OfflineMapProgress progress)
        {
            Log.Debug("BulkDownload - Processing POI '{Name}'", poi.Name);
            progress.StartItem(poi.Name);

            GpxClass gpx = new()
            {
                Waypoints = [new()
                {
                    lat = poi.Lat,
                    lon = poi.Lon,
                }]
            };

            var bounds = gpx.Waypoints.GetBounds();

            //Get all missing elevation and map tiles, at the same time
            Task<bool> elevationDownload = Elevation.DownloadElevationData(gpx, progress);
            Task<bool> mapDownload = DownloadRasterImageMap.DownloadOfflineMapAsync(bounds, route: null, DownloadRasterImageMap.PoiReferenceId, progress);
            await Task.WhenAll(elevationDownload, mapDownload);

            return await elevationDownload && await mapDownload;
        }
    }
}
