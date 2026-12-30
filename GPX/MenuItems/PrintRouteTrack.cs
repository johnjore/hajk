using Android.Views;
using hajk.Models;
using Serilog;
using SharpGPX;

namespace hajk.GPX
{
    internal static partial class Menus
    {
        /// <summary>Creates a two-page route sheet and opens Android's print preview.</summary>
        public static async Task PrintRouteTrack(GPXViewHolder vh, ViewGroup parent)
        {
            int id = vh.Id;
            string routeName = vh.Name?.Text ?? string.Empty;
            Log.Information("Menus - Print route or track '{Name}'", routeName);

            try
            {
                if (await GetRouteTrackWithGpxAsync(id, Resource.String.failed_to_export_route_track_not_found)
                    is not (GPXDataRouteTrack record, string gpxXml))
                {
                    return;
                }

                GpxClass gpx = await Task.Run(() => GpxClass.FromXml(gpxXml));
                bool started = await TripPrintService.PrintAsync(record, gpx);
                if (!started)
                {
                    ShowToast(Platform.AppContext.GetString(Resource.String.failed_to_print_route_track));
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Menus - Failed to print '{Name}'", routeName);
                ShowToast(Platform.AppContext.GetString(Resource.String.failed_to_print_route_track));
            }
        }
    }
}
