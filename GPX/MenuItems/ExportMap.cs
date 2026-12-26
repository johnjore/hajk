using Android.Views;
using hajk.Data;
using hajk.Models;
using hajk.Progressbar;
using Serilog;
using SharpGPX;

namespace hajk.GPX
{
    internal static partial class Menus
    {
        private const string MapExtension = ".mbtiles";
        private const string MapMimeType = "application/octet-stream";

        /// <summary>
        /// Asks for a file name, then downloads the missing map tiles of the route or track, and shares them as an MBTiles file.
        /// </summary>
        public static void ExportMap(GPXViewHolder vh, ViewGroup parent)
        {
            int id = vh.Id;
            string routeName = vh.Name?.Text ?? string.Empty;
            Log.Information("Menus - Export the map of route or track '{Name}'", routeName);

            ShowFileNameDialog(parent, CreateSuggestedFileName(routeName), requestedName => ExportMapFileAsync(id, routeName, requestedName));
        }

        private static async Task ExportMapFileAsync(int id, string routeName, string requestedName)
        {
            GPXDataRouteTrack? record = await RouteDatabase.GetRouteTrackAsync(id);
            if (record?.GPX == null)
            {
                Log.Error("Menus - Route or track {Id} does not exist, or has no GPX data", id);
                ShowToast(Platform.AppContext.GetString(Resource.String.failed_to_export_route_track_not_found));
                return;
            }

            string gpxXml = record.GPX;
            GpxClass gpx = await Task.Run(() => GpxClass.FromXml(gpxXml));

            Directory.CreateDirectory(Fragment_Preferences.ShareFolder);
            string fileToShare = Path.Combine(Fragment_Preferences.ShareFolder, CreateExportFileName(requestedName, routeName, MapExtension));

            //Tiles are added to an MBTiles file that exists, so a second export with the same name must start with an empty file
            if (System.IO.File.Exists(fileToShare))
            {
                System.IO.File.Delete(fileToShare);
            }

            //Make sure all tiles are in the tile cache, then copy them
            using (OfflineMapProgress progress = await OfflineMapProgress.ShowAsync(DownloadStep.Navigation))
            {
                await DownloadRasterImageMap.DownloadMapAsync(gpx.GetBounds(), gpx, id, progress);

                if (progress.IsCancelled)
                {
                    return;
                }
            }

            await DownloadRasterImageMap.ExportMapTilesAsync(gpx, fileToShare);

            if (!Share.ShareFile(Android.App.Application.Context, fileToShare, MapMimeType))
            {
                ShowToast(Platform.AppContext.GetString(Resource.String.failed_to_export_or_share_map));
            }
        }
    }
}
