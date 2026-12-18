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
            bool satelliteOnly = SatelliteTileCache.IsSatelliteOnlyOfflineSource;
            bool openStreetMapSelected = tileBrowseSource.Equals(TileCache.OpenStreetMapSourceName, StringComparison.OrdinalIgnoreCase);
            if (openStreetMapSelected && !satelliteOnly)
            {
                Log.Warning("Menus - Can't use OSM as a bulkdownload server");
                ShowToast(Platform.AppContext.GetString(Resource.String.cannot_download_openstreetmap));
                return;
            }

            if (satelliteOnly && !SatelliteTileCache.HasSelectedProviderConfiguration)
            {
                ShowToast(Platform.AppContext.GetString(Resource.String.satellite_provider_configuration_missing));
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
