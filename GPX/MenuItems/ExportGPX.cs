using Android.Views;
using hajk.Data;
using hajk.Models;
using Serilog;
using SharpGPX;
using SharpGPX.GPX1_1;

namespace hajk.GPX
{
    internal static partial class Menus
    {
        private const string GpxExtension = ".gpx";
        private const string GpxMimeType = "application/gpx+xml";

        /// <summary>
        /// Asks for a file name, then shares the route or track as a GPX file.
        /// </summary>
        public static void ExportGPX(GPXViewHolder vh, ViewGroup parent)
        {
            int id = vh.Id;
            string routeName = vh.Name?.Text ?? string.Empty;
            Log.Information("Menus - Export route or track '{Name}'", routeName);

            ShowFileNameDialog(parent, CreateSuggestedFileName(routeName), requestedName => ExportGpxFileAsync(id, routeName, requestedName));
        }

        private static async Task ExportGpxFileAsync(int id, string routeName, string requestedName)
        {
            GPXDataRouteTrack? record = await RouteDatabase.GetRouteTrackAsync(id);
            if (record?.GPX == null)
            {
                Log.Error("Menus - Route or track {Id} does not exist, or has no GPX data", id);
                ShowToast(Platform.AppContext.GetString(Resource.String.failed_to_export_route_track_not_found));
                return;
            }

            if (record.GPXType != GPXType.Route && record.GPXType != GPXType.Track)
            {
                Log.Error("Menus - GPXType not supported: {GpxType}", record.GPXType);
                ShowToast(Platform.AppContext.GetString(Resource.String.failed_to_export_unknown_type));
                return;
            }

            string fileName = CreateExportFileName(requestedName, routeName, GpxExtension);
            string gpxXml = record.GPX;
            GPXType gpxType = record.GPXType;

            string fileToShare = await Task.Run(() =>
            {
                GpxClass gpx = GpxClass.FromXml(gpxXml);

                //Clear some fields as they are internal use only
                IEnumerable<wptType> points = gpxType == GPXType.Track
                    ? gpx.Tracks.SelectMany(track => track.trkseg).SelectMany(segment => segment.trkpt)
                    : gpx.Routes.SelectMany(route => route.rtept);

                foreach (wptType point in points)
                {
                    point.src = string.Empty;
                    point.cmt = string.Empty;
                }

                Directory.CreateDirectory(Fragment_Preferences.ShareFolder);
                string path = Path.Combine(Fragment_Preferences.ShareFolder, fileName);
                gpx.ToFile(path);

                return path;
            });

            if (!Share.ShareFile(Android.App.Application.Context, fileToShare, GpxMimeType))
            {
                ShowToast(Platform.AppContext.GetString(Resource.String.failed_to_share_file));
            }
        }
    }
}
