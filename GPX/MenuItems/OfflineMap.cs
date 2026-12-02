using Android.Views;
using Android.Widget;
using hajk.Fragments;
using Serilog;

namespace hajk.GPX
{
    partial class Menus
    {
        /// <summary>
        /// Downloads the map tiles and elevation data of a route or track, and updates its ascent, descent, travel time, difficulty and thumbnail.
        /// </summary>
        public static async Task Download_And_Save_Offline_Map(GPXViewHolder vh, ViewGroup parent)
        {
            if (vh == null)
            {
                Log.Error("Menus - vh can't be null here");
                return;
            }

            Log.Information("{Action} '{Name}' / '{Id}'", parent.Context?.GetString(Resource.String.download_and_save_offline_map), vh.Name?.Text, vh.Id);

            //If using OSM, cancel out here
            string tileBrowseSource = Preferences.Get(Platform.AppContext.GetString(Resource.String.OSM_Browse_Source), Fragment_Preferences.TileBrowseSource);
            if (tileBrowseSource.Equals("OpenStreetMap", StringComparison.OrdinalIgnoreCase))
            {
                Log.Warning("Menus - Can't use OSM as a bulkdownload server");
                Toast.MakeText(parent.Context, "Can't use OpenStreetMap Server for bulk downloading.", ToastLength.Long)?.Show();

                return;
            }

            //It tells the user what went wrong, if anything did
            if (await GpxImporter.UpdateRouteTrackAsync(vh.Id))
            {
                Fragment_gpx.mAdapter?.UpdateItems(Fragment_gpx.GPXDisplay);
            }
        }
    }
}
