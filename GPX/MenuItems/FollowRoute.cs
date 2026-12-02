using Android.Views;
using AndroidX.Fragment.App;
using hajk.Data;
using Serilog;
using SharpGPX;

namespace hajk.GPX
{
    partial class Menus
    {
        public static void FollowRoute(GPXViewHolder vh, ViewGroup parent)
        {
            var layerName = vh?.Name?.Text + "|" + vh?.Id;
            Log.Information($"Follow route or track on map '{layerName}'");

            //Get the route
            var routetrack = RouteDatabase.GetRouteTrackAsync(vh.Id).Result;

            //Add GPX to Map
            DisplayMapItems.AddRouteTrackToMap(routetrack, true, layerName, true);

            //Switch to map
            if (parent.Context != null)
            {
                ProcessFragmentChanges.SwitchFragment(Fragment_Preferences.Fragment_Map, (FragmentActivity)parent.Context);
            }

            //Save Route for off-route detection - Non-optimized version, so it has all waypoints
            MainActivity.ActiveRoute = GpxClass.FromXml(routetrack.GPX);
            MainActivity.ActiveRoute.Metadata.keywords = vh.Id.ToString();

            //Start recording
            RecordTrack.StartTrackTimer();
        }
    }
}
