//AI-OVERHAULED (Claude, 2026-12-07): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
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
        /// <summary>
        /// Shows the route or track on the map, switches to the map, zooms in on the start of it and starts recording.
        /// </summary>
        public static async Task FollowRoute(GPXViewHolder vh, ViewGroup parent)
        {
            int id = vh.Id;
            string layerName = vh.Name?.Text + "|" + id;
            Log.Information("Menus - Follow route or track on map '{LayerName}'", layerName);

            GPXDataRouteTrack? routeTrack = await RouteDatabase.GetRouteTrackAsync(id);
            if (routeTrack?.GPX == null)
            {
                Log.Error("Menus - Route or track {Id} does not exist, or has no GPX data", id);
                ShowToast("The route or track was not found");
                return;
            }

            //Not zoomed to the whole route: the map shows the start of it
            DisplayMapItems.AddRouteTrackToMap(routeTrack, true, layerName, false);
            SwitchToMap(parent);

            //The route for the off-route detection. It is not the optimized one, so it has all waypoints. Its keywords hold the id of the route or track
            GpxClass activeRoute = GpxClass.FromXml(routeTrack.GPX);
            activeRoute.Metadata ??= new metadataType();
            activeRoute.Metadata.keywords = id.ToString();
            MainActivity.ActiveRoute = activeRoute;

            if (GetStartPoint(activeRoute) is { } start)
            {
                DisplayMapItems.ZoomToMaximum((double)start.lat, (double)start.lon);
            }

            RecordTrack.StartRecording();
        }
    }
}
