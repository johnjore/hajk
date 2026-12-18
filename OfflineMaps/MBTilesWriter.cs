using hajk.Models;
using Serilog;
using SQLite;
using static hajk.OSMTileCache;

//This is a partial rewrite of https://github.com/bertt/MBTiles

namespace hajk
{
    /// <summary>
    /// UI-facing MBTiles maintenance entry points. Shared database operations live in TileDownloadServices;
    /// this class retains only the OSM cache integration and file-picker workflow.
    /// </summary>
    public static class MBTilesWriter
    {
        /// <summary>
        /// Removes the id from the references of the tile. The tile is deleted when nothing else references it.
        /// A tile that was never downloaded is not an error.
        /// </summary>
        public static Task PurgeMapTile(int id, AwesomeTiles.Tile tile)
        {
            try
            {
                TileDownloadServices.MbTileCache.RemoveReference(tile.Zoom, tile.X, TileDownloadServices.ToTmsRow(tile.Zoom, tile.Y), id);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "MBTilesWriter - PurgeMapTile() {Id} {Zoom}/{X}/{Y}", id, tile.Zoom, tile.X, tile.Y);
            }

            return Task.CompletedTask;
        }

        /// <summary>Inserts the tile (id 0) or updates it. Returns the number of rows written.</summary>
        public static int WriteTile(SQLiteConnection connection, MapTile mbtile)
        {
            try
            {
                return TileDownloadServices.WriteTile(connection, mbtile);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "MBTilesWriter - WriteTile()");
                return 0;
            }
        }

        /// <summary>Lets the user pick an MBTiles file and merges its tiles into the tile cache. Does not wait for the import.</summary>
        public static void ImportMapTiles()
        {
            _ = ImportMapTilesAsync();
        }

        public static async Task ImportMapTilesAsync()
        {
            try
            {
                //No file type filter: the MIME type for .mbtiles is unknown
                var options = new PickOptions { PickerTitle = Platform.AppContext.GetString(Resource.String.select_map_file) };

                FileResult? sourceFile = await MainThread.InvokeOnMainThreadAsync(() => FilePicker.PickAsync(options));
                if (sourceFile == null)
                {
                    return;
                }

                string sourcePath = sourceFile.FullPath;
                int imported = await Task.Run(() => ImportTilesFrom(sourcePath));
                Log.Information("Imported {Count} map tiles from '{File}'", imported, sourcePath);

                if (imported == 0)
                {
                    Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.no_new_map_tiles));
                    return;
                }

                await MainThread.InvokeOnMainThreadAsync(async () =>
                {
                    var dialog = new MessageDialog(Platform.CurrentActivity);
                    await dialog.ShowAsync(GetString(Resource.String.Done), GetString(Resource.String.MapTilesImported), Android.Resource.Attribute.DialogIcon, false, MessageDialog.MessageResult.Ok);
                });
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to import map file");
                Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.failed_import_map_file));
            }
        }

        /// <returns>The number of tiles that were added or replaced.</returns>
        private static int ImportTilesFrom(string sourcePath)
        {
            SQLiteConnection target = TileDownloadServices.MbTileCache.SqlConn
                ?? throw new InvalidOperationException("The tile cache database is not open");

            return TileDownloadServices.ImportTiles(target, sourcePath);
        }

        /// <summary>
        /// Deletes stale tiles that are not referenced by any GPX or POI.
        /// Referenced tiles are never purged, as they are needed for offline routing.
        /// </summary>
        /// <returns>The number of deleted tiles.</returns>
        public static int PurgeOldTiles()
        {
            SQLiteConnection? connection = TileDownloadServices.MbTileCache.SqlConn;
            if (connection == null)
            {
                return 0;
            }

            try
            {
                int deleted = TileDownloadServices.PurgeStaleUnreferencedTiles(
                    connection, TileDownloadServices.GetFreshnessCutoffUtc(Fragment_Preferences.OfflineMaxAge));
                Log.Debug("Purged {Count} stale tiles", deleted);
                return deleted;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "MBTilesWriter - PurgeOldTiles()");
                return 0;
            }
        }

        /// <summary>Downloads a fresh copy of every stale tile in the active OSM cache.</summary>
        /// <returns>The number of tiles that were refreshed.</returns>
        public static async Task<int> RefreshOldTilesAsync()
        {
            string? urlTemplate = await GetBulkDownloadUrlTemplateAsync();
            if (urlTemplate == null)
            {
                return 0;
            }

            //The database that is active now is the one that gets refreshed, even if the tile source is changed meanwhile
            SQLiteConnection? connection = TileDownloadServices.MbTileCache.SqlConn;
            if (connection == null)
            {
                Log.Error("MBTilesWriter - RefreshOldTilesAsync() - the tile cache database is not open");
                return 0;
            }

            int refreshed = 0;
            try
            {
                refreshed = await TileDownloadServices.RefreshStaleTilesAsync(
                    connection,
                    TileDownloadServices.GetFreshnessCutoffUtc(Fragment_Preferences.OfflineMaxAge),
                    (zoom, x, y) => DownloadRasterImageMap.DownloadImageAsync(
                        TileDownloadServices.BuildTileUrl(urlTemplate, zoom, x, y)));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "MBTilesWriter - RefreshOldTilesAsync()");
            }

            Log.Information("Refreshed {Count} stale tiles", refreshed);
            return refreshed;
        }
    }
}
