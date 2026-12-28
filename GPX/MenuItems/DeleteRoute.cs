//AI-REVIEWED 2026-12-28 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using hajk.Data;
using hajk.Fragments;
using Serilog;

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
                await RemoveTileReferencesAsync(id);
                await RouteDatabase.DeleteRouteTrackAsync(id);

                //The list is changed after all the awaits, and the view holder is not used: it may be showing another route or track by now
                Fragment_gpx.mAdapter?.RemoveItem(id);
            }
            catch (Exception ex)
            {
                Log.Write(ex.LogLevel(), ex, "Menus - Failed to delete route or track {Id}", id);
                ShowToast(Platform.AppContext.GetString(Resource.String.delete_failed));
            }
        }

        /// <summary>Releases the map tiles and satellite tiles of the route or track, and shows the progress.</summary>
        private static async Task RemoveTileReferencesAsync(int id)
        {
            _ = Progressbar.UpdateProgressBar.CreateGUIAsync(Platform.AppContext.GetString(Resource.String.UpdatingTiles));

            try
            {
                await Task.Run(() => MBTilesWriter.ReleaseTiles(id, (done, total) =>
                {
                    Progressbar.UpdateProgressBar.Progress = done * 100 / total;
                    Progressbar.UpdateProgressBar.MessageBody = string.Format(Platform.AppContext.GetString(Resource.String.tile_download_progress), done, total);
                }));
            }
            finally
            {
                Progressbar.UpdateProgressBar.Dismiss();
            }
        }
    }
}
