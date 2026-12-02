using hajk.Models;
using Serilog;
using SQLite;
using static hajk.TileCache;

//This is a partial rewrite of https://github.com/bertt/MBTiles

namespace hajk
{
    public static class MBTilesWriter
    {
        private const int ImportBatchSize = 500;

        public static SQLiteConnection? CreateDatabaseConnection(string db)
        {
            if (!File.Exists(db))
            {
                //The database is created when the tile cache is initialized, so it should exist by now
                Log.Error("MBTilesWriter - CreateDatabaseConnection() - '{Database}' does not exist", db);
                return null;
            }

            try
            {
                return new SQLiteConnection(db, SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex, true);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "MBTilesWriter - CreateDatabaseConnection() - Open");
                return null;
            }
        }

        /// <summary>Inserts the tile (id 0) or updates it. Returns the number of rows written.</summary>
        public static int WriteTile(SQLiteConnection connection, MapTile mbtile)
        {
            if (mbtile.TileData == null)
            {
                return 0;
            }

            try
            {
                lock (connection)
                {
                    return mbtile.Id == 0 ? connection.Insert(mbtile) : connection.Update(mbtile);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "MBTilesWriter - WriteTile()");
                return 0;
            }
        }

        public static int WriteTile(MapTile mbtile)
        {
            SQLiteConnection? connection = MbTileCache.SqlConn;
            return connection == null ? 0 : WriteTile(connection, mbtile);
        }

        /// <summary>
        /// Removes the id from the tile's references. The tile is deleted when nothing else references it.
        /// </summary>
        public static Task PurgeMapTile(int id, AwesomeTiles.Tile tile)
        {
            try
            {
                Log.Debug("Remove tile, or reference to tile, from: {Id}, {Zoom}/{X}/{Y}", id, tile.Zoom, tile.X, tile.Y);

                SQLiteConnection? connection = MbTileCache.SqlConn;
                if (connection == null)
                {
                    Log.Error("PurgeMapTile() - the tile cache database is not open");
                    return Task.CompletedTask;
                }

                lock (connection)
                {
                    MapTile? maptile = MbTileCache.FindTile(tile.Zoom, tile.X, OsmToTms(tile.Zoom, tile.Y));
                    if (maptile == null)
                    {
                        Log.Error("PurgeMapTile() - tile {Zoom}/{X}/{Y} is not in the cache, so it can't be part of the tiles for GPX {Id}", tile.Zoom, tile.X, tile.Y, id);
                        return Task.CompletedTask;
                    }

                    List<int> references = TileReferences.Parse(maptile.Reference);
                    if (!references.Remove(id))
                    {
                        return Task.CompletedTask;
                    }

                    Log.Debug("Tile Id: {TileId}, Reference: {Reference}", maptile.Id, maptile.Reference);

                    if (references.Count == 0)
                    {
                        //Nothing else uses the tile
                        connection.Delete(maptile);
                    }
                    else
                    {
                        //Still used by other GPX files: only remove the reference
                        maptile.Reference = TileReferences.Serialize(references);
                        connection.Update(maptile);
                        Log.Debug("Tile Id: {TileId}, Reference: {Reference}", maptile.Id, maptile.Reference);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "PurgeMapTile()");
            }

            return Task.CompletedTask;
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
                var options = new PickOptions { PickerTitle = "Please select a map file" };

                FileResult? sourceFile = await MainThread.InvokeOnMainThreadAsync(() => FilePicker.PickAsync(options));
                if (sourceFile == null)
                {
                    return;
                }

                string sourcePath = sourceFile.FullPath;
                int imported = await Task.Run(() => ImportTilesFrom(sourcePath));
                Log.Information("Imported {Count} map tiles from '{File}'", imported, sourcePath);

                await MainThread.InvokeOnMainThreadAsync(async () =>
                {
                    MessageDialog msg = new MessageDialog(Platform.CurrentActivity);
                    await msg.ShowAsync(TileCache.GetString(Resource.String.Done), TileCache.GetString(Resource.String.MapTilesImported), Android.Resource.Attribute.DialogIcon, false, MessageDialog.MessageResult.None, MessageDialog.MessageResult.Ok);
                });
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to import map file");
            }
        }

        private static int ImportTilesFrom(string sourcePath)
        {
            SQLiteConnection? target = MbTileCache.SqlConn;
            if (target == null)
            {
                Log.Error("Can't import map tiles: the tile cache database is not open");
                return 0;
            }

            int imported = 0;
            var batch = new List<MapTile>(ImportBatchSize);

            using var source = new SQLiteConnection(sourcePath, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex, true);
            Log.Debug("Tiles to import: {Count}", source.Table<MapTile>().Count());

            foreach (MapTile newTile in source.Table<MapTile>())
            {
                batch.Add(newTile);
                if (batch.Count == ImportBatchSize)
                {
                    imported += ImportBatch(target, batch);
                    batch.Clear();
                }
            }

            imported += ImportBatch(target, batch);
            return imported;
        }

        /// <summary>Writes the tiles in a single transaction, and without blocking the tile cache for the whole import.</summary>
        private static int ImportBatch(SQLiteConnection target, List<MapTile> batch)
        {
            if (batch.Count == 0)
            {
                return 0;
            }

            int imported = 0;

            lock (target)
            {
                target.RunInTransaction(() =>
                {
                    foreach (MapTile newTile in batch)
                    {
                        try
                        {
                            //Do we already have the tile?
                            MapTile? oldTile = MbTileCache.FindTile(newTile.ZoomLevel, newTile.TileColumn, newTile.TileRow);
                            if (oldTile != null && oldTile.CreateDate >= newTile.CreateDate)
                            {
                                continue;
                            }

                            //Update existing tile (keep its references), or insert a new one
                            newTile.Id = oldTile?.Id ?? 0;
                            newTile.Reference = oldTile?.Reference ?? string.Empty;
                            newTile.CreateDate = DateTime.UtcNow;

                            if (WriteTile(target, newTile) > 0)
                            {
                                imported++;
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "Failed to import tile {Zoom}/{Column}/{Row}", newTile.ZoomLevel, newTile.TileColumn, newTile.TileRow);
                        }
                    }
                });
            }

            return imported;
        }

        /// <summary>
        /// Deletes the old tiles: stale (see <see cref="TileCache.IsStale"/>) and not referenced by any GPX or POI.
        /// Referenced tiles are never purged, as they are needed for offline routing.
        /// </summary>
        /// <returns>The number of deleted tiles</returns>
        public static int PurgeOldTiles()
        {
            SQLiteConnection? connection = MbTileCache.SqlConn;
            if (connection == null)
            {
                return 0;
            }

            DateTime cutoff = GetFreshnessCutoffUtc();
            int deleted = 0;

            try
            {
                lock (connection)
                {
                    //Collect the primary keys first: deleting while enumerating the query is not safe
                    var staleIds = new List<object>();
                    foreach (MapTile maptile in connection.Table<MapTile>().Where(x => x.CreateDate <= cutoff))
                    {
                        if (string.IsNullOrEmpty(maptile.Reference))
                        {
                            staleIds.Add(maptile.Id);
                        }
                    }

                    connection.RunInTransaction(() =>
                    {
                        foreach (object id in staleIds)
                        {
                            deleted += connection.Delete<MapTile>(id);
                        }
                    });
                }

                Log.Debug("Purged {Count} stale tiles", deleted);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "MBTilesWriter - PurgeOldTiles()");
            }

            return deleted;
        }

        /// <summary>Downloads a fresh copy of every stale tile in the tile cache.</summary>
        public static async Task RefreshOldTilesAsync()
        {
            string? urlTemplate = await GetBulkDownloadUrlTemplateAsync();
            SQLiteConnection? connection = MbTileCache.SqlConn;
            if (urlTemplate == null || connection == null)
            {
                return;
            }

            List<(int Zoom, int Column, int TmsRow)> staleTiles = GetStaleTileKeys(connection);
            Log.Debug("Query Count: {Count}", staleTiles.Count);

            foreach ((int zoom, int column, int tmsRow) in staleTiles)
            {
                //The database stores the TMS row, but tile servers expect the OSM (XYZ) row
                string url = BuildTileUrl(urlTemplate, zoom, column, OsmToTms(zoom, tmsRow));
                byte[]? data = await DownloadRasterImageMap.DownloadImageAsync(url);
                if (data == null)
                {
                    continue;
                }

                lock (connection)
                {
                    MapTile? maptile = MbTileCache.FindTile(zoom, column, tmsRow);
                    if (maptile == null)
                    {
                        continue;
                    }

                    maptile.TileData = data;
                    maptile.CreateDate = DateTime.UtcNow;
                    connection.Update(maptile);
                }
            }
        }

        /// <summary>Gets the keys of the stale tiles. Only the keys are kept, to avoid holding all the tile data in memory.</summary>
        private static List<(int Zoom, int Column, int TmsRow)> GetStaleTileKeys(SQLiteConnection connection)
        {
            DateTime cutoff = GetFreshnessCutoffUtc();
            var keys = new List<(int Zoom, int Column, int TmsRow)>();

            lock (connection)
            {
                foreach (MapTile maptile in connection.Table<MapTile>().Where(x => x.CreateDate <= cutoff))
                {
                    keys.Add((maptile.ZoomLevel, maptile.TileColumn, maptile.TileRow));
                }
            }

            return keys;
        }
    }
}