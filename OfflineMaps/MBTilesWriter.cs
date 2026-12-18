using hajk.Models;
using Serilog;
using SQLite;
using static hajk.TileCache;

namespace hajk
{
    /// <summary>
    /// UI-facing compatibility facade. Provider-independent import, reference, maintenance and refresh
    /// operations are implemented by TileDownloadServices.
    /// </summary>
    public static class MBTilesWriter
    {
        /// <summary>Releases a route/track reference from the active rendered-map database.</summary>
        public static Task PurgeMapTile(int id, AwesomeTiles.Tile tile)
        {
            try
            {
                TileDownloadServices.PersistentTileCache.RemoveReference(
                    tile.Zoom, tile.X, OsmToTms(tile.Zoom, tile.Y), id);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "MBTilesWriter - PurgeMapTile() {Id} {Zoom}/{X}/{Y}",
                    id, tile.Zoom, tile.Y);
            }

            return Task.CompletedTask;
        }

        internal static int WriteTile(SQLiteConnection connection, MapTile tile) =>
            TileDownloadServices.WriteTile(connection, tile);

        /// <summary>Prompts the user to select an MBTiles file and merges it into the selected rendered map cache.</summary>
        public static void ImportMapTiles()
        {
            _ = ImportMapTilesAsync();
        }

        public static async Task ImportMapTilesAsync()
        {
            try
            {
                var options = new PickOptions
                {
                    PickerTitle = Platform.AppContext.GetString(Resource.String.select_map_file)
                };

                FileResult? sourceFile = await MainThread.InvokeOnMainThreadAsync(() => FilePicker.PickAsync(options));
                if (sourceFile == null)
                    return;

                SQLiteConnection target = TileDownloadServices.PersistentTileCache.SqlConn
                    ?? throw new InvalidOperationException("The selected map tile database is not open");
                int imported = await Task.Run(() => TileDownloadServices.ImportTilesFrom(sourceFile.FullPath, target));
                Log.Information("Imported {Count} map tiles from '{File}'", imported, sourceFile.FullPath);

                if (imported == 0)
                {
                    Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.no_new_map_tiles));
                    return;
                }

                await MainThread.InvokeOnMainThreadAsync(async () =>
                {
                    var dialog = new MessageDialog(Platform.CurrentActivity);
                    await dialog.ShowAsync(GetString(Resource.String.Done),
                        GetString(Resource.String.MapTilesImported), Android.Resource.Attribute.DialogIcon,
                        false, MessageDialog.MessageResult.Ok);
                });
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to import map file");
                Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.failed_import_map_file));
            }
        }

        /// <summary>Deletes stale, unreferenced tiles from the selected rendered-map database.</summary>
        public static int PurgeOldTiles()
        {
            SQLiteConnection? connection = TileDownloadServices.PersistentTileCache.SqlConn;
            if (connection == null)
                return 0;

            try
            {
                int deleted = TileDownloadServices.PurgeOldTiles(
                    connection, TimeSpan.FromDays(Fragment_Preferences.OfflineMaxAge));
                Log.Debug("Purged {Count} stale map tiles", deleted);
                return deleted;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "MBTilesWriter - PurgeOldTiles()");
                return 0;
            }
        }

        /// <summary>Refreshes stale tiles from the currently selected rendered-map provider.</summary>
        public static async Task<int> RefreshOldTilesAsync()
        {
            string? urlTemplate = await GetBulkDownloadUrlTemplateAsync();
            if (urlTemplate == null)
                return 0;

            SQLiteConnection? connection = TileDownloadServices.PersistentTileCache.SqlConn;
            if (connection == null)
            {
                Log.Error("MBTilesWriter - RefreshOldTilesAsync() - the tile cache database is not open");
                return 0;
            }

            int refreshed = await TileDownloadServices.RefreshTilesAsync(
                connection.DatabasePath,
                TimeSpan.FromDays(Fragment_Preferences.OfflineMaxAge),
                TileImageFormat.Any,
                (zoom, x, y, _) => Task.FromResult(new HttpRequestMessage(
                    HttpMethod.Get, TileDownloadServices.BuildTileUrl(urlTemplate, zoom, x, y))));
            Log.Information("Refreshed {Count} stale rendered-map tiles", refreshed);
            return refreshed;
        }
    }
}