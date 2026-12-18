using BruTile;
using BruTile.Cache;
using hajk.Models;
using Mapsui.Projections;
using Serilog;
using SharpGPX;
using SharpGPX.GPX1_1;
using SQLite;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Text.Json;

namespace hajk
{
    internal enum TileImageFormat
    {
        Any,
        Png,
        Jpeg
    }

    internal sealed record TileDownloadPlan(int Zoom, IReadOnlyList<(int X, int Y)> Coordinates)
    {
        internal int Total => Coordinates.Count;
    }

    /// <summary>
    /// Provider-independent tile transport and MBTiles operations. Source adapters supply requests,
    /// image format, zoom and cache lifetime; this service owns planning, validation, retries,
    /// persistence, references, import/export, maintenance, backup and restore merging.
    /// </summary>
    internal static class TileDownloadServices
    {
        internal const string MbTilesFileExtension = ".mbtiles";
        internal const int PoiReferenceId = 999999;
        private const int DownloadConcurrency = 6;
        private const int MaxDownloadAttempts = 3;
        private const int ImportBatchSize = 500;
        private const string ApplicationIdPragma = "PRAGMA application_id=0x4d504258;";
        private const string TileInfoColumns = "id, zoom_level, tile_column, tile_row, createDate, reference";

        private static readonly object DatabaseSync = new();
        private static readonly HttpClient Http = CreateHttpClient();

        internal static int OsmToTms(int zoom, int row) => (1 << zoom) - row - 1;

        internal static string BuildTileUrl(string template, int zoom, int x, int y)
        {
            return template
                .Replace("{z}", zoom.ToString(CultureInfo.InvariantCulture))
                .Replace("{x}", x.ToString(CultureInfo.InvariantCulture))
                .Replace("{y}", y.ToString(CultureInfo.InvariantCulture));
        }

        internal static bool IsValidPng(byte[]? data)
        {
            return data is { Length: >= 20 } &&
                data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
                data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A &&
                data[12] == 0x49 && data[13] == 0x48 && data[14] == 0x44 && data[15] == 0x52 &&
                data[^12] == 0x00 && data[^11] == 0x00 && data[^10] == 0x00 && data[^9] == 0x00 &&
                data[^8] == 0x49 && data[^7] == 0x45 && data[^6] == 0x4E && data[^5] == 0x44;
        }

        internal static bool IsValidJpeg(byte[]? data)
        {
            return data is { Length: >= 4 } && data[0] == 0xFF && data[1] == 0xD8 &&
                data[2] == 0xFF && data[^2] == 0xFF && data[^1] == 0xD9;
        }

        internal static bool IsValidImage(byte[]? data, TileImageFormat format)
        {
            return format switch
            {
                TileImageFormat.Png => IsValidPng(data),
                TileImageFormat.Jpeg => IsValidJpeg(data),
                _ => IsValidPng(data) || IsValidJpeg(data)
            };
        }

        internal static bool IsFresh(DateTime createdUtc, TimeSpan? maxAge)
        {
            return !maxAge.HasValue || createdUtc > DateTime.UtcNow.Subtract(maxAge.Value);
        }

        internal static DateTime GetFreshnessCutoffUtc(TimeSpan maxAge)
        {
            return DateTime.UtcNow.Subtract(maxAge);
        }

        internal static SQLiteConnection? OpenOrCreateDatabase(
            string? filename,
            string format,
            string? name = null,
            string? attribution = null,
            string? description = null,
            int? minZoom = null,
            int? maxZoom = null)
        {
            if (string.IsNullOrWhiteSpace(filename))
            {
                Log.Error("TileDownloadServices - No MBTiles filename was supplied");
                return null;
            }

            SQLiteConnection? connection = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filename))!);
                connection = new SQLiteConnection(filename,
                    SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex, true);

                lock (DatabaseSync)
                {
                    connection.CreateTable<MbTilesMetadata>();
                    connection.CreateTable<MapTile>();
                    connection.CreateIndex("tile_index", "tiles",
                        new[] { "zoom_level", "tile_column", "tile_row" }, true);

                    string appName = Platform.AppContext.GetString(Resource.String.app_name);
                    string min = (minZoom ?? Fragment_Preferences.MinZoom).ToString(CultureInfo.InvariantCulture);
                    string max = (maxZoom ?? Fragment_Preferences.MaxZoom).ToString(CultureInfo.InvariantCulture);
                    foreach (MbTilesMetadata metadata in new[]
                    {
                        new MbTilesMetadata { Name = "name", Value = name ?? appName },
                        new MbTilesMetadata { Name = "format", Value = format },
                        new MbTilesMetadata { Name = "bounds", Value = "-180.0,-90.0,180.0,90.0" },
                        new MbTilesMetadata { Name = "center", Value = "0,0," + min },
                        new MbTilesMetadata { Name = "minzoom", Value = min },
                        new MbTilesMetadata { Name = "maxzoom", Value = max },
                        new MbTilesMetadata { Name = "attribution", Value = attribution ?? "© OpenStreetMap contributors https://www.openstreetmap.org/copyright" },
                        new MbTilesMetadata { Name = "description", Value = description ?? "Offline database for " + appName },
                        new MbTilesMetadata { Name = "type", Value = "baselayer" },
                        new MbTilesMetadata { Name = "version", Value = "1" }
                    })
                    {
                        connection.InsertOrReplace(metadata);
                    }

                    connection.Execute(ApplicationIdPragma);
                }

                return connection;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileDownloadServices - Unable to open MBTiles database '{Database}'", filename);
                connection?.Dispose();
                return null;
            }
        }

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (request, certificate, chain, errors) =>
                {
                    if (errors == SslPolicyErrors.None)
                        return true;

                    string? host = request?.RequestUri?.Host;
                    return host != null && TileCache.IsCustomServerHost(host);
                }
            };

            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        }

        /// <summary>
        /// Makes a bounded retry for network failures, HTTP 408/429 and server errors. Authentication,
        /// permission, missing-resource and other client errors are permanent. Credentials are never logged.
        /// </summary>
        internal static async Task<HttpResponseMessage?> SendWithRetryAsync(
            Func<CancellationToken, Task<HttpRequestMessage>> requestFactory,
            CancellationToken cancellationToken = default)
        {
            for (int attempt = 1; attempt <= MaxDownloadAttempts; attempt++)
            {
                try
                {
                    using HttpRequestMessage request = await requestFactory(cancellationToken).ConfigureAwait(false);
                    request.Headers.TryAddWithoutValidation("User-Agent", "Walkabout offline map tile downloader");
                    HttpResponseMessage response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                    bool retryable = response.StatusCode == HttpStatusCode.RequestTimeout ||
                        response.StatusCode == HttpStatusCode.TooManyRequests ||
                        (int)response.StatusCode >= 500;

                    if (response.IsSuccessStatusCode || !retryable || attempt == MaxDownloadAttempts)
                        return response;

                    Log.Warning("Tile request failed with HTTP {StatusCode}; retrying",
                        (int)response.StatusCode);
                    response.Dispose();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (
                    ex is HttpRequestException or TaskCanceledException or IOException)
                {
                    // Request exceptions can include the request URI. Avoid logging it because
                    // Mapbox credentials are carried in the query string.
                    Log.Warning("Tile request failed on attempt {Attempt} ({ExceptionType})",
                        attempt, ex.GetType().Name);
                    if (attempt == MaxDownloadAttempts)
                        return null;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "TileDownloadServices - SendWithRetryAsync()");
                    return null;
                }

                await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken).ConfigureAwait(false);
            }

            return null;
        }

        internal static async Task<byte[]?> DownloadImageAsync(
            Func<CancellationToken, Task<HttpRequestMessage>> requestFactory,
            TileImageFormat format,
            CancellationToken cancellationToken = default)
        {
            for (int attempt = 1; attempt <= MaxDownloadAttempts; attempt++)
            {
                using HttpResponseMessage? response = await SendWithRetryAsync(
                    requestFactory, cancellationToken).ConfigureAwait(false);
                if (response == null)
                    return null;

                if (response.StatusCode != HttpStatusCode.OK)
                {
                    Log.Warning("Tile request ended with HTTP {StatusCode}", (int)response.StatusCode);
                    return null;
                }

                try
                {
                    byte[] data = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                    if (IsValidImage(data, format))
                        return data;

                    Log.Warning("Tile server returned an invalid {Format} image ({Length} bytes); attempt {Attempt}",
                        format, data.Length, attempt);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Unable to read tile image response on attempt {Attempt}", attempt);
                }

                if (attempt < MaxDownloadAttempts)
                    await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken).ConfigureAwait(false);
            }

            return null;
        }

        internal static Task<byte[]?> DownloadImageAsync(string url)
        {
            return DownloadImageAsync(
                _ => Task.FromResult(new HttpRequestMessage(HttpMethod.Get, url)),
                TileImageFormat.Any);
        }

        /// <summary>Creates one tile plan using the same AwesomeTiles ranges as offline map downloads.</summary>
        internal static TileDownloadPlan? PlanTiles(int zoom, AwesomeTiles.TileRange? range)
        {
            if (range == null)
                return null;

            try
            {
                var coordinates = new List<(int X, int Y)>();
                foreach (AwesomeTiles.Tile tile in range)
                    coordinates.Add((tile.X, tile.Y));

                return new TileDownloadPlan(zoom, coordinates);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileDownloadServices - Failed to plan tiles at zoom {Zoom}", zoom);
                return null;
            }
        }

        /// <summary>Counts the missing or expired coordinates in a previously planned range.</summary>
        internal static int CountTilesToDownload(
            string databasePath,
            TileDownloadPlan plan,
            TimeSpan? maxAge,
            TileImageFormat format,
            int? referenceId = null)
        {
            SQLiteConnection? connection = GetOpenConnection(databasePath);
            bool ownsConnection = false;
            try
            {
                if (connection == null && File.Exists(databasePath))
                {
                    connection = new SQLiteConnection(databasePath,
                        SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex, true);
                    ownsConnection = true;
                }

                int missing = 0;
                lock (DatabaseSync)
                {
                    foreach ((int x, int y) in plan.Coordinates)
                    {
                        MapTile? tile = connection == null
                            ? null
                            : LookupTile(connection, plan.Zoom, x, OsmToTms(plan.Zoom, y));
                        bool valid = tile != null && IsFresh(tile.CreateDate, maxAge) &&
                            IsValidImage(tile.TileData, format);
                        if (!valid || (referenceId.HasValue &&
                            !TileReferences.Parse(tile!.Reference).Contains(referenceId.Value)))
                            missing++;
                    }
                }

                return missing;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileDownloadServices - Failed to count tiles at zoom {Zoom}", plan.Zoom);
                return plan.Total;
            }
            finally
            {
                if (ownsConnection)
                    connection?.Dispose();
            }
        }

        /// <summary>
        /// Downloads/reuses the tiles in a plan. Existing references are preserved and the supplied route
        /// reference is added to every tile, including fresh tiles that did not previously reference the route.
        /// </summary>
        internal static async Task<(int Cached, int Downloaded, int Failed)> DownloadTilesAsync(
            string databasePath,
            string format,
            string databaseName,
            string attribution,
            string description,
            int minZoom,
            int maxZoom,
            TileDownloadPlan plan,
            TimeSpan? maxAge,
            TileImageFormat imageFormat,
            int? referenceId,
            Func<int, int, CancellationToken, Task<HttpRequestMessage>> requestFactory,
            Action<int>? progress = null,
            Action<bool>? tileProcessed = null,
            CancellationToken cancellationToken = default)
        {
            SQLiteConnection? connection = GetOpenConnection(databasePath);
            bool ownsConnection = false;

            try
            {
                if (connection == null)
                {
                    connection = OpenOrCreateDatabase(databasePath, format, databaseName,
                        attribution, description, minZoom, maxZoom);
                    ownsConnection = true;
                }

                if (connection == null)
                    return (0, 0, plan.Total);

                int cached = 0;
                int downloaded = 0;
                int failed = 0;
                int completed = 0;
                using var semaphore = new SemaphoreSlim(DownloadConcurrency);

                var tasks = plan.Coordinates.Select(async coordinate =>
                {
                    await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                    bool wasMissing = true;
                    try
                    {
                        int tmsY = OsmToTms(plan.Zoom, coordinate.Y);
                        MapTile? existing;
                        lock (DatabaseSync)
                        {
                            existing = LookupTile(connection, plan.Zoom, coordinate.X, tmsY);
                            if (existing?.TileData is { Length: > 0 } cachedData &&
                                IsFresh(existing.CreateDate, maxAge) &&
                                IsValidImage(cachedData, imageFormat))
                            {
                                if (referenceId.HasValue)
                                    AddTileReference(connection, existing, referenceId.Value);
                                Interlocked.Increment(ref cached);
                                wasMissing = false;
                                return;
                            }
                        }

                        byte[]? data = await DownloadImageAsync(
                            token => requestFactory(coordinate.X, coordinate.Y, token),
                            imageFormat, cancellationToken).ConfigureAwait(false);

                        if (data == null)
                        {
                            Interlocked.Increment(ref failed);
                            return;
                        }

                        lock (DatabaseSync)
                        {
                            MapTile? current = LookupTile(connection, plan.Zoom, coordinate.X, tmsY);
                            if (current?.TileData is { Length: > 0 } currentData &&
                                IsFresh(current.CreateDate, maxAge) &&
                                IsValidImage(currentData, imageFormat))
                            {
                                if (referenceId.HasValue)
                                    AddTileReference(connection, current, referenceId.Value);
                                Interlocked.Increment(ref cached);
                                wasMissing = false;
                                return;
                            }

                            MapTile tile = current ?? new MapTile
                            {
                                ZoomLevel = plan.Zoom,
                                TileColumn = coordinate.X,
                                TileRow = tmsY,
                                Reference = string.Empty
                            };
                            tile.TileData = data;
                            tile.CreateDate = DateTime.UtcNow;
                            if (referenceId.HasValue)
                                TileReferences.Add(tile, referenceId.Value);

                            int rows = current == null ? connection.Insert(tile) : connection.Update(tile);
                            if (rows != 1)
                            {
                                Interlocked.Increment(ref failed);
                                Log.Error("SQLite wrote {Rows} rows for tile {Zoom}/{X}/{Y}",
                                    rows, plan.Zoom, coordinate.X, coordinate.Y);
                            }
                            else
                            {
                                Interlocked.Increment(ref downloaded);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failed);
                        Log.Warning(ex, "Tile download failed for {Zoom}/{X}/{Y}",
                            plan.Zoom, coordinate.X, coordinate.Y);
                    }
                    finally
                    {
                        semaphore.Release();
                        int done = Interlocked.Increment(ref completed);
                        try { tileProcessed?.Invoke(wasMissing); }
                        catch (Exception ex) { Log.Debug(ex, "Unable to report tile progress"); }
                        try { progress?.Invoke(done * 100 / Math.Max(plan.Total, 1)); }
                        catch (Exception ex) { Log.Debug(ex, "Unable to report tile download progress"); }
                    }
                });

                await Task.WhenAll(tasks).ConfigureAwait(false);
                Log.Information(
                    "Tile database {Database}, zoom {Zoom}: {Total} required; {Cached} cached, {Downloaded} downloaded, {Failed} failed",
                    Path.GetFileName(databasePath), plan.Zoom, plan.Total, cached, downloaded, failed);
                return (cached, downloaded, failed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileDownloadServices - DownloadTilesAsync() for '{Database}'", databasePath);
                return (0, 0, plan.Total);
            }
            finally
            {
                if (ownsConnection)
                    connection?.Dispose();
            }
        }

        private static SQLiteConnection? GetOpenConnection(string databasePath)
        {
            SQLiteConnection? active = PersistentTileCache.SqlConn;
            return active != null &&
                string.Equals(Path.GetFullPath(active.DatabasePath), Path.GetFullPath(databasePath),
                    StringComparison.OrdinalIgnoreCase)
                ? active
                : null;
        }

        private static MapTile? LookupTile(SQLiteConnection connection, int zoom, int x, int tmsY)
        {
            return connection.Table<MapTile>()
                .FirstOrDefault(tile => tile.ZoomLevel == zoom &&
                    tile.TileColumn == x && tile.TileRow == tmsY);
        }

        private static MapTile? LookupTileInfo(SQLiteConnection connection, int zoom, int x, int tmsY)
        {
            return connection.Query<MapTile>(
                "SELECT " + TileInfoColumns +
                " FROM tiles WHERE zoom_level = ? AND tile_column = ? AND tile_row = ? LIMIT 1",
                zoom, x, tmsY).FirstOrDefault();
        }

        private static bool AddTileReference(SQLiteConnection connection, MapTile tile, int id)
        {
            if (!TileReferences.Add(tile, id))
                return false;

            connection.Execute("UPDATE tiles SET reference = ? WHERE id = ?",
                tile.Reference, tile.Id);
            return true;
        }

        internal static bool RemoveReference(
            SQLiteConnection connection, int zoom, int x, int tmsY, int id)
        {
            lock (DatabaseSync)
            {
                MapTile? tile = LookupTileInfo(connection, zoom, x, tmsY);
                if (tile == null)
                    return false;

                List<int> references = TileReferences.Parse(tile.Reference);
                if (!references.Remove(id))
                    return false;

                if (references.Count == 0)
                    connection.Execute("DELETE FROM tiles WHERE id = ?", tile.Id);
                else
                    connection.Execute("UPDATE tiles SET reference = ? WHERE id = ?",
                        TileReferences.Serialize(references), tile.Id);
                return true;
            }
        }

        internal static bool AddReference(
            SQLiteConnection connection, int zoom, int x, int tmsY, int id)
        {
            lock (DatabaseSync)
            {
                MapTile? tile = LookupTileInfo(connection, zoom, x, tmsY);
                if (tile == null)
                    return false;

                AddTileReference(connection, tile, id);
                return true;
            }
        }

        internal static bool SaveDownloadedTile(
            SQLiteConnection connection, int zoom, int x, int tmsY, byte[] data, int id)
        {
            if (!IsValidImage(data, TileImageFormat.Any))
                return false;

            lock (DatabaseSync)
            {
                MapTile? existing = LookupTileInfo(connection, zoom, x, tmsY);
                MapTile tile = existing ?? new MapTile
                {
                    ZoomLevel = zoom,
                    TileColumn = x,
                    TileRow = tmsY,
                    Reference = string.Empty
                };
                tile.TileData = data;
                tile.CreateDate = DateTime.UtcNow;
                TileReferences.Add(tile, id);
                return existing == null
                    ? connection.Insert(tile) > 0
                    : connection.Update(tile) > 0;
            }
        }

        internal static MapTile? FindTile(SQLiteConnection connection, int zoom, int x, int tmsY)
        {
            lock (DatabaseSync) return LookupTile(connection, zoom, x, tmsY);
        }

        internal static MapTile? FindTileInfo(SQLiteConnection connection, int zoom, int x, int tmsY)
        {
            lock (DatabaseSync) return LookupTileInfo(connection, zoom, x, tmsY);
        }

        internal static bool HasFreshTile(
            SQLiteConnection connection, int zoom, int x, int tmsY, DateTime freshAfterUtc)
        {
            lock (DatabaseSync)
            {
                MapTile? tile = LookupTileInfo(connection, zoom, x, tmsY);
                return tile != null && tile.CreateDate > freshAfterUtc;
            }
        }

        internal static bool HasFreshTileReference(
            SQLiteConnection connection, int zoom, int x, int tmsY, DateTime freshAfterUtc, int id)
        {
            lock (DatabaseSync)
            {
                MapTile? tile = LookupTileInfo(connection, zoom, x, tmsY);
                return tile != null && tile.CreateDate > freshAfterUtc &&
                    TileReferences.Parse(tile.Reference).Contains(id);
            }
        }

        internal static int RunMaintenance(
            SQLiteConnection connection, out int emptyRemoved, out int duplicatesRemoved)
        {
            int emptyCount = 0;
            int duplicateCount = 0;
            lock (DatabaseSync)
            {
                connection.RunInTransaction(() =>
                {
                    emptyCount = connection.Execute("DELETE FROM tiles WHERE tile_data IS NULL OR length(tile_data) = 0");
                    List<MapTile> duplicates = connection.Query<MapTile>(
                        "SELECT " + TileInfoColumns + " FROM tiles WHERE EXISTS (" +
                        "SELECT 1 FROM tiles AS other WHERE other.zoom_level = tiles.zoom_level " +
                        "AND other.tile_column = tiles.tile_column AND other.tile_row = tiles.tile_row " +
                        "AND other.id <> tiles.id) ORDER BY zoom_level, tile_column, tile_row, id");

                    int first = 0;
                    while (first < duplicates.Count)
                    {
                        int last = first;
                        while (last + 1 < duplicates.Count &&
                            duplicates[last + 1].ZoomLevel == duplicates[first].ZoomLevel &&
                            duplicates[last + 1].TileColumn == duplicates[first].TileColumn &&
                            duplicates[last + 1].TileRow == duplicates[first].TileRow)
                            last++;

                        MapTile keep = duplicates[last];
                        bool changed = false;
                        for (int i = first; i < last; i++)
                        {
                            foreach (int id in TileReferences.Parse(duplicates[i].Reference))
                                changed |= TileReferences.Add(keep, id);
                            connection.Execute("DELETE FROM tiles WHERE id = ?", duplicates[i].Id);
                            duplicateCount++;
                        }

                        if (changed)
                            connection.Execute("UPDATE tiles SET reference = ? WHERE id = ?", keep.Reference, keep.Id);
                        first = last + 1;
                    }
                });
            }

            emptyRemoved = emptyCount;
            duplicatesRemoved = duplicateCount;
            return emptyRemoved + duplicatesRemoved;
        }

        internal static int RemoveTilesOutsideZoom(string databasePath, int zoom)
        {
            if (!File.Exists(databasePath))
                return 0;

            SQLiteConnection? connection = GetOpenConnection(databasePath);
            bool ownsConnection = false;
            try
            {
                if (connection == null)
                {
                    connection = new SQLiteConnection(databasePath,
                        SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex, true);
                    ownsConnection = true;
                }

                lock (DatabaseSync)
                    return connection.Execute("DELETE FROM tiles WHERE zoom_level <> ?", zoom);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Unable to remove out-of-zoom tiles from '{Database}'", Path.GetFileName(databasePath));
                return 0;
            }
            finally
            {
                if (ownsConnection)
                    connection?.Dispose();
            }
        }

        internal static int PurgeExpiredTiles(string databasePath, TimeSpan maxAge)
        {
            if (!File.Exists(databasePath)) return 0;
            SQLiteConnection? connection = GetOpenConnection(databasePath);
            bool ownsConnection = false;
            try
            {
                if (connection == null)
                {
                    connection = new SQLiteConnection(databasePath,
                        SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex, true);
                    ownsConnection = true;
                }
                lock (DatabaseSync)
                    return connection.Execute("DELETE FROM tiles WHERE createDate <= ?", GetFreshnessCutoffUtc(maxAge));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Unable to purge expired tiles from '{Database}'", databasePath);
                return 0;
            }
            finally
            {
                if (ownsConnection) connection?.Dispose();
            }
        }

        internal static int PurgeOldTiles(SQLiteConnection connection, TimeSpan maxAge)
        {
            lock (DatabaseSync)
            {
                return connection.Execute(
                    "DELETE FROM tiles WHERE createDate <= ? AND (reference IS NULL OR reference = '')",
                    GetFreshnessCutoffUtc(maxAge));
            }
        }

        internal static async Task<int> RefreshTilesAsync(
            string databasePath,
            TimeSpan maxAge,
            TileImageFormat format,
            Func<int, int, int, CancellationToken, Task<HttpRequestMessage>> requestFactory)
        {
            SQLiteConnection? connection = GetOpenConnection(databasePath);
            bool ownsConnection = false;
            try
            {
                if (connection == null && File.Exists(databasePath))
                {
                    connection = new SQLiteConnection(databasePath,
                        SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex, true);
                    ownsConnection = true;
                }
                if (connection == null) return 0;

                List<MapTile> stale;
                lock (DatabaseSync)
                {
                    stale = connection.Query<MapTile>(
                        "SELECT id, zoom_level, tile_column, tile_row FROM tiles WHERE createDate <= ?",
                        GetFreshnessCutoffUtc(maxAge));
                }

                int refreshed = 0;
                foreach (MapTile tile in stale)
                {
                    int y = OsmToTms(tile.ZoomLevel, tile.TileRow);
                    byte[]? data = await DownloadImageAsync(
                        token => requestFactory(tile.ZoomLevel, tile.TileColumn, y, token), format)
                        .ConfigureAwait(false);
                    if (data == null) continue;

                    lock (DatabaseSync)
                    {
                        refreshed += connection.Execute(
                            "UPDATE tiles SET tile_data = ?, createDate = ? WHERE id = ?",
                            data, DateTime.UtcNow, tile.Id);
                    }
                }

                return refreshed;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileDownloadServices - RefreshTilesAsync()");
                return 0;
            }
            finally
            {
                if (ownsConnection) connection?.Dispose();
            }
        }

        internal static int WriteTile(SQLiteConnection connection, MapTile tile)
        {
            if (tile.TileData == null || !IsValidImage(tile.TileData, TileImageFormat.Any))
                return 0;

            try
            {
                lock (DatabaseSync)
                {
                    return tile.Id == 0 ? connection.Insert(tile) : connection.Update(tile);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileDownloadServices - WriteTile()");
                return 0;
            }
        }

        internal static int ImportTilesFrom(string sourcePath, SQLiteConnection target)
        {
            const int batchSize = ImportBatchSize;
            int imported = 0;
            using var source = new SQLiteConnection(sourcePath,
                SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex, true);
            int total = source.Table<MapTile>().Count();
            Log.Debug("Tile import from '{File}': {Count} records", Path.GetFileName(sourcePath), total);

            var batch = new List<MapTile>(batchSize);
            foreach (MapTile tile in source.Table<MapTile>())
            {
                batch.Add(tile);
                if (batch.Count < batchSize) continue;
                imported += ImportBatch(target, batch);
                batch.Clear();
            }

            imported += ImportBatch(target, batch);
            return imported;
        }

        private static int ImportBatch(SQLiteConnection target, List<MapTile> batch)
        {
            if (batch.Count == 0) return 0;
            int imported = 0;
            lock (DatabaseSync)
            {
                target.RunInTransaction(() =>
                {
                    foreach (MapTile incoming in batch)
                    {
                        try
                        {
                            if (!IsValidImage(incoming.TileData, TileImageFormat.Any))
                                continue;
                            MapTile? current = LookupTile(target, incoming.ZoomLevel,
                                incoming.TileColumn, incoming.TileRow);
                            if (current != null && current.CreateDate >= incoming.CreateDate)
                                continue;

                            incoming.Id = current?.Id ?? 0;
                            incoming.Reference = current?.Reference ?? string.Empty;
                            incoming.CreateDate = DateTime.UtcNow;
                            imported += incoming.Id == 0
                                ? target.Insert(incoming)
                                : target.Update(incoming);
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "Failed to import tile {Zoom}/{X}/{Y}",
                                incoming.ZoomLevel, incoming.TileColumn, incoming.TileRow);
                        }
                    }
                });
            }
            return imported;
        }

        internal static int CountTilesInRoute(GpxClass gpx, int minZoom, int maxZoom)
        {
            int total = 0;
            for (int zoom = minZoom; zoom <= maxZoom; zoom++)
            {
                AwesomeTiles.TileRange? range = GPXUtils.GPXUtils.GetTileRange(zoom, gpx);
                if (range == null) continue;
                foreach (AwesomeTiles.Tile _ in range)
                    total++;
            }
            return total;
        }

        internal static int ExportTiles(
            GpxClass gpx, SQLiteConnection source, SQLiteConnection target, Action<bool>? tileProcessed = null)
        {
            int exported = 0;
            int skipped = 0;
            lock (DatabaseSync)
            {
                target.RunInTransaction(() =>
                {
                    for (int zoom = Fragment_Preferences.MinZoom; zoom <= Fragment_Preferences.MaxZoom; zoom++)
                    {
                        AwesomeTiles.TileRange? range = GPXUtils.GPXUtils.GetTileRange(zoom, gpx);
                        if (range == null) continue;
                        foreach (AwesomeTiles.Tile tile in range)
                        {
                            bool missing = true;
                            try
                            {
                                MapTile? cached = LookupTile(source, zoom, tile.X, OsmToTms(zoom, tile.Y));
                                if (cached == null)
                                {
                                    skipped++;
                                }
                                else
                                {
                                    cached.Id = 0;
                                    cached.Reference = string.Empty;
                                    target.Insert(cached);
                                    exported++;
                                    missing = false;
                                }
                            }
                            catch (Exception ex)
                            {
                                skipped++;
                                Log.Error(ex, "Failed to export tile {Zoom}/{X}/{Y}", zoom, tile.X, tile.Y);
                            }

                            try { tileProcessed?.Invoke(missing); }
                            catch (Exception ex) { Log.Debug(ex, "Unable to report map export progress"); }
                        }
                    }
                });
            }

            Log.Information("Exported {Exported} map tiles; skipped {Skipped}", exported, skipped);
            return skipped;
        }

        internal static bool BackupDatabases(string sourceFolder, string destinationFolder)
        {
            try
            {
                Directory.CreateDirectory(destinationFolder);
                lock (DatabaseSync)
                {
                    SQLiteConnection? active = PersistentTileCache.SqlConn;
                    string? activePath = active?.DatabasePath;

                    if (Directory.Exists(sourceFolder))
                    {
                        foreach (string path in Directory.GetFiles(sourceFolder, "*" + MbTilesFileExtension))
                        {
                            if (activePath != null &&
                                string.Equals(Path.GetFullPath(path), Path.GetFullPath(activePath),
                                    StringComparison.OrdinalIgnoreCase))
                                continue;

                            string destination = Path.Combine(destinationFolder, Path.GetFileName(path));
                            try
                            {
                                using var source = new SQLiteConnection(path,
                                    SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex, true);
                                source.Backup(destination);
                            }
                            catch (Exception ex)
                            {
                                Log.Warning(ex, "SQLite backup failed for '{Database}', copying the database file",
                                    Path.GetFileName(path));
                                File.Copy(path, destination, true);
                            }
                        }
                    }

                    if (active != null && activePath != null)
                        active.Backup(Path.Combine(destinationFolder, Path.GetFileName(activePath)));
                }

                Log.Information("Backed up all MBTiles databases");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileDownloadServices - BackupDatabases()");
                return false;
            }
        }

        internal static bool RestoreDatabases(
            IEnumerable<string> backupFiles,
            string destinationFolder,
            bool overwrite,
            SQLiteConnection? activeConnection,
            Dictionary<int, int>? mergedGpxIds,
            Action<double, string?>? progress = null)
        {
            string[] files = backupFiles.ToArray();
            if (files.Length == 0) return true;

            try
            {
                Directory.CreateDirectory(destinationFolder);
                lock (DatabaseSync)
                {
                    for (int i = 0; i < files.Length; i++)
                    {
                        string source = files[i];
                        string fileName = Path.GetFileName(source);
                        string target = Path.Combine(destinationFolder, fileName);
                        progress?.Invoke(100.0 * i / files.Length, fileName);

                        if (overwrite || !File.Exists(target))
                        {
                            ReplaceDatabaseFile(source, target);
                            if (mergedGpxIds != null)
                                RemapTileReferences(target, mergedGpxIds);
                        }
                        else
                        {
                            MergeTilesFromBackup(source, target, activeConnection, mergedGpxIds,
                                (processed, total) => progress?.Invoke(
                                    100.0 * i / files.Length +
                                    100.0 / files.Length * processed / Math.Max(total, 1)));
                        }
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TileDownloadServices - RestoreDatabases()");
                return false;
            }
        }

        private static void ReplaceDatabaseFile(string source, string destination)
        {
            string partial = destination + ".restoring";
            File.Copy(source, partial, true);
            foreach (string suffix in new[] { "-journal", "-wal", "-shm" })
                File.Delete(destination + suffix);
            File.Move(partial, destination, true);
        }

        internal static void MergeTilesFromBackup(
            string backupFile,
            string targetFile,
            SQLiteConnection? activeConnection,
            Dictionary<int, int>? mergedGpxIds,
            Action<int, int>? progress = null)
        {
            using SQLiteConnection source = new(backupFile,
                SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex, true);
            source.CreateTable<MapTile>();

            bool targetIsActive = activeConnection != null &&
                string.Equals(Path.GetFullPath(activeConnection.DatabasePath),
                    Path.GetFullPath(targetFile), StringComparison.OrdinalIgnoreCase);
            using SQLiteConnection? ownTarget = targetIsActive ? null :
                new SQLiteConnection(targetFile, SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex, true);
            SQLiteConnection target = ownTarget ?? activeConnection!;

            int total = source.Table<MapTile>().Count();
            if (total == 0) return;

            var batch = new List<MapTile>(ImportBatchSize);
            int processed = 0;
            int written = 0;
            foreach (MapTile tile in source.Table<MapTile>())
            {
                batch.Add(tile);
                if (batch.Count < ImportBatchSize) continue;
                written += WriteRestoredTiles(target, batch, mergedGpxIds);
                processed += batch.Count;
                batch.Clear();
                progress?.Invoke(processed, total);
            }

            if (batch.Count > 0)
            {
                written += WriteRestoredTiles(target, batch, mergedGpxIds);
                processed += batch.Count;
                progress?.Invoke(processed, total);
            }

            Log.Information("Merged {Written} of {Total} tiles into '{File}'",
                written, total, Path.GetFileName(targetFile));
        }

        private static int WriteRestoredTiles(
            SQLiteConnection target, List<MapTile> tiles, Dictionary<int, int>? mergedGpxIds)
        {
            int written = 0;
            lock (DatabaseSync)
            {
                target.RunInTransaction(() =>
                {
                    foreach (MapTile incoming in tiles)
                    {
                        List<int> backupReferences = MapReferences(incoming.Reference, mergedGpxIds);
                        MapTile? existing = LookupTile(target, incoming.ZoomLevel,
                            incoming.TileColumn, incoming.TileRow);
                        if (existing != null && existing.CreateDate >= incoming.CreateDate)
                        {
                            if (AddReferences(existing, backupReferences))
                                target.Update(existing);
                            continue;
                        }

                        incoming.Id = existing?.Id ?? 0;
                        incoming.Reference = existing?.Reference ?? string.Empty;
                        AddReferences(incoming, backupReferences);
                        written += incoming.Id == 0 ? target.Insert(incoming) : target.Update(incoming);
                    }
                });
            }
            return written;
        }

        private static List<int> MapReferences(string? reference, Dictionary<int, int>? mergedGpxIds)
        {
            var mapped = new List<int>();
            foreach (int id in TileReferences.Parse(reference))
            {
                int newId;
                if (id == PoiReferenceId || mergedGpxIds == null)
                    newId = id;
                else if (!mergedGpxIds.TryGetValue(id, out newId))
                    continue;

                if (!mapped.Contains(newId))
                    mapped.Add(newId);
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

        private static void RemapTileReferences(string databaseFile, Dictionary<int, int> mergedGpxIds)
        {
            using var connection = new SQLiteConnection(databaseFile,
                SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex, true);
            List<MapTile> referenced = connection.Query<MapTile>(
                "SELECT id, reference FROM tiles WHERE reference IS NOT NULL AND reference <> ''");
            connection.RunInTransaction(() =>
            {
                foreach (MapTile tile in referenced)
                {
                    List<int> mapped = MapReferences(tile.Reference, mergedGpxIds);
                    connection.Execute("UPDATE tiles SET reference = ? WHERE id = ?",
                        mapped.Count == 0 ? string.Empty : TileReferences.Serialize(mapped), tile.Id);
                }
            });
            Log.Debug("Remapped references on {Count} tiles in '{File}'",
                referenced.Count, Path.GetFileName(databaseFile));
        }

        internal static void ReleaseRouteReferences(
            int id,
            boundsType routeBounds,
            IReadOnlyDictionary<string, int> specialDatabaseZooms)
        {
            boundsType bounds = ExpandRouteTileBounds(routeBounds);
            string folder = Fragment_Preferences.MapFolder;
            if (!Directory.Exists(folder)) return;

            foreach (string databasePath in Directory.GetFiles(folder, "*" + MbTilesFileExtension))
            {
                int[] zooms = specialDatabaseZooms.TryGetValue(Path.GetFileName(databasePath), out int specialZoom)
                    ? new[] { specialZoom }
                    : Enumerable.Range(Fragment_Preferences.MinZoom,
                        Fragment_Preferences.MaxZoom - Fragment_Preferences.MinZoom + 1).ToArray();

                SQLiteConnection? connection = GetOpenConnection(databasePath);
                bool ownsConnection = false;
                try
                {
                    if (connection == null)
                    {
                        connection = new SQLiteConnection(databasePath,
                            SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex, true);
                        ownsConnection = true;
                    }

                    foreach (int zoom in zooms)
                    {
                        AwesomeTiles.TileRange? range = GPXUtils.GPXUtils.GetTileRange(zoom, bounds);
                        if (range == null) continue;
                        foreach (AwesomeTiles.Tile tile in range)
                            RemoveReference(connection, zoom, tile.X, OsmToTms(zoom, tile.Y), id);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Unable to release route {Id} references from '{Database}'",
                        id, Path.GetFileName(databasePath));
                }
                finally
                {
                    if (ownsConnection) connection?.Dispose();
                }
            }
        }

        internal static boundsType ExpandRouteTileBounds(boundsType bounds)
        {
            const double bufferMeters = 3000 + 1730;
            const double metersPerDegreeLatitude = 111320;
            const double maxMercatorLatitude = 85.05112878;

            double minLatitude = Math.Max(-maxMercatorLatitude,
                (double)bounds.minlat - bufferMeters / metersPerDegreeLatitude);
            double maxLatitude = Math.Min(maxMercatorLatitude,
                (double)bounds.maxlat + bufferMeters / metersPerDegreeLatitude);
            double limitingLatitude = Math.Max(Math.Abs(minLatitude), Math.Abs(maxLatitude));
            double longitudeScale = Math.Max(0.01, Math.Cos(limitingLatitude * Math.PI / 180));
            double longitudeBuffer = (bufferMeters / metersPerDegreeLatitude) / longitudeScale;

            return new boundsType
            {
                minlat = (decimal)minLatitude,
                maxlat = (decimal)maxLatitude,
                minlon = (decimal)Math.Max(-180, (double)bounds.minlon - longitudeBuffer),
                maxlon = (decimal)Math.Min(180, (double)bounds.maxlon + longitudeBuffer)
            };
        }

        /// <summary>Extracts independent route and track segments for corridor-based tile planning.</summary>
        internal static List<List<(double Latitude, double Longitude, double? Elevation)>> GetRouteSegments(GpxClass gpx)
        {
            var segments = new List<List<(double Latitude, double Longitude, double? Elevation)>>();

            void AddSegment(IEnumerable<wptType> points)
            {
                var current = new List<(double Latitude, double Longitude, double? Elevation)>();
                void Finish()
                {
                    if (current.Count >= 2) segments.Add(current);
                    current = new List<(double Latitude, double Longitude, double? Elevation)>();
                }

                foreach (wptType point in points)
                {
                    double latitude = (double)point.lat;
                    double longitude = (double)point.lon;
                    if (!double.IsFinite(latitude) || !double.IsFinite(longitude) ||
                        latitude < -90 || latitude > 90 || longitude < -180 || longitude > 180)
                    {
                        Finish();
                        continue;
                    }

                    current.Add((latitude, longitude, point.eleSpecified ? (double?)point.ele : null));
                }

                Finish();
            }

            foreach (rteType route in gpx.Routes)
                AddSegment(route.rtept);

            foreach (trkType track in gpx.Tracks)
                foreach (trksegType segment in track.trkseg)
                    AddSegment(segment.trkpt);

            return segments;
        }

        /// <summary>Builds a deterministic tile plan for the 3 km corridor around the supplied GPX segments.</summary>
        internal static TileDownloadPlan PlanCorridorTiles(
            int zoom,
            IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> segments)
        {
            var coordinates = GetCorridorTileCoordinates(
                segments, zoom, TileCache.ThreeDCorridorRadiusMeters)
                .OrderBy(tile => tile.Y)
                .ThenBy(tile => tile.X)
                .ToList();
            return new TileDownloadPlan(zoom, coordinates);
        }

        internal static HashSet<(int X, int Y)> GetCorridorTileCoordinates(
            IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> segments,
            int zoom, double radiusMeters)
        {
            var result = new HashSet<(int X, int Y)>();
            if (zoom < Fragment_Preferences.MinZoom || zoom > Fragment_Preferences.MaxZoom ||
                segments.Count == 0 || radiusMeters < 0)
                return result;

            const double worldSize = 40075016.68557849;
            int tileCount = 1 << zoom;
            double tileSize = worldSize / tileCount;
            double halfWorld = worldSize / 2;

            foreach (var segment in segments)
            {
                for (int i = 1; i < segment.Count; i++)
                {
                    var start = segment[i - 1];
                    var end = segment[i];
                    var (startX, startY) = SphericalMercator.FromLonLat(start.Longitude, start.Latitude);
                    var (endX, endY) = SphericalMercator.FromLonLat(end.Longitude, end.Latitude);
                    double maximumLatitude = Math.Max(Math.Abs(start.Latitude), Math.Abs(end.Latitude));
                    double cosine = Math.Cos(maximumLatitude * Math.PI / 180);
                    if (!double.IsFinite(cosine) || cosine <= 0) continue;
                    double projectedRadius = radiusMeters / cosine;

                    int minTileX = Math.Clamp((int)Math.Floor((Math.Min(startX, endX) - projectedRadius + halfWorld) / tileSize), 0, tileCount - 1);
                    int maxTileX = Math.Clamp((int)Math.Floor((Math.Max(startX, endX) + projectedRadius + halfWorld) / tileSize), 0, tileCount - 1);
                    int minTileY = Math.Clamp((int)Math.Floor((halfWorld - Math.Max(startY, endY) - projectedRadius) / tileSize), 0, tileCount - 1);
                    int maxTileY = Math.Clamp((int)Math.Floor((halfWorld - Math.Min(startY, endY) + projectedRadius) / tileSize), 0, tileCount - 1);

                    for (int y = minTileY; y <= maxTileY; y++)
                    {
                        double tileMaxY = halfWorld - y * tileSize;
                        double tileMinY = tileMaxY - tileSize;
                        for (int x = minTileX; x <= maxTileX; x++)
                        {
                            double tileMinX = x * tileSize - halfWorld;
                            double tileMaxX = tileMinX + tileSize;
                            if (SegmentWithinDistanceOfRectangle(startX, startY, endX, endY,
                                tileMinX, tileMinY, tileMaxX, tileMaxY, projectedRadius))
                                result.Add((x, y));
                        }
                    }
                }
            }

            return result;
        }

        private static bool SegmentWithinDistanceOfRectangle(
            double x0, double y0, double x1, double y1,
            double minX, double minY, double maxX, double maxY, double radius)
        {
            double dx = x1 - x0;
            double dy = y1 - y0;
            double tMin = 0;
            double tMax = 1;

            bool Clip(double p, double q)
            {
                if (Math.Abs(p) < 1e-12) return q >= 0;
                double ratio = q / p;
                if (p < 0)
                {
                    if (ratio > tMax) return false;
                    if (ratio > tMin) tMin = ratio;
                }
                else
                {
                    if (ratio < tMin) return false;
                    if (ratio < tMax) tMax = ratio;
                }
                return true;
            }

            if (Clip(-dx, x0 - minX) && Clip(dx, maxX - x0) &&
                Clip(-dy, y0 - minY) && Clip(dy, maxY - y0))
                return true;

            double radiusSquared = radius * radius;
            if (PointRectangleDistanceSquared(x0, y0, minX, minY, maxX, maxY) <= radiusSquared ||
                PointRectangleDistanceSquared(x1, y1, minX, minY, maxX, maxY) <= radiusSquared)
                return true;

            return PointSegmentDistanceSquared(minX, minY, x0, y0, x1, y1) <= radiusSquared ||
                PointSegmentDistanceSquared(minX, maxY, x0, y0, x1, y1) <= radiusSquared ||
                PointSegmentDistanceSquared(maxX, minY, x0, y0, x1, y1) <= radiusSquared ||
                PointSegmentDistanceSquared(maxX, maxY, x0, y0, x1, y1) <= radiusSquared;
        }

        private static double PointRectangleDistanceSquared(
            double x, double y, double minX, double minY, double maxX, double maxY)
        {
            double dx = x < minX ? minX - x : x > maxX ? x - maxX : 0;
            double dy = y < minY ? minY - y : y > maxY ? y - maxY : 0;
            return dx * dx + dy * dy;
        }

        private static double PointSegmentDistanceSquared(
            double x, double y, double x0, double y0, double x1, double y1)
        {
            double dx = x1 - x0;
            double dy = y1 - y0;
            double lengthSquared = dx * dx + dy * dy;
            double t = lengthSquared > 0
                ? Math.Clamp(((x - x0) * dx + (y - y0) * dy) / lengthSquared, 0, 1)
                : 0;
            double offsetX = x - (x0 + t * dx);
            double offsetY = y - (y0 + t * dy);
            return offsetX * offsetX + offsetY * offsetY;
        }

        /// <summary>Persistent cache adapter used by Mapsui; all data access is implemented here.</summary>
        internal sealed class PersistentTileCache : IPersistentCache<byte[]>, IDisposable
        {
            private static readonly object ActiveSync = new();
            private static readonly List<PersistentTileCache> OpenCaches = new();
            private static volatile SQLiteConnection? _sqlConnection;
            private SQLiteConnection? _connection;

            internal PersistentTileCache(string filename, string format)
            {
                _connection = OpenOrCreateDatabase(filename, format);
                lock (ActiveSync)
                {
                    foreach (PersistentTileCache previous in OpenCaches.ToArray())
                        previous.Dispose();
                    if (_connection != null)
                        OpenCaches.Add(this);
                    _sqlConnection = _connection;
                }
            }

            internal static IReadOnlyList<PersistentTileCache> OpenConnections
            {
                get { lock (ActiveSync) return OpenCaches.ToArray(); }
            }

            internal static SQLiteConnection? SqlConn => _sqlConnection;
            internal bool IsOpen => _connection != null;

            public void Add(TileIndex index, byte[] tile)
            {
                SQLiteConnection? connection = _connection;
                if (connection == null || !IsValidImage(tile, TileImageFormat.Any)) return;
                try
                {
                    lock (DatabaseSync)
                    {
                        MapTile? existing = LookupTile(connection, index.Level, index.Col,
                            OsmToTms(index.Level, index.Row));
                        MapTile row = existing ?? new MapTile
                        {
                            ZoomLevel = index.Level,
                            TileColumn = index.Col,
                            TileRow = OsmToTms(index.Level, index.Row),
                            Reference = string.Empty
                        };
                        row.TileData = tile;
                        row.CreateDate = DateTime.UtcNow;
                        if (existing == null) connection.Insert(row);
                        else connection.Update(row);
                    }
                }
                catch (Exception ex) { Log.Error(ex, "TileDownloadServices - Persistent cache Add()"); }
            }

            public byte[]? Find(TileIndex index)
            {
                SQLiteConnection? connection = _connection;
                if (connection == null) return null;
                try
                {
                    lock (DatabaseSync)
                    {
                        MapTile? tile = LookupTile(connection, index.Level, index.Col,
                            OsmToTms(index.Level, index.Row));
                        if (tile == null || tile.TileData is not { Length: > 0 } ||
                            !IsValidImage(tile.TileData, TileImageFormat.Any)) return null;
                        if (string.IsNullOrEmpty(tile.Reference) &&
                            tile.CreateDate <= GetFreshnessCutoffUtc(TimeSpan.FromDays(Fragment_Preferences.OfflineMaxAge)))
                            return null;
                        return tile.TileData;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "TileDownloadServices - Persistent cache Find()");
                    return null;
                }
            }

            public void Remove(TileIndex index)
            {
                // Stale unreferenced tiles are cache misses and are overwritten by Add().
            }

            public void Dispose()
            {
                SQLiteConnection? connection = Interlocked.Exchange(ref _connection, null);
                if (connection == null) return;

                try
                {
                    lock (DatabaseSync)
                    {
                        connection.Close();
                        connection.Dispose();
                    }
                }
                catch (Exception ex) { Log.Error(ex, "TileDownloadServices - Persistent cache Dispose()"); }

                lock (ActiveSync)
                {
                    OpenCaches.Remove(this);
                    if (ReferenceEquals(_sqlConnection, connection))
                        _sqlConnection = null;
                }
            }

            internal static bool TryRunMaintenance(out int emptyRemoved, out int duplicatesRemoved)
            {
                emptyRemoved = 0;
                duplicatesRemoved = 0;
                SQLiteConnection? connection = SqlConn;
                if (connection == null) return false;
                RunMaintenance(connection, out emptyRemoved, out duplicatesRemoved);
                return true;
            }

            internal static MapTile? FindTile(int zoom, int x, int tmsY)
            {
                SQLiteConnection? connection = SqlConn;
                return connection == null ? null : TileDownloadServices.FindTile(connection, zoom, x, tmsY);
            }

            internal static MapTile? FindTileInfo(int zoom, int x, int tmsY)
            {
                SQLiteConnection? connection = SqlConn;
                return connection == null ? null : TileDownloadServices.FindTileInfo(connection, zoom, x, tmsY);
            }

            internal static bool HasFreshTile(int zoom, int x, int tmsY, DateTime freshAfterUtc)
            {
                SQLiteConnection? connection = SqlConn;
                return connection != null && TileDownloadServices.HasFreshTile(
                    connection, zoom, x, tmsY, freshAfterUtc);
            }

            internal static bool HasFreshTileReference(
                int zoom, int x, int tmsY, DateTime freshAfterUtc, int id)
            {
                SQLiteConnection? connection = SqlConn;
                return connection != null && TileDownloadServices.HasFreshTileReference(
                    connection, zoom, x, tmsY, freshAfterUtc, id);
            }

            internal static bool AddReference(int zoom, int x, int tmsY, int id)
            {
                SQLiteConnection? connection = SqlConn;
                return connection != null && TileDownloadServices.AddReference(connection, zoom, x, tmsY, id);
            }

            internal static bool SaveDownloadedTile(int zoom, int x, int tmsY, byte[] data, int id)
            {
                SQLiteConnection? connection = SqlConn;
                return connection != null && TileDownloadServices.SaveDownloadedTile(
                    connection, zoom, x, tmsY, data, id);
            }

            internal static bool RemoveReference(int zoom, int x, int tmsY, int id)
            {
                SQLiteConnection? connection = SqlConn;
                return connection != null && TileDownloadServices.RemoveReference(
                    connection, zoom, x, tmsY, id);
            }

            internal static MapTile? LookupTile(SQLiteConnection connection, int zoom, int x, int tmsY)
            {
                return TileDownloadServices.FindTile(connection, zoom, x, tmsY);
            }
        }
    }
}