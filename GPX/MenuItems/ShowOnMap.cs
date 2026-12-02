using Android.Views;
using AndroidX.Fragment.App;
using hajk.Data;
using hajk.Models;
using Serilog;

namespace hajk.GPX
{
    partial class Menus
    {
        /// <summary>
        /// Shows the route or track on the map and switches to the map.
        /// Await it, never block on it: the UI thread must stay free for the database call to complete.
        /// </summary>
        public static async Task ShowOnMap(GPXViewHolder vh, ViewGroup parent)
        {
            //Read before the first await, as the view holder is reused while the list scrolls
            int id = vh.Id;
            string layerName = vh.Name?.Text + "|" + id;
            Log.Information("Menus - Show route or track on map '{LayerName}'", layerName);

            //Get the route
            GPXDataRouteTrack? routetrack = await RouteDatabase.GetRouteTrackAsync(id);
            if (routetrack == null)
            {
                Log.Error("Menus - Route or track {Id} does not exist", id);
                return;
            }

            //Add GPX to Map
            DisplayMapItems.AddRouteTrackToMap(routetrack, true, layerName, true);

            //Switch to map
            if (parent.Context != null)
            {
                ProcessFragmentChanges.SwitchFragment(Fragment_Preferences.Fragment_Map, (FragmentActivity)parent.Context);
            }
        }
    }
}
