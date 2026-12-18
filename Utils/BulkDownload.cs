using Android.App;
using hajk.Data;
using hajk.Models;
using Serilog;
using SharpGPX;

namespace hajk.Utilities
{
    /// <summary>
    /// Downloads the elevation data and the map tiles of all routes, tracks and POIs, so they can be used offline.
    /// </summary>
    internal static class BulkDownload
    {
        private const string RoutesKey = "BulkDownloadRoutes";
        private const string TracksKey = "BulkDownloadTracks";
        private const string PoisKey = "BulkDownloadPOI";

        /// <summary>
        /// Asks what to download, and starts the download without waiting for it.
        /// </summary>
        public static void RunBulkDownload()
        {
            Activity? activity = Platform.CurrentActivity;
            if (activity == null)
            {
                Log.Warning("BulkDownload - There is no current activity to show the options on");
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
                    Log.Warning("BulkDownload - Nothing selected to download");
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
                bool satelliteEnabled = Preferences.Get(SatelliteTileCache.DownloadPreferenceKey, false);

                if (SatelliteTileCache.IsSatelliteOnlyOfflineSource)
                {
                    if (!SatelliteTileCache.HasSelectedProviderConfiguration)
                    {
                        Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.satellite_provider_configuration_missing));
                        return;
                    }

                    // Satellite imagery is a GPX route/track corridor, not a POI basemap.
                    if (pois)
                    {
                        pois = false;
                        Log.Information("BulkDownload - Skipping POI imagery: the selected satellite provider downloads are route/track-only");
                    }

                    if (!routes && !tracks)
                    {
                        Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.satellite_bulk_download_routes_tracks_only));
                        return;
                    }
                }
                else if (!satelliteEnabled && await TileCache.GetBulkDownloadUrlTemplateAsync() == null)
                {
                    return;
                }

                int succeeded = 0;
                int failed = 0;

                if (routes)
                {
                    (int routesSucceeded, int routesFailed) = await UpdateRoutesOrTracksAsync(Models.GPXType.Route);
                    succeeded += routesSucceeded;
                    failed += routesFailed;
                }

                if (tracks)
                {
                    (int tracksSucceeded, int tracksFailed) = await UpdateRoutesOrTracksAsync(Models.GPXType.Track);
                    succeeded += tracksSucceeded;
                    failed += tracksFailed;
                }

                if (pois)
                {
                    (int poisSucceeded, int poisFailed) = await DownloadPoisAsync();
                    succeeded += poisSucceeded;
                    failed += poisFailed;
                }

                Log.Information("BulkDownload - Done: {Succeeded} succeeded, {Failed} failed", succeeded, failed);
                Utils.Misc.ShowToast(failed == 0 ? string.Format(Platform.AppContext.GetString(Resource.String.bulk_download_completed), succeeded) : string.Format(Platform.AppContext.GetString(Resource.String.bulk_download_completed_with_failures), succeeded, failed));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "BulkDownload - PerformBulkDownloadsAsync()");
                Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.bulk_download_failed));
            }
        }

        /// <summary>
        /// Updates the elevation data, map tiles and thumbnail of every route or track.
        /// </summary>
        private static async Task<(int Succeeded, int Failed)> UpdateRoutesOrTracksAsync(Models.GPXType type)
        {
            int succeeded = 0;
            int failed = 0;

            //The GPX and thumbnail are not needed to find the ids, and are large
            List<GPXDataRouteTrack> items = await RouteDatabase.GetSummariesAsync(type);

            foreach (GPXDataRouteTrack item in items)
            {
                Log.Information("BulkDownload - Processing '{Name}'", item.Name);

                if (await GpxImporter.UpdateRouteTrackAsync(item.Id))
                {
                    succeeded++;
                }
                else
                {
                    failed++;
                    Log.Warning("BulkDownload - Failed to update '{Name}'", item.Name);
                }
            }

            return (succeeded, failed);
        }

        /// <summary>
        /// Downloads the elevation data and map tiles around every POI.
        /// </summary>
        private static async Task<(int Succeeded, int Failed)> DownloadPoisAsync()
        {
            int succeeded = 0;
            int failed = 0;

            List<GPXDataPOI> pois = await POIDatabase.GetAllPOIsAsync();

            foreach (GPXDataPOI poi in pois)
            {
                Log.Debug("BulkDownload - Processing POI '{Name}'", poi.Name);

                GpxClass gpx = new()
                {
                    Waypoints = [new()
                    {
                        lat = poi.Lat,
                        lon = poi.Lon,
                    }]
                };

                //Download elevation data
                await Elevation.DownloadElevationData(gpx);

                var bounds = gpx.Waypoints.GetBounds();

                //Get all missing tiles
                if (await DownloadRasterImageMap.DownloadMapAsync(bounds, DownloadRasterImageMap.PoiReferenceId))
                {
                    succeeded++;
                }
                else
                {
                    failed++;
                }
            }

            return (succeeded, failed);
        }
    }
}
