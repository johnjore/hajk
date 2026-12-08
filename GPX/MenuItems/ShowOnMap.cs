//AI-OVERHAULED (Claude, 2026-12-07): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using Android.Views;
using AndroidX.Fragment.App;
using hajk.Data;
using hajk.Models;
using Serilog;

namespace hajk.GPX
{
    internal static partial class Menus
    {
        /// <summary>
        /// Shows the route or track on the map and switches to the map.
        /// </summary>
        public static async Task ShowOnMap(GPXViewHolder vh, ViewGroup parent)
        {
            int id = vh.Id;
            string layerName = vh.Name?.Text + "|" + id;
            Log.Information("Menus - Show route or track on map '{LayerName}'", layerName);

            GPXDataRouteTrack? routeTrack = await RouteDatabase.GetRouteTrackAsync(id);
            if (routeTrack?.GPX == null)
            {
                Log.Error("Menus - Route or track {Id} does not exist, or has no GPX data", id);
                ShowToast("The route or track was not found");
                return;
            }

            DisplayMapItems.AddRouteTrackToMap(routeTrack, true, layerName, true);
            SwitchToMap(parent);
        }

        /// <summary>
        /// Switches from the list to the map.
        /// </summary>
        private static void SwitchToMap(ViewGroup parent)
        {
            if (parent.Context is FragmentActivity activity)
            {
                ProcessFragmentChanges.ShowMap(activity);
            }
            else
            {
                Log.Error("Menus - The list is not in a FragmentActivity ({ContextType}), the map can't be shown", parent.Context?.GetType());
            }
        }
    }
}
