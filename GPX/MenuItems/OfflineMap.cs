//AI-OVERHAULED (Claude, 2026-12-07): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using hajk.Fragments;
using Serilog;

namespace hajk.GPX
{
    internal static partial class Menus
    {
        /// <summary>
        /// Downloads the map tiles and elevation data of a route or track, and updates its ascent, descent, travel time, difficulty and thumbnail.
        /// </summary>
        public static async Task DownloadAndSaveOfflineMap(GPXViewHolder vh)
        {
            int id = vh.Id;
            Log.Information("Menus - Download and save the offline map of '{Name}' / '{Id}'", vh.Name?.Text, id);

            //OpenStreetMap does not allow bulk downloads
            string tileBrowseSource = Preferences.Get(Platform.AppContext.GetString(Resource.String.OSM_Browse_Source), Fragment_Preferences.TileBrowseSource);
            if (tileBrowseSource.Equals("OpenStreetMap", StringComparison.OrdinalIgnoreCase))
            {
                Log.Warning("Menus - Can't use OSM as a bulkdownload server");
                ShowToast("Can't use OpenStreetMap Server for bulk downloading.");
                return;
            }

            //It tells the user what went wrong, if anything did
            if (await GpxImporter.UpdateRouteTrackAsync(id))
            {
                Fragment_gpx.mAdapter?.UpdateItems(Fragment_gpx.GPXDisplay);
            }
        }
    }
}
