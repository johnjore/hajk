using hajk.Models;
using BruTile;
using BruTile.Cache;
using Serilog;
using SQLite;
using SharpGPX.GPX1_1;

namespace hajk
{
    /// <summary>
    /// Shared MBTiles download pipeline. Provider-specific code supplies the request and validation;
    /// this class owns concurrency, cache freshness, route references and SQLite persistence.
    /// </summary>
    internal static class TileDownloadServices
    {
        internal const string MbTilesFileExtension = ".mbtiles";
        internal const int PoiReferenceId = 999999;
        private const int MaxConcurrentDownloads = 5;

        private static readonly SemaphoreSlim DatabaseOperationLock = new(1, 1);

        /// <summary>Validates the file signature of a JPEG tile.</summary>
        internal static bool IsValidJpeg(byte[]? data) =>
            data is { Length: >= 4 } &&
            data[0] == 0xFF && data[1] == 0xD8 &&
            data[^2] == 0xFF && data[^1] == 0xD9;

        /// <summary>Validates the PNG signature of a tile.</summary>
        internal static bool IsValidPng(byte[]? data) =>
            data is { Length: >= 8 } &&
            data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A;

        /// <summary>Validates an image tile using its declared MBTiles format.</summary>
        internal static bool IsValidImage(byte[]? data, string format) =>
            format.Equals("jpg", StringComparison.OrdinalIgnoreCase) ||
            format.Equals("jpeg", StringComparison.OrdinalIgnoreCase)
                ? IsValidJpeg(data)
                : format.Equals("png", StringComparison.OrdinalIgnoreCase)
                    ? IsValidPng(data)
                    : data is { Length: > 0 };

        /// <summary>Serializes database operations that must not overlap downloads, backups or reference cleanup.</summary>
        internal static IDisposable AcquireDatabaseOperationLock()
        {
            DatabaseOperationLock.Wait();
            return new DatabaseOperationLease();
        }

        private static async Task<IDisposable> AcquireDatabaseOperationLockAsync()
        {
            await DatabaseOperationLock.WaitAsync().ConfigureAwait(false);
            return new DatabaseOperationLease();
        }

        internal static void BackupConnection(SQLiteConnection database, string destination)
        {
            using IDisposable lease = AcquireDatabaseOperationLock();
            lock (database)
                database.Backup(destination);
        }

        private sealed class DatabaseOperationLease : IDisposable
        {
            private bool _disposed;
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                DatabaseOperationLock.Release();
            }
        }

        /// <summary>Backs up a set of provider tile databases while tile downloads are paused.</summary>
        internal static void BackupDatabases(string sourceFolder, string destinationFolder, IEnumerable<string> databaseFiles)
        {
            using IDisposable lease = AcquireDatabaseOperationLock();
            foreach (string fileName in databaseFiles)
            {
                string source = Path.Combine(sourceFolder, fileName);
                if (!File.Exists(source)) continue;
                using var database = new SQLiteConnection(source,
                    SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex, true);
                database.Backup(Path.Combine(destinationFolder, fileName));
            }
        }

        /// <summary>Releases a route's references from the specified provider databases.</summary>
        internal static void RemoveRouteReferences(
            string databaseFolder, IEnumerable<(string FileName, int Zoom)> databases,
            boundsType tileBounds, int routeId)
        {
            using IDisposable lease = AcquireDatabaseOperationLock();
            foreach ((string fileName, int zoom) in databases)
            {
                string path = Path.Combine(databaseFolder, fileName);
                if (!File.Exists(path)) continue;

                AwesomeTiles.TileRange? range = GPXUtils.GPXUtils.GetTileRange(zoom, tileBounds);
                if (range == null) continue;

                try
                {
                    using var database = new SQLiteConnection(path,
                        SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex, true);
                    foreach (AwesomeTiles.Tile tile in range)
                    {
                        RemoveReference(database, zoom, tile.X, ToTmsRow(zoom, tile.Y), routeId);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to release route {RouteId} tile references from {Database}", routeId, fileName);
                }
            }
        }



        internal readonly record struct Result(int Cached, int Downloaded, int Failed);


        internal static int ToTmsRow(int zoom, int row) => (1 << zoom) - row - 1;

        /// <summary>Creates a standard MBTiles database using metadata supplied by its tile provider.</summary>
        internal static SQLiteConnection? OpenOrCreateDatabase(
            string? filename, string format, string name, int minZoom, int maxZoom,
            string attribution, string description)
        {
            if (string.IsNullOrWhiteSpace(filename)) return null;
            SQLiteConnection? database = null;
            try
            {
                string? folder = Path.GetDirectoryName(filename);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
                database = new SQLiteConnection(filename,
                    SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex, true);
                lock (database)
                {
                    database.CreateTable<MbTilesMetadata>();
                    database.CreateTable<MapTile>();
                    database.CreateIndex("tile_index", "tiles", new[] { "zoom_level", "tile_column", "tile_row" }, true);
                    string min = minZoom.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    string max = maxZoom.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    foreach (MbTilesMetadata item in new[]
                    {
                        new MbTilesMetadata { Name = "name", Value = name },
                        new MbTilesMetadata { Name = "format", Value = format },
                        new MbTilesMetadata { Name = "bounds", Value = "-180.0,-90.0,180.0,90.0" },
                        new MbTilesMetadata { Name = "center", Value = "0,0," + min },
                        new MbTilesMetadata { Name = "minzoom", Value = min },
                        new MbTilesMetadata { Name = "maxzoom", Value = max },
                        new MbTilesMetadata { Name = "attribution", Value = attribution },
                        new MbTilesMetadata { Name = "description", Value = description },
                        new MbTilesMetadata { Name = "type", Value = "baselayer" },
                        new MbTilesMetadata { Name = "version", Value = "1" }
                    }) database.InsertOrReplace(item);
                    database.Execute("PRAGMA application_id=0x4d504258;");
                }
                return database;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileDownloadServices - Failed to open or create MBTiles database {Database}", filename);
                database?.Dispose();
                return null;
            }
        }


        private const string TileInfoColumns = "id, zoom_level, tile_column, tile_row, createDate, reference";

        internal static string BuildTileUrl(string template, int zoom, int x, int y) =>
            template.Replace("{z}", zoom.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Replace("{x}", x.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Replace("{y}", y.ToString(System.Globalization.CultureInfo.InvariantCulture));

        internal static bool IsStale(DateTime createdUtc, TimeSpan maxAge) =>
            (DateTime.UtcNow - createdUtc) >= maxAge;

        internal static DateTime GetFreshnessCutoffUtc(int maxAgeDays) =>
            DateTime.UtcNow.AddDays(-maxAgeDays);

        internal static MapTile? LookupTile(SQLiteConnection database, int zoom, int column, int tmsRow) =>
            database.Table<MapTile>().FirstOrDefault(x =>
                x.ZoomLevel == zoom && x.TileColumn == column && x.TileRow == tmsRow);

        internal static MapTile? LookupTileInfo(SQLiteConnection database, int zoom, int column, int tmsRow) =>
            database.Query<MapTile>(
                $"SELECT {TileInfoColumns} FROM tiles WHERE zoom_level=? AND tile_column=? AND tile_row=? LIMIT 1",
                zoom, column, tmsRow).FirstOrDefault();

        internal static bool HasFreshTile(SQLiteConnection database, int zoom, int column, int tmsRow, DateTime freshAfterUtc)
        {
            lock (database)
                return database.Table<MapTile>().Any(x => x.ZoomLevel == zoom && x.TileColumn == column &&
                    x.TileRow == tmsRow && x.CreateDate > freshAfterUtc);
        }

        internal static bool HasFreshTileReference(SQLiteConnection database, int zoom, int column, int tmsRow,
            DateTime freshAfterUtc, int routeId)
        {
            lock (database)
            {
                MapTile? tile = LookupTileInfo(database, zoom, column, tmsRow);
                return tile != null && tile.CreateDate > freshAfterUtc &&
                    TileReferences.Parse(tile.Reference).Contains(routeId);
            }
        }

        internal static bool AddReference(SQLiteConnection database, int zoom, int column, int tmsRow, int routeId)
        {
            lock (database)
            {
                MapTile? tile = LookupTileInfo(database, zoom, column, tmsRow);
                if (tile == null) return false;
                if (TileReferences.Add(tile, routeId))
                    database.Execute("UPDATE tiles SET reference=? WHERE id=?", tile.Reference, tile.Id);
                return true;
            }
        }

        internal static bool SaveDownloadedTile(SQLiteConnection database, int zoom, int column, int tmsRow,
            byte[] data, int routeId)
        {
            lock (database)
            {
                MapTile? tile = LookupTileInfo(database, zoom, column, tmsRow);
                if (tile == null)
                {
                    tile = new MapTile { ZoomLevel=zoom, TileColumn=column, TileRow=tmsRow,
                        TileData=data, CreateDate=DateTime.UtcNow, Reference=string.Empty };
                    TileReferences.Add(tile, routeId);
                    return database.Insert(tile) > 0;
                }
                TileReferences.Add(tile, routeId);
                return database.Execute("UPDATE tiles SET tile_data=?, createDate=?, reference=? WHERE id=?",
                    data, DateTime.UtcNow, tile.Reference, tile.Id) > 0;
            }
        }

        internal static bool RemoveReference(SQLiteConnection database, int zoom, int column, int tmsRow, int routeId)
        {
            lock (database)
            {
                MapTile? tile = LookupTileInfo(database, zoom, column, tmsRow);
                if (tile == null) return false;
                List<int> references = TileReferences.Parse(tile.Reference);
                if (!references.Remove(routeId)) return false;
                if (references.Count == 0) database.Execute("DELETE FROM tiles WHERE id=?", tile.Id);
                else database.Execute("UPDATE tiles SET reference=? WHERE id=?", TileReferences.Serialize(references), tile.Id);
                return true;
            }
        }



        internal readonly record struct TileRangePlan(int Zoom, AwesomeTiles.TileRange Range);

        /// <summary>Counts missing or stale tiles in a range, optionally requiring a route reference.</summary>
        internal static (int Total, int Missing) CountTiles(
            SQLiteConnection database, IEnumerable<AwesomeTiles.Tile> tiles,
            int zoom, DateTime freshAfterUtc, int? routeId = null)
        {
            int total = 0, missing = 0;
            foreach (AwesomeTiles.Tile tile in tiles)
            {
                total++;
                int tmsRow = ToTmsRow(zoom, tile.Y);
                bool fresh = routeId.HasValue
                    ? HasFreshTileReference(database, zoom, tile.X, tmsRow, freshAfterUtc, routeId.Value)
                    : HasFreshTile(database, zoom, tile.X, tmsRow, freshAfterUtc);
                if (!fresh) missing++;
            }
            return (total, missing);
        }

        /// <summary>Plans the zoom ranges and optionally counts missing tiles, reporting progress to the caller.</summary>
        internal static List<TileRangePlan> PlanTileRanges(
            int minZoom, int maxZoom,
            Func<int, AwesomeTiles.TileRange?> getRange,
            SQLiteConnection database, DateTime freshAfterUtc, bool countMissing,
            Action<int, int, int, int, int>? zoomCounted = null)
        {
            var work = new List<TileRangePlan>();
            int zoomLevels = maxZoom - minZoom + 1;
            for (int zoom = minZoom; zoom <= maxZoom; zoom++)
            {
                AwesomeTiles.TileRange? range = getRange(zoom);
                if (range == null)
                {
                    Log.Warning("No tile range for zoom level {Zoom}", zoom);
                    zoomCounted?.Invoke(zoom, 0, 0, zoom - minZoom + 1, zoomLevels);
                    continue;
                }

                (int total, int missing) = countMissing
                    ? CountTiles(database, range, zoom, freshAfterUtc)
                    : (range.Count, 0);
                zoomCounted?.Invoke(zoom, total, missing, zoom - minZoom + 1, zoomLevels);
                if (total > 0) work.Add(new TileRangePlan(zoom, range));
            }
            return work;
        }

        /// <summary>Counts all required tiles across zoom levels, requiring a fresh route reference.</summary>
        internal static (int Total, int Missing) GetRouteTileStatus(
            SQLiteConnection? database, int minZoom, int maxZoom,
            Func<int, AwesomeTiles.TileRange?> getRange, DateTime freshAfterUtc, int routeId)
        {
            int total = 0, missing = 0;
            for (int zoom = minZoom; zoom <= maxZoom; zoom++)
            {
                AwesomeTiles.TileRange? range = getRange(zoom);
                if (range == null) continue;
                if (database == null)
                {
                    total += range.Count;
                    missing += range.Count;
                    continue;
                }
                (int zoomTotal, int zoomMissing) = CountTiles(database, range, zoom, freshAfterUtc, routeId);
                total += zoomTotal;
                missing += zoomMissing;
            }
            return (total, missing);
        }

        /// <summary>Copies cached tile records to another MBTiles database without carrying local ids or route references.</summary>
        internal static (int Exported, int Skipped) ExportTiles(
            SQLiteConnection source, SQLiteConnection target,
            IEnumerable<TileRangePlan> work, Action<bool>? tileProcessed = null)
        {
            using IDisposable lease = AcquireDatabaseOperationLock();
            int exported = 0, skipped = 0;
            target.RunInTransaction(() =>
            {
                foreach (TileRangePlan plan in work)
                {
                    foreach (AwesomeTiles.Tile tile in plan.Range)
                    {
                        try
                        {
                            MapTile? mapTile;
                            lock (source)
                                mapTile = LookupTile(source, plan.Zoom, tile.X, ToTmsRow(plan.Zoom, tile.Y));
                            if (mapTile == null)
                            {
                                skipped++;
                                Log.Warning("Tile {Zoom}/{X}/{Y} is not in the tile cache and is not exported",
                                    plan.Zoom, tile.X, tile.Y);
                            }
                            else
                            {
                                mapTile.Id = 0;
                                mapTile.Reference = string.Empty;
                                if (WriteTile(target, mapTile) > 0) exported++;
                                else skipped++;
                            }
                        }
                        catch (Exception ex)
                        {
                            skipped++;
                            Log.Error(ex, "Failed to export tile {Zoom}/{X}/{Y}", plan.Zoom, tile.X, tile.Y);
                        }
                        tileProcessed?.Invoke(false);
                    }
                }
            });
            return (exported, skipped);
        }

        internal static int WriteTile(SQLiteConnection database, MapTile tile)
        {
            if (tile.TileData == null) return 0;
            lock (database)
                return tile.Id == 0 ? database.Insert(tile) : database.Update(tile);
        }

        /// <summary>Imports MBTiles rows in batches, preserving local route references.</summary>
        internal static int ImportTiles(SQLiteConnection target, string sourcePath, int batchSize = 500)
        {
            using IDisposable lease = AcquireDatabaseOperationLock();
            int imported = 0;
            var batch = new List<MapTile>(batchSize);
            using var source = new SQLiteConnection(sourcePath,
                SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex, true);
            foreach (MapTile tile in source.Table<MapTile>())
            {
                batch.Add(tile);
                if (batch.Count < batchSize) continue;
                imported += ImportTileBatch(target, batch);
                batch.Clear();
            }
            imported += ImportTileBatch(target, batch);
            return imported;
        }

        private static int ImportTileBatch(SQLiteConnection target, List<MapTile> batch)
        {
            if (batch.Count == 0) return 0;
            int imported = 0;
            lock (target)
            {
                target.RunInTransaction(() =>
                {
                    foreach (MapTile incoming in batch)
                    {
                        try
                        {
                            MapTile? existing = LookupTile(target, incoming.ZoomLevel,
                                incoming.TileColumn, incoming.TileRow);
                            if (existing != null && existing.CreateDate >= incoming.CreateDate) continue;
                            incoming.Id = existing?.Id ?? 0;
                            incoming.Reference = existing?.Reference ?? string.Empty;
                            incoming.CreateDate = DateTime.UtcNow;
                            imported += WriteTile(target, incoming);
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "Failed to import tile {Zoom}/{Column}/{Row}",
                                incoming.ZoomLevel, incoming.TileColumn, incoming.TileRow);
                        }
                    }
                });
            }
            return imported;
        }

        internal static int PurgeStaleUnreferencedTiles(SQLiteConnection database, DateTime cutoffUtc)
        {
            using IDisposable lease = AcquireDatabaseOperationLock();
            lock (database)
                return database.Execute(
                    "DELETE FROM tiles WHERE createDate <= ? AND (reference IS NULL OR reference = '')",
                    cutoffUtc);
        }

        /// <summary>Refreshes stale tiles using a provider-supplied request function; stored TMS rows are converted to XYZ.</summary>
        internal static async Task<int> RefreshStaleTilesAsync(
            SQLiteConnection database, DateTime cutoffUtc,
            Func<int, int, int, Task<byte[]?>> downloadTile)
        {
            using IDisposable lease = await AcquireDatabaseOperationLockAsync().ConfigureAwait(false);
            List<(int Id, int Zoom, int Column, int TmsRow)> stale;
            lock (database)
            {
                stale = database.Query<MapTile>(
                    "SELECT id, zoom_level, tile_column, tile_row FROM tiles WHERE createDate <= ?",
                    cutoffUtc)
                    .Select(tile => (tile.Id, tile.ZoomLevel, tile.TileColumn, tile.TileRow))
                    .ToList();
            }

            int refreshed = 0;
            foreach ((int id, int zoom, int column, int tmsRow) in stale)
            {
                byte[]? data = await downloadTile(zoom, column, ToTmsRow(zoom, tmsRow)).ConfigureAwait(false);
                if (data == null) continue;
                lock (database)
                {
                    refreshed += database.Execute(
                        "UPDATE tiles SET tile_data = ?, createDate = ? WHERE id = ?",
                        data, DateTime.UtcNow, id);
                }
            }
            return refreshed;
        }

        internal static void Upsert(SQLiteConnection database, MapTile tile)
        {
            lock (database)
            {
                MapTile? old = LookupTile(database, tile.ZoomLevel, tile.TileColumn, tile.TileRow);
                if (old == null) database.Insert(tile);
                else
                {
                    tile.Id = old.Id;
                    tile.Reference = old.Reference;
                    database.Update(tile);
                }
            }
        }

        internal static bool TryRunMaintenance(SQLiteConnection database, out int emptyRemoved, out int duplicatesRemoved)
        {
            using IDisposable lease = AcquireDatabaseOperationLock();
            int empty = 0, duplicates = 0;
            lock (database)
            {
                database.RunInTransaction(() =>
                {
                    empty = database.Execute("DELETE FROM tiles WHERE tile_data IS NULL");
                    duplicates = RemoveDuplicateTiles(database);
                });
            }
            emptyRemoved = empty;
            duplicatesRemoved = duplicates;
            return true;
        }

        private static int RemoveDuplicateTiles(SQLiteConnection database)
        {
            List<MapTile> rows = database.Query<MapTile>(
                $"SELECT {TileInfoColumns} FROM tiles WHERE EXISTS (" +
                "SELECT 1 FROM tiles AS other WHERE other.zoom_level=tiles.zoom_level AND " +
                "other.tile_column=tiles.tile_column AND other.tile_row=tiles.tile_row AND other.id<>tiles.id) " +
                "ORDER BY zoom_level, tile_column, tile_row, id");
            int removed = 0, first = 0;
            while (first < rows.Count)
            {
                int last = first;
                while (last + 1 < rows.Count &&
                    rows[first].ZoomLevel == rows[last + 1].ZoomLevel &&
                    rows[first].TileColumn == rows[last + 1].TileColumn &&
                    rows[first].TileRow == rows[last + 1].TileRow) last++;
                MapTile keep = rows[last];
                bool changed = false;
                for (int i = first; i < last; i++)
                {
                    foreach (int id in TileReferences.Parse(rows[i].Reference))
                        changed |= TileReferences.Add(keep, id);
                    database.Execute("DELETE FROM tiles WHERE id=?", rows[i].Id);
                    removed++;
                }
                if (changed) database.Execute("UPDATE tiles SET reference=? WHERE id=?", keep.Reference, keep.Id);
                first = last + 1;
            }
            return removed;
        }


        /// <summary>Downloads a tile with the standard transient-network retry policy.</summary>
        internal static Task<byte[]> DownloadWithRetryAsync(
            Func<Task<byte[]>> request, string sourceName, int maxAttempts = 3) =>
            DownloadWithRetryAsync(
                request,
                ex => ex switch
                {
                    HttpRequestException http => http.StatusCode == null ||
                        http.StatusCode == System.Net.HttpStatusCode.RequestTimeout ||
                        http.StatusCode == System.Net.HttpStatusCode.TooManyRequests ||
                        (int)http.StatusCode.Value >= 500,
                    TaskCanceledException => true,
                    IOException => true,
                    _ => false
                },
                maxAttempts,
                attempt => TimeSpan.FromSeconds(attempt),
                sourceName);


        /// <summary>Fetches tile bytes and applies the common HTTP status policy without logging credential-bearing URLs.</summary>
        internal static async Task<byte[]> DownloadHttpBytesAsync(HttpClient client, string url, string sourceName)
        {
            using HttpResponseMessage response = await client.GetAsync(url).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.OK)
                return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);

            bool retryable = response.StatusCode == System.Net.HttpStatusCode.RequestTimeout ||
                response.StatusCode == System.Net.HttpStatusCode.TooManyRequests ||
                (int)response.StatusCode >= 500;
            Log.Warning("{Source} tile request returned HTTP {StatusCode}", sourceName, (int)response.StatusCode);
            if (retryable)
                throw new HttpRequestException($"{sourceName} tile request failed with HTTP {(int)response.StatusCode}.",
                    null, response.StatusCode);
            throw new InvalidOperationException($"{sourceName} tile request failed permanently with HTTP {(int)response.StatusCode}.");
        }

        internal static async Task<byte[]> DownloadWithRetryAsync(
            Func<Task<byte[]>> request,
            Func<Exception, bool> isRetryable,
            int maxAttempts,
            Func<int, TimeSpan> retryDelay,
            string sourceName)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await request().ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt < maxAttempts && isRetryable(ex))
                {
                    Log.Debug(ex, "Retrying {Source} tile request ({Attempt}/{MaxAttempts})",
                        sourceName, attempt + 1, maxAttempts);
                    await Task.Delay(retryDelay(attempt)).ConfigureAwait(false);
                }
            }
        }


        /// <summary>Downloads a provider's tiles into its own MBTiles database using the shared tile pipeline.</summary>
        internal static async Task<Result> DownloadProviderTilesAsync(
            string databasePath, string format, string databaseName, int zoom,
            string attribution, string description,
            IEnumerable<AwesomeTiles.Tile> tiles, int routeId,
            Func<int, int, Task<byte[]>> download,
            Func<byte[]?, bool> validate,
            Func<DateTime, bool> isFresh,
            string sourceName)
        {
            using IDisposable lease = await AcquireDatabaseOperationLockAsync().ConfigureAwait(false);
            Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
            using var database = OpenOrCreateDatabase(
                databasePath, format, databaseName, zoom, zoom, attribution, description)
                ?? throw new IOException($"Unable to open the {sourceName} MBTiles database.");
            return await DownloadAsync(
                database, tiles, zoom, routeId, download,
                data => validate(data), isFresh, sourceName: sourceName,
                validateCached: validate).ConfigureAwait(false);
        }

        /// <summary>Runs a provider-independent tile download while excluding backup, import and maintenance operations.</summary>
        internal static async Task<Result> DownloadDatabaseTilesAsync(
            SQLiteConnection database,
            IEnumerable<AwesomeTiles.Tile> tiles,
            int zoom,
            int routeId,
            Func<int, int, Task<byte[]>> download,
            Func<byte[], bool> validate,
            Func<DateTime, bool> isFresh,
            Action<bool>? tileProcessed = null,
            string sourceName = "tile source",
            Func<byte[]?, bool>? validateCached = null)
        {
            using IDisposable lease = await AcquireDatabaseOperationLockAsync().ConfigureAwait(false);
            return await DownloadAsync(
                database, tiles, zoom, routeId, download, validate, isFresh,
                tileProcessed, sourceName, validateCached).ConfigureAwait(false);
        }

        internal static async Task<Result> DownloadAsync(
            SQLiteConnection database,
            IEnumerable<AwesomeTiles.Tile> tiles,
            int zoom,
            int routeId,
            Func<int, int, Task<byte[]>> download,
            Func<byte[], bool> validate,
            Func<DateTime, bool> isFresh,
            Action<bool>? tileProcessed = null,
            string sourceName = "tile source",
            Func<byte[]?, bool>? validateCached = null)
        {
            int cached = 0, downloaded = 0, failed = 0;
            using var limit = new SemaphoreSlim(MaxConcurrentDownloads);
            var tasks = tiles.Select(async tile =>
            {
                bool wasMissing = false;
                await limit.WaitAsync().ConfigureAwait(false);
                try
                {
                    int tmsY = ToTmsRow(zoom, tile.Y);
                    MapTile? existing;
                    lock (database)
                    {
                        existing = validateCached == null
                            ? LookupTileInfo(database, zoom, tile.X, tmsY)
                            : LookupTile(database, zoom, tile.X, tmsY);
                        if (existing != null && isFresh(existing.CreateDate) &&
                            (validateCached == null || validateCached(existing.TileData)))
                        {
                            AddReference(database, zoom, tile.X, tmsY, routeId);
                            Interlocked.Increment(ref cached);
                            return;
                        }
                    }

                    wasMissing = true;
                    byte[] data = await download(tile.X, tile.Y).ConfigureAwait(false);
                    if (!validate(data))
                        throw new InvalidDataException($"The {sourceName} response for {zoom}/{tile.X}/{tile.Y} was not a valid tile.");
                    if (!SaveDownloadedTile(database, zoom, tile.X, tmsY, data, routeId))
                        throw new IOException("SQLite did not save the downloaded tile.");
                    Interlocked.Increment(ref downloaded);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    if (ex is HttpRequestException or TaskCanceledException or SQLiteException or IOException)
                        Log.Information(ex, "{Source} tile unavailable at {Zoom}/{X}/{Y}", sourceName, zoom, tile.X, tile.Y);
                    else
                        Log.Error(ex, "Unexpected {Source} tile processing failure at {Zoom}/{X}/{Y}", sourceName, zoom, tile.X, tile.Y);
                }
                finally
                {
                    limit.Release();
                    tileProcessed?.Invoke(wasMissing);
                }
            });
            await Task.WhenAll(tasks).ConfigureAwait(false);
            return new Result(cached, downloaded, failed);
        }

        internal static void RemoveRouteReference(SQLiteConnection database, int zoom, int x, int tmsY, int routeId) =>
            RemoveReference(database, zoom, x, tmsY, routeId);

        /// <summary>Atomically replaces an MBTiles database and removes sidecar files from the previous database.</summary>
        internal static void ReplaceDatabaseFile(string sourceFile, string destinationFile)
        {
            string partialFile = destinationFile + ".restoring";
            File.Copy(sourceFile, partialFile, overwrite: true);
            foreach (string suffix in new[] { "-journal", "-wal", "-shm" })
                File.Delete(destinationFile + suffix);
            File.Move(partialFile, destinationFile, overwrite: true);
        }

        /// <summary>Merges a backup MBTiles database, remapping route references and preserving newer local tiles.</summary>
        internal static (int Total, int Written) MergeTilesFromBackup(
            string backupFile, string targetFile, SQLiteConnection? active,
            Dictionary<int, int>? gpxIds, Action<int, int>? batchProcessed = null,
            int batchSize = 500)
        {
            using SQLiteConnection source = new(
                backupFile, SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex, true);
            source.CreateTable<MapTile>();

            bool targetIsActive = active != null &&
                string.Equals(Path.GetFullPath(active.DatabasePath), Path.GetFullPath(targetFile), StringComparison.Ordinal);
            using SQLiteConnection? ownConnection = targetIsActive
                ? null
                : new SQLiteConnection(targetFile, SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex, true);
            SQLiteConnection target = ownConnection ?? active!;

            int total = source.Table<MapTile>().Count();
            if (total == 0) return (0, 0);

            var batch = new List<MapTile>(batchSize);
            int processed = 0, written = 0;
            foreach (MapTile tile in source.Table<MapTile>())
            {
                batch.Add(tile);
                if (batch.Count < batchSize) continue;
                written += MergeTileBatch(target, batch, gpxIds);
                processed += batch.Count;
                batch.Clear();
                batchProcessed?.Invoke(processed, total);
            }

            if (batch.Count > 0)
            {
                written += MergeTileBatch(target, batch, gpxIds);
                processed += batch.Count;
                batchProcessed?.Invoke(processed, total);
            }

            Log.Information("Restore - Merged {Written} of {Total} tiles into '{File}'",
                written, total, Path.GetFileName(targetFile));
            return (total, written);
        }

        private static int MergeTileBatch(SQLiteConnection target, List<MapTile> tiles, Dictionary<int, int>? gpxIds)
        {
            int written = 0;
            lock (target)
            {
                target.RunInTransaction(() =>
                {
                    foreach (MapTile incoming in tiles)
                    {
                        List<int> backupReferences = MapReferences(incoming.Reference, gpxIds);
                        MapTile? existing = LookupTile(target, incoming.ZoomLevel, incoming.TileColumn, incoming.TileRow);
                        if (existing != null && existing.CreateDate >= incoming.CreateDate)
                        {
                            if (AddReferences(existing, backupReferences))
                                target.Update(existing);
                            continue;
                        }

                        incoming.Id = existing?.Id ?? 0;
                        incoming.Reference = existing?.Reference ?? string.Empty;
                        AddReferences(incoming, backupReferences);
                        written += WriteTile(target, incoming);
                    }
                });
            }
            return written;
        }

        private static List<int> MapReferences(string? backupReference, Dictionary<int, int>? gpxIds)
        {
            var mapped = new List<int>();
            foreach (int id in TileReferences.Parse(backupReference))
            {
                int newId;
                if (id == PoiReferenceId || gpxIds == null)
                    newId = id;
                else if (!gpxIds.TryGetValue(id, out newId))
                    continue;
                if (!mapped.Contains(newId)) mapped.Add(newId);
            }
            return mapped;
        }

        private static bool AddReferences(MapTile tile, IEnumerable<int> references)
        {
            bool changed = false;
            foreach (int id in references)
                changed |= TileReferences.Add(tile, id);
            return changed;
        }

        /// <summary>Remaps GPX references in a restored MBTiles database.</summary>
        internal static int RemapTileReferences(string databaseFile, Dictionary<int, int> gpxIds)
        {
            using var database = new SQLiteConnection(
                databaseFile, SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex, true);
            List<MapTile> referenced = database.Query<MapTile>(
                "SELECT id, reference FROM tiles WHERE reference IS NOT NULL AND reference <> ''");
            lock (database)
            {
                database.RunInTransaction(() =>
                {
                    foreach (MapTile tile in referenced)
                    {
                        List<int> mapped = MapReferences(tile.Reference, gpxIds);
                        database.Execute("UPDATE tiles SET reference = ? WHERE id = ?",
                            mapped.Count == 0 ? string.Empty : TileReferences.Serialize(mapped), tile.Id);
                    }
                });
            }
            Log.Debug("Restore - Updated the references of {Count} tiles in '{File}'",
                referenced.Count, Path.GetFileName(databaseFile));
            return referenced.Count;
        }

        /// <summary>Mapsui persistent-cache adapter over the shared MBTiles operations.</summary>
        public sealed class MbTileCache : IPersistentCache<byte[]>, IDisposable
        {
            //Everything needed to decide what to do with a tile. The tile data is large, so it is left out

            private static readonly object ActiveSync = new();
            private static readonly List<MbTileCache> OpenCaches = new();
            private static volatile SQLiteConnection? _sqlConn;

            private SQLiteConnection? _connection;
            private readonly TimeSpan _browseCacheMaxAge;

            public MbTileCache(SQLiteConnection? connection, TimeSpan browseCacheMaxAge)
            {
                _connection = connection;
                _browseCacheMaxAge = browseCacheMaxAge;

                lock (ActiveSync)
                {
                    foreach (MbTileCache previous in OpenCaches.ToArray())
                    {
                        previous.Dispose();
                    }

                    if (_connection != null)
                    {
                        OpenCaches.Add(this);
                    }

                    _sqlConn = _connection;
                }
            }

            /// <summary>The caches that are open (a snapshot). Normally there is one, or none.</summary>
            public static IReadOnlyList<MbTileCache> OpenConnections
            {
                get
                {
                    lock (ActiveSync)
                    {
                        return OpenCaches.ToArray();
                    }
                }
            }

            /// <summary>The connection to the database of the active cache, or <c>null</c> if no database is open.</summary>
            public static SQLiteConnection? SqlConn => _sqlConn;

            /// <summary>False when the database could not be opened. The cache then ignores all requests.</summary>
            public bool IsOpen => _connection != null;

            public void Add(TileIndex index, byte[] tile)
            {
                SQLiteConnection? connection = _connection;
                if (connection == null)
                {
                    return;
                }

                try
                {
                    TileDownloadServices.Upsert(connection, new MapTile
                    {
                        ZoomLevel = index.Level,
                        TileColumn = index.Col,
                        TileRow = TileDownloadServices.ToTmsRow(index.Level, index.Row),
                        TileData = tile,
                        CreateDate = DateTime.UtcNow,
                        Reference = string.Empty, //Blank when browsing
                    });
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "OSMTileCache - Add()");
                }
            }

            public byte[]? Find(TileIndex index)
            {
                SQLiteConnection? connection = _connection;
                if (connection == null)
                {
                    return null;
                }

                try
                {
                    lock (connection)
                    {
                        MapTile? tile = TileDownloadServices.LookupTile(connection, index.Level, index.Col, TileDownloadServices.ToTmsRow(index.Level, index.Row));
                        if (tile == null)
                        {
                            return null;
                        }

                        //Stale tiles are only a cache miss when browsing. Tiles belonging to a GPX/POI (reference set) are kept for offline use
                        if (string.IsNullOrEmpty(tile.Reference) && TileDownloadServices.IsStale(tile.CreateDate, _browseCacheMaxAge))
                        {
                            return null;
                        }

                        return tile.TileData;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "OSMTileCache - Find()");
                    return null;
                }
            }

            public void Remove(TileIndex index)
            {
                //Intentionally empty: stale, unreferenced tiles are a miss in Find() and get overwritten by Add(),
                //and tiles referenced by a GPX/POI are removed through RemoveReference()
            }

            public void Dispose()
            {
                SQLiteConnection? connection = Interlocked.Exchange(ref _connection, null);
                if (connection == null)
                {
                    return;
                }

                try
                {
                    lock (connection)
                    {
                        connection.Close();
                        connection.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "OSMTileCache - Dispose()");
                }

                lock (ActiveSync)
                {
                    OpenCaches.Remove(this);

                    if (ReferenceEquals(_sqlConn, connection))
                    {
                        _sqlConn = null;
                    }
                }
            }

            #region Maintenance

            /// <summary>
            /// Cleans the active database: removes tiles without data, and keeps only the newest of tiles at the same position
            /// (the references of the removed duplicates are moved to the tile that is kept).
            /// </summary>
            /// <returns><c>false</c> if no database is open.</returns>
            public static bool TryRunMaintenance(out int emptyRemoved, out int duplicatesRemoved)
            {
                SQLiteConnection? connection = SqlConn;
                if (connection == null)
                {
                    emptyRemoved = 0;
                    duplicatesRemoved = 0;
                    return false;
                }
                bool result = TileDownloadServices.TryRunMaintenance(connection, out emptyRemoved, out duplicatesRemoved);
                Log.Information("OSMTileCache - Maintenance removed {Empty} tiles without data and {Duplicates} duplicate tiles", emptyRemoved, duplicatesRemoved);
                return result;
            }

            /// <summary>Keeps the tile with the highest id of every position, and gives it the references of the others.</summary>
            /// <returns>The number of tiles removed.</returns>
            #endregion

            #region Reading and writing tiles of the active database

            /// <summary>Gets the tile from the active database. <paramref name="tmsRow"/> is the TMS row, as stored.</summary>
            public static MapTile? FindTile(int zoomLevel, int tileColumn, int tmsRow)
            {
                SQLiteConnection? connection = SqlConn;
                if (connection == null) return null;
                lock (connection) return TileDownloadServices.LookupTile(connection, zoomLevel, tileColumn, tmsRow);
            }

            /// <summary>Gets the tile from the active database without its data (<see cref="MapTile.TileData"/> is <c>null</c>).</summary>
            public static MapTile? FindTileInfo(int zoomLevel, int tileColumn, int tmsRow)
            {
                SQLiteConnection? connection = SqlConn;
                if (connection == null) return null;
                lock (connection) return TileDownloadServices.LookupTileInfo(connection, zoomLevel, tileColumn, tmsRow);
            }

            /// <summary>Checks if the active database holds the tile, created after <paramref name="freshAfterUtc"/>. Does not load the tile data.</summary>
            public static bool HasFreshTile(int zoomLevel, int tileColumn, int tmsRow, DateTime freshAfterUtc)
            {
                SQLiteConnection? connection = SqlConn;
                return connection != null && TileDownloadServices.HasFreshTile(connection, zoomLevel, tileColumn, tmsRow, freshAfterUtc);
            }

            /// <summary>Checks whether a fresh cached tile is referenced by a particular route or track.</summary>
            public static bool HasFreshTileReference(int zoomLevel, int tileColumn, int tmsRow, DateTime freshAfterUtc, int id)
            {
                SQLiteConnection? connection = SqlConn;
                return connection != null && TileDownloadServices.HasFreshTileReference(connection, zoomLevel, tileColumn, tmsRow, freshAfterUtc, id);
            }

            /// <summary>
            /// Adds the id to the references of a tile that is already in the active database. The tile data is not touched.
            /// </summary>
            /// <returns><c>false</c> if there is no such tile.</returns>
            public static bool AddReference(int zoomLevel, int tileColumn, int tmsRow, int id)
            {
                SQLiteConnection? connection = SqlConn;
                return connection != null && TileDownloadServices.AddReference(connection, zoomLevel, tileColumn, tmsRow, id);
            }

            /// <summary>
            /// Stores a downloaded tile in the active database, replacing the data of the tile that is there (if any),
            /// and adds the id to its references.
            /// </summary>
            /// <returns><c>false</c> if no database is open.</returns>
            public static bool SaveDownloadedTile(int zoomLevel, int tileColumn, int tmsRow, byte[] data, int id)
            {
                SQLiteConnection? connection = SqlConn;
                return connection != null && TileDownloadServices.SaveDownloadedTile(connection, zoomLevel, tileColumn, tmsRow, data, id);
            }

            /// <summary>
            /// Removes the id from the references of a tile in the active database. The tile is deleted when nothing else references it.
            /// </summary>
            /// <returns><c>true</c> if the tile was in the database and referenced the id.</returns>
            public static bool RemoveReference(int zoomLevel, int tileColumn, int tmsRow, int id)
            {
                SQLiteConnection? connection = SqlConn;
                return connection != null && TileDownloadServices.RemoveReference(connection, zoomLevel, tileColumn, tmsRow, id);
            }


            #endregion
        }

    }
}
