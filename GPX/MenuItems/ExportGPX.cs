using Android.Views;
using Android.Widget;
using hajk.Data;
using hajk.Models;
using Serilog;
using SharpGPX;
using SharpGPX.GPX1_1;
using System.Globalization;

namespace hajk.GPX
{
    partial class Menus
    {
        private const string GpxExtension = ".gpx";
        private const string GpxMimeType = "application/gpx+xml";
        private const string FallbackExportFileName = "export";

        /// <summary>
        /// Asks for a file name, then shares the route or track as a GPX file.
        /// </summary>
        public static void ExportGPX(GPXViewHolder? vh, ViewGroup parent)
        {
            if (vh == null || parent?.Context == null)
            {
                return;
            }

            Log.Information("Menus - Export route or track '{Name}'", vh.Name?.Text);

            Android.Views.View? view = LayoutInflater.From(parent.Context)?.Inflate(Resource.Layout.get_userinput, parent, false);
            EditText? userData = view?.FindViewById<EditText>(Resource.Id.editText);
            if (view == null || userData == null)
            {
                Log.Error("Menus - The dialog to enter the file name could not be created");
                return;
            }

            //Suggested sanitized filename
            userData.Text = FileNameSanitizer.Sanitize(DateTime.Now.ToString("yyMMdd", CultureInfo.InvariantCulture) + "-" + vh.Name?.Text);

            var builder = new AndroidX.AppCompat.App.AlertDialog.Builder(parent.Context);
            builder.SetView(view);
            builder.SetCancelable(false)
                .SetPositiveButton(Resource.String.Submit, async (_, _) => await ExportGpxFileAsync(vh, userData.Text))
                .SetNegativeButton(Resource.String.Cancel, (_, _) => { });

            builder.Create()?.Show();
        }

        private static async Task ExportGpxFileAsync(GPXViewHolder vh, string? requestedName)
        {
            try
            {
                GPXDataRouteTrack? record = await RouteDatabase.GetRouteTrackAsync(vh.Id);
                if (record?.GPX == null)
                {
                    Log.Error("Menus - Route or track {Id} does not exist, or has no GPX data", vh.Id);
                    ShowExportToast("Unable to export, the route or track was not found");
                    return;
                }

                if (record.GPXType != GPXType.Route && record.GPXType != GPXType.Track)
                {
                    Log.Error("Menus - GPXType not supported: {GpxType}", record.GPXType);
                    ShowExportToast("Unable to export, unknown type");
                    return;
                }

                string fileName = CreateExportFileName(requestedName, vh.Name?.Text);

                string fileToShare = await Task.Run(() =>
                {
                    GpxClass gpx = GpxClass.FromXml(record.GPX);

                    //Clear some fields as they are internal use only
                    IEnumerable<wptType> points = record.GPXType == GPXType.Track
                        ? gpx.Tracks.SelectMany(track => track.trkseg).SelectMany(segment => segment.trkpt)
                        : gpx.Routes.SelectMany(route => route.rtept);

                    foreach (wptType point in points)
                    {
                        point.src = "";
                        point.cmt = "";
                    }

                    Directory.CreateDirectory(Fragment_Preferences.ShareFolder);
                    string path = Path.Combine(Fragment_Preferences.ShareFolder, fileName);
                    gpx.ToFile(path);

                    return path;
                });

                if (!Share.ShareFile(Android.App.Application.Context, fileToShare, GpxMimeType))
                {
                    ShowExportToast("Failed to share the file");
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Menus - Failed to export route or track {Id}", vh.Id);
                ShowExportToast("Failed to export");
            }
        }

        /// <summary>
        /// Sanitizes the name the user entered. Only a trailing ".gpx" is removed, as a name such as "Mt. Buller" contains a dot.
        /// </summary>
        private static string CreateExportFileName(string? requestedName, string? routeName)
        {
            string name = FileNameSanitizer.RemoveExtension(requestedName?.Trim(), GpxExtension);
            string fallback = FileNameSanitizer.Sanitize(routeName, FallbackExportFileName);

            return FileNameSanitizer.Sanitize(name, fallback) + GpxExtension;
        }

        //Only called from the UI thread
        private static void ShowExportToast(string message)
        {
            Toast.MakeText(Platform.AppContext, message, ToastLength.Long)?.Show();
        }
    }
}
