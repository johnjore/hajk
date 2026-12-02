using Android.Views;
using AndroidX.Fragment.App;
using hajk.Data;
using hajk.Models;
using Serilog;
using SharpGPX;

namespace hajk.GPX
{
    partial class Menus
    {
        /// <summary>
        /// Shows the route or track on the map, switches to the map and starts recording.
        /// Await it, never block on it: the UI thread must stay free for the database call to complete.
        /// </summary>
        public static async Task FollowRoute(GPXViewHolder vh, ViewGroup parent)
        {
            //Read before the first await, as the view holder is reused while the list scrolls
            int id = vh.Id;
            string layerName = vh.Name?.Text + "|" + id;
            Log.Information("Menus - Follow route or track on map '{LayerName}'", layerName);

            //Get the route
            GPXDataRouteTrack? routetrack = await RouteDatabase.GetRouteTrackAsync(id);
            if (routetrack?.GPX == null)
            {
                Log.Error("Menus - Route or track {Id} does not exist, or has no GPX data", id);
                return;
            }

            //Add GPX to Map
            DisplayMapItems.AddRouteTrackToMap(routetrack, true, layerName, true);

            //Switch to map
            if (parent.Context != null)
            {
                ProcessFragmentChanges.SwitchFragment(Fragment_Preferences.Fragment_Map, (FragmentActivity)parent.Context);
            }

            //Save Route for off-route detection - Non-optimized version, so it has all waypoints
            MainActivity.ActiveRoute = GpxClass.FromXml(routetrack.GPX);
            MainActivity.ActiveRoute.Metadata.keywords = id.ToString();

            //Start recording
            RecordTrack.StartTrackTimer();
        }
    }
}
