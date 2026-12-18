using hajk.Data;
using hajk.Fragments;
using hajk.Models;
using Serilog;
using SharpGPX;
using SharpGPX.GPX1_1;

namespace hajk.GPX
{
    internal static partial class Menus
    {
        /// <summary>
        /// After the user confirms, releases the map tiles of the route or track, and deletes it.
        /// A tile that no other route, track or POI uses is deleted. Other tiles only lose their reference to this route or track.
        /// </summary>
        public static async Task DeleteRoute(GPXViewHolder vh)
        {
            int id = vh.Id;
            string name = vh.Name?.Text ?? string.Empty;
            Log.Information("Menus - Delete route or track '{Name}' ({Id})", name, id);

            MessageDialog.MessageResult answer = await new MessageDialog(Platform.CurrentActivity).ShowAsync(
                Platform.AppContext.GetString(Resource.String.Delete),
                string.Format(Platform.AppContext.GetString(Resource.String.delete_route_confirmation), name),
                Android.Resource.Attribute.DialogIcon,
                false,
                MessageDialog.MessageResult.Yes,
                MessageDialog.MessageResult.No);

            if (answer != MessageDialog.MessageResult.Yes)
            {
                return;
            }

            try
            {
                GPXDataRouteTrack? record = await RouteDatabase.GetRouteTrackAsync(id);
                string? gpxXml = record?.GPX;
                if (string.IsNullOrEmpty(gpxXml))
                {
                    //It can still be deleted, there are just no tiles to release
                    Log.Warning("Menus - Route or track {Id} does not exist, or has no GPX data", id);
                }
                else
                {
                    await RemoveTileReferencesAsync(id, gpxXml);
                }

                await RouteDatabase.DeleteRouteTrackAsync(id);

                //The list is changed after all the awaits, and the view holder is not used: it may be showing another route or track by now
                Fragment_gpx.mAdapter?.RemoveItem(id);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Menus - Failed to delete route or track {Id}", id);
                ShowToast(Platform.AppContext.GetString(Resource.String.delete_failed));
            }
        }

        /// <summary>
        /// Releases the route from every rendered-map and satellite MBTiles database. Satellite providers
        /// use their own single zoom level and the same expanded route bounds used when downloading.
        /// </summary>
        private static async Task RemoveTileReferencesAsync(int id, string gpxXml)
        {
            _ = Progressbar.UpdateProgressBar.CreateGUIAsync(Platform.AppContext.GetString(Resource.String.UpdatingTiles));

            try
            {
                await Task.Run(() =>
                {
                    GpxClass gpx = GpxClass.FromXml(gpxXml);
                    boundsType? routeBounds = gpx.GetBounds();
                    if (routeBounds == null)
                    {
                        Log.Warning("Menus - Unable to get the bounds of route or track {Id}; tile references were not released", id);
                        return;
                    }

                    TileDownloadServices.ReleaseRouteReferences(id, routeBounds, SatelliteTileCache.SatelliteDatabaseZooms);
                    Log.Debug("Menus - Released tile references for route or track {Id} from rendered and satellite databases", id);
                });
            }
            finally
            {
                Progressbar.UpdateProgressBar.Dismiss();
            }
        }
    }
}
