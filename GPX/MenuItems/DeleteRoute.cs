using hajk.Data;
using hajk.Fragments;
using hajk.Models;
using Serilog;
using SharpGPX;
using SQLite;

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
        /// Removes the id from the references of the map tiles and satellite tiles that cover the route or track, at every zoom level that is
        /// downloaded. The tiles are in the active map database and in the database of the selected satellite imagery provider.
        /// </summary>
        private static async Task RemoveTileReferencesAsync(int id, string gpxXml)
        {
            _ = Progressbar.UpdateProgressBar.CreateGUIAsync(Platform.AppContext.GetString(Resource.String.UpdatingTiles));

            try
            {
                await Task.Run(async () =>
                {
                    GpxClass gpx = GpxClass.FromXml(gpxXml);

                    var ranges = new List<AwesomeTiles.TileRange>();
                    for (int zoom = Fragment_Preferences.MinZoom; zoom <= Fragment_Preferences.MaxZoom; zoom++)
                    {
                        AwesomeTiles.TileRange? range = GPXUtils.GPXUtils.GetTileRange(zoom, gpx);
                        if (range == null)
                        {
                            Log.Warning("Menus - No tile range for zoom level {Zoom} of route or track {Id}", zoom, id);
                            continue;
                        }

                        ranges.Add(range);
                    }

                    SQLiteConnection? mapDatabase = TileCache.MbTileCache.SqlConn;
                    if (mapDatabase == null)
                    {
                        Log.Warning("Menus - The tile cache database is not open, the references to the map tiles of route or track {Id} are not removed", id);
                    }

                    //A provider without a database has nothing to release
                    using SQLiteConnection? satelliteDatabase = TileCache.OpenExistingSatelliteDatabase(TileCache.GetSatelliteSourceName());

                    int totalTiles = ranges.Sum(range => range.Count);
                    int doneTiles = 0;
                    int lastPercent = -1;

                    foreach (AwesomeTiles.TileRange range in ranges)
                    {
                        foreach (AwesomeTiles.Tile tile in range)
                        {
                            if (mapDatabase != null)
                            {
                                await MBTilesWriter.PurgeMapTile(mapDatabase, id, tile);
                            }

                            if (satelliteDatabase != null)
                            {
                                await MBTilesWriter.PurgeMapTile(satelliteDatabase, id, tile);
                            }

                            doneTiles++;

                            //Only update the progress bar when the percentage changes
                            int percent = doneTiles * 100 / totalTiles;
                            if (percent != lastPercent)
                            {
                                lastPercent = percent;
                                Progressbar.UpdateProgressBar.Progress = percent;
                                Progressbar.UpdateProgressBar.MessageBody = string.Format(Platform.AppContext.GetString(Resource.String.tile_download_progress), doneTiles, totalTiles);
                            }
                        }
                    }

                    //The satellite tiles follow the route or track, and can be outside its bounds
                    if (satelliteDatabase != null)
                    {
                        var segments = TileCorridor.GetSegments(gpx);
                        for (int zoom = Fragment_Preferences.MinZoom; zoom <= Fragment_Preferences.MaxZoom; zoom++)
                        {
                            foreach (AwesomeTiles.Tile tile in TileCorridor.GetTiles(segments, zoom))
                            {
                                await MBTilesWriter.PurgeMapTile(satelliteDatabase, id, tile);
                            }
                        }
                    }

                    Log.Debug("Menus - Released {Count} tiles of route or track {Id}", doneTiles, id);
                });
            }
            finally
            {
                Progressbar.UpdateProgressBar.Dismiss();
            }
        }
    }
}
