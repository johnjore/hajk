using BruTile.Predefined;
using Dasync.Collections;
using hajk.Models;
using hajk.Progressbar;
using Mapsui.Tiling.Layers;
using Serilog;
using SharpGPX;
using SharpGPX.GPX1_1;
using SQLite;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using static hajk.TileCache;

namespace hajk
{
    /// <summary>Creates the request that downloads a tile. A request can only be sent once, so it is created again for every attempt.</summary>
    /// <param name="zoom">The zoom level.</param>
    /// <param name="x">The column.</param>
    /// <param name="y">The OSM (XYZ) row, not the TMS row.</param>
    internal delegate Task<HttpRequestMessage> TileRequestFactory(int zoom, int x, int y);

    internal static class DownloadRasterImageMap
    {
        /// <summary>Reference stored on the tiles downloaded for a POI. No GPX has this id, so deleting a GPX never removes them, and they are not purged as stale.</summary>
        internal const int PoiReferenceId = 999999;

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> RefusedHosts = new();

        private const int MaxDownloadAttempts = 3;
        private const int RetryDelayMilliseconds = 1000;
        private const string ExportTileFormat = "png";

        //One shared instance: creating a HttpClient per request exhausts sockets
        private static readonly HttpClient SharedHttpClient = CreateHttpClient();

        private enum DownloadOutcome
        {
            Success,
            Retryable,
            Permanent,
        }

        /// <summary>A satellite imagery provider that is ready to be used, for downloading offline maps and for showing on the map.</summary>
        private sealed record SatelliteProvider(TileServerLookup Server, TileRequestFactory CreateRequest);

        /// <summary>Where the tiles of a download are saved, and how they are downloaded.</summary>
        /// <param name="Database">The database that the tiles are saved in. It holds the tiles of one provider only.</param>
        /// <param name="CreateRequest">Creates the request for a tile.</param>
        /// <param name="MaxZoom">The highest zoom level that is downloaded.</param>
        /// <param name="Step">The step of the progress view that shows this download.</param>
        /// <param name="FailedResourceId">The string resource with the message about the tiles that failed. It has the number of tiles as {0}.</param>
        /// <param name="IsValidTile">Checks the downloaded data before it is saved.</param>
        private sealed record TileDownloadTarget(SQLiteConnection Database, TileRequestFactory CreateRequest, int MaxZoom, DownloadStep Step, int FailedResourceId, Func<byte[], bool> IsValidTile);

        /// <summary>
        /// Downloads all missing/stale tiles of the map source selected in the preferences along the route or track (of the bounds if there
        /// is none), and adds the id to the reference of every tile.
        /// </summary>
        /// <returns><c>true</c> if the map is complete. <c>false</c> if the tile source can't be used for downloading (the user is told why),
        /// the database is not open, tiles could not be downloaded, or the user cancelled.</returns>
        public static Task<bool> DownloadMapAsync(boundsType bounds, GpxClass? route, int id, OfflineMapProgress progress)
        {
            return progress.RunAsync(DownloadStep.Navigation, async () =>
            {
                string? urlTemplate = await GetBulkDownloadUrlTemplateAsync();
                if (urlTemplate == null)
                {
                    return false;
                }

                //Nothing can be saved without the database, so don't download anything. The tiles are saved in this database even if the
                //tile source is changed meanwhile, as they must not end up in the database of another provider
                SQLiteConnection? database = MbTileCache.SqlConn;
                if (database == null)
                {
                    Log.Error("DownloadRasterImageMap - The tile cache database is not open, the map for {Id} is not downloaded", id);
                    Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.map_tile_db_not_open_download));
                    return false;
                }

                return await DownloadMapTilesAsync(new TileDownloadTarget(database, CreateGetRequestFactory(urlTemplate), Fragment_Preferences.MaxZoom,
                    DownloadStep.Navigation, Resource.String.failed_to_download_map_tiles, TileImage.IsImage), TilesToDownload(bounds, route), id, progress);
            });
        }

        /// <summary>
        /// Downloads the tiles of an offline map along the route or track: the map tiles and the satellite tiles, at the same time. The map tiles are skipped if
        /// OpenStreetMap is the map source, as it does not allow bulk downloads (<see cref="ReportSkippedMapTiles"/> tells the user).
        /// </summary>
        /// <param name="route">The route or track that the satellite tiles follow. Null (a POI): the tiles are those of the bounds.</param>
        /// <param name="afterMapDownload">Run when the map tiles are done, while the satellite tiles may still be downloading. Not run if the user cancelled.</param>
        /// <returns><c>true</c> if all the tiles that are downloaded are complete. <c>false</c> if the user cancelled.</returns>
        public static async Task<bool> DownloadOfflineMapAsync(boundsType bounds, GpxClass? route, int id, OfflineMapProgress progress, Func<Task>? afterMapDownload = null)
        {
            if (progress.IsCancelled)
            {
                return false;
            }

            Task<bool> mapDownload = DownloadMapUnlessSkippedAsync(bounds, route, id, progress);
            Task<bool> satelliteDownload = DownloadSatelliteMapAsync(bounds, route, id, progress);
            Task followUp = RunAfterMapDownloadAsync(mapDownload, progress, afterMapDownload);
            bool[] downloaded = await Task.WhenAll(mapDownload, satelliteDownload);
            await followUp;

            return downloaded.All(complete => complete);
        }

        private static async Task RunAfterMapDownloadAsync(Task<bool> mapDownload, OfflineMapProgress progress, Func<Task>? action)
        {
            await mapDownload;

            if (action != null && !progress.IsCancelled)
            {
                await action();
            }
        }

        private static Task<bool> DownloadMapUnlessSkippedAsync(boundsType bounds, GpxClass? route, int id, OfflineMapProgress progress)
        {
            if (IsOpenStreetMapSelected())
            {
                progress.End(DownloadStep.Navigation, StepOutcome.Skipped);
                return Task.FromResult(true);
            }

            return DownloadMapAsync(bounds, route, id, progress);
        }

        /// <summary>
        /// Checks that the map source and the satellite imagery provider selected in the preferences can be used for downloading, before a
        /// series of downloads. The user is told once why not, instead of for every route. That OpenStreetMap does not allow bulk
        /// downloads only skips the map tiles, it does not stop the downloads.
        /// </summary>
        /// <returns><c>false</c> if nothing should be downloaded.</returns>
        public static async Task<bool> CanDownloadOfflineMapAsync()
        {
            if (!ReportSkippedMapTiles() && await GetBulkDownloadUrlTemplateAsync() == null)
            {
                return false;
            }

            return await PrepareSatelliteProviderAsync() != null;
        }

        /// <summary>
        /// Downloads all missing/stale tiles of the satellite imagery provider selected in the preferences along the route or track (of the
        /// bounds if there is none), and adds the id to the reference of every tile. The tiles are saved in the database of that provider.
        /// </summary>
        /// <returns><c>true</c> if the satellite map is complete. <c>false</c> if the provider can't be used for downloading (the user is told why),
        /// the database can't be opened, tiles could not be downloaded, or the user cancelled.</returns>
        public static Task<bool> DownloadSatelliteMapAsync(boundsType bounds, GpxClass? route, int id, OfflineMapProgress progress)
        {
            return progress.RunAsync(DownloadStep.Satellite, async () =>
            {
                SatelliteProvider? satellite = await PrepareSatelliteProviderAsync();
                if (satellite == null)
                {
                    return false;
                }

                using SQLiteConnection? database = OpenSatelliteDatabase(satellite.Server.SourceName);
                if (database == null)
                {
                    Log.Error("DownloadRasterImageMap - The satellite database of '{Source}' is not open, the satellite map for {Id} is not downloaded", satellite.Server.SourceName, id);
                    Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.map_tile_db_not_open_download));
                    return false;
                }

                //All satellite imagery providers deliver JPEG images
                return await DownloadMapTilesAsync(new TileDownloadTarget(database, satellite.CreateRequest, satellite.Server.MaxZoom,
                    DownloadStep.Satellite, Resource.String.failed_to_download_satellite_tiles, TileImage.IsJpeg), TilesToDownload(bounds, route), id, progress);
            });
        }

        /// <summary>
        /// Resolves the satellite imagery provider selected in the preferences, and signs in to it if it needs that.
        /// </summary>
        /// <returns><c>null</c> if the provider can't be used (the user is told why).</returns>
        private static async Task<SatelliteProvider?> PrepareSatelliteProviderAsync()
        {
            TileServerLookup server = ResolveSatelliteTileServer();
            if (server.Status != TileServerStatus.Available)
            {
                await ReportUnavailableTileServerAsync(server);
                return null;
            }

            if (!IsSource(server.SourceName, CopernicusSourceName))
            {
                return new SatelliteProvider(server, CreateGetRequestFactory(server.UrlTemplate));
            }

            //Signing in now reports wrong credentials once, instead of for every tile
            if (await CopernicusTiles.GetAccessTokenAsync() == null)
            {
                Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.copernicus_sign_in_failed));
                return null;
            }

            return new SatelliteProvider(server, (zoom, x, y) => CopernicusTiles.CreateRequestAsync(server.UrlTemplate, zoom, x, y));
        }

        /// <summary>The tiles of a zoom level: those along the route or track, or those of the bounds if there is none.</summary>
        private static Func<int, IEnumerable<AwesomeTiles.Tile>?> TilesToDownload(boundsType bounds, GpxClass? route)
        {
            if (route == null)
            {
                return zoom => GPXUtils.GPXUtils.GetTileRange(zoom, bounds);
            }

            var segments = TileCorridor.GetSegments(route);
            return zoom => TileCorridor.GetTiles(segments, zoom);
        }

        /// <summary>Downloads the missing/stale tiles into the target, and shows the progress.</summary>
        /// <param name="getTiles">The tiles of a zoom level.</param>
        /// <returns><c>true</c> if the map is complete.</returns>
        private static async Task<bool> DownloadMapTilesAsync(TileDownloadTarget target, Func<int, IEnumerable<AwesomeTiles.Tile>?> getTiles, int id, OfflineMapProgress progress)
        {
            try
            {
                var tileProgress = new TileProgress(showMissingCount: true, (percent, message) => progress.Report(target.Step, percent, message));

                //Count required tiles to download. Done off the calling thread, as this is a database lookup per tile
                var work = await Task.Run(() => PlanZoomLevels(getTiles, target.MaxZoom, tileProgress, target.Database, progress.CancellationToken));
                if (work.Count == 0)
                {
                    Log.Information("No tiles to download for {Id}", id);
                    return !progress.IsCancelled;
                }

                //Download missing tiles
                int failedDownloads = 0;
                foreach ((int zoom, IReadOnlyList<AwesomeTiles.Tile> tiles) in work)
                {
                    failedDownloads += await DownloadTilesAsync(tiles, zoom, target, id, tileProgress, progress.CancellationToken);
                }

                if (progress.IsCancelled)
                {
                    Log.Information("Downloading tiles for {Id} is cancelled", id);
                    return false;
                }

                Log.Debug("Done downloading tiles for {Id}", id);

                if (failedDownloads > 0)
                {
                    Utils.Misc.ShowToast(string.Format(Platform.AppContext.GetString(target.FailedResourceId), failedDownloads));
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Log.Write(ex.LogLevel(), ex, "DownloadRasterImageMap - DownloadMapTilesAsync()");
                return false;
            }
        }

        /// <summary>Counts the map tiles along a route or track and how many are missing or stale.</summary>
        internal static (int Total, int Missing) GetTileStatus(GpxClass gpx, int id)
        {
            var segments = TileCorridor.GetSegments(gpx);
            int total = 0;
            int missing = 0;

            for (int zoom = Fragment_Preferences.MinZoom; zoom <= Fragment_Preferences.MaxZoom; zoom++)
            {
                int zoomTotal = 0;
                int zoomMissing = 0;
                DateTime cutoff = GetFreshnessCutoffUtc();
                foreach (AwesomeTiles.Tile tile in TileCorridor.GetTiles(segments, zoom))
                {
                    zoomTotal++;
                    if (!MbTileCache.HasFreshTileReference(zoom, tile.X, OsmToTms(zoom, tile.Y), cutoff, id))
                    {
                        zoomMissing++;
                    }
                }

                total += zoomTotal;
                missing += zoomMissing;
            }

            return (total, missing);
        }

        /// <summary>
        /// Counts the satellite tiles along a route or track, and how many of them are not downloaded or stale. These are the tiles that
        /// <see cref="DownloadSatelliteMapAsync"/> downloads for it from the provider selected in the preferences.
        /// </summary>
        internal static (int Total, int Missing) GetSatelliteTileStatus(GpxClass gpx, int id)
        {
            var segments = TileCorridor.GetSegments(gpx);
            int maxZoom = GetSatelliteMaxZoom();
            int total = 0;
            int missing = 0;

            //Null if nothing was ever downloaded from the provider: all tiles are missing then
            using SQLiteConnection? database = OpenExistingSatelliteDatabase(GetSatelliteSourceName());
            DateTime cutoff = GetFreshnessCutoffUtc();

            for (int zoom = Fragment_Preferences.MinZoom; zoom <= maxZoom; zoom++)
            {
                foreach (AwesomeTiles.Tile tile in TileCorridor.GetTiles(segments, zoom))
                {
                    total++;
                    if (database == null || !MbTileCache.HasFreshTileReference(database, zoom, tile.X, OsmToTms(zoom, tile.Y), cutoff, id))
                    {
                        missing++;
                    }
                }
            }

            return (total, missing);
        }

        /// <summary>Counts the tiles, and how many of them are missing or stale in the tile cache.</summary>
        private static (int TotalTiles, int MissingTiles) CountTiles(IEnumerable<AwesomeTiles.Tile> tiles, int zoom, SQLiteConnection database)
        {
            int totalTiles = 0;
            int missingTiles = 0;

            try
            {
                DateTime cutoff = GetFreshnessCutoffUtc();

                foreach (var tile in tiles)
                {
                    totalTiles++;

                    if (!MbTileCache.HasFreshTile(database, zoom, tile.X, OsmToTms(zoom, tile.Y), cutoff))
                    {
                        missingTiles++;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write(ex.LogLevel(), ex, "DownloadRasterImageMap - CountTiles()");
            }

            return (totalTiles, missingTiles);
        }

        /// <summary>Gets the tiles of every zoom level up to <paramref name="maxZoom"/>, and adds up the number of tiles to process.</summary>
        /// <param name="database">The database to count the missing tiles in. Null: the missing tiles are not counted.</param>
        /// <param name="cancellationToken">Counting stops when it is cancelled.</param>
        private static List<(int Zoom, IReadOnlyList<AwesomeTiles.Tile> Tiles)> PlanZoomLevels(Func<int, IEnumerable<AwesomeTiles.Tile>?> getTiles, int maxZoom, TileProgress progress, SQLiteConnection? database, CancellationToken cancellationToken)
        {
            var work = new List<(int Zoom, IReadOnlyList<AwesomeTiles.Tile> Tiles)>();
            int zoomLevels = maxZoom - Fragment_Preferences.MinZoom + 1;

            for (int zoom = Fragment_Preferences.MinZoom; zoom <= maxZoom && !cancellationToken.IsCancellationRequested; zoom++)
            {
                //Kept as a list, as the tiles are counted first and downloaded later
                List<AwesomeTiles.Tile>? tiles = getTiles(zoom)?.ToList();
                if (tiles == null)
                {
                    Log.Warning("No tiles for zoom level {Zoom}", zoom);
                    continue;
                }

                int totalTiles = 0;
                int missingTiles = 0;
                if (database != null)
                {
                    (totalTiles, missingTiles) = CountTiles(tiles, zoom, database);
                }
                else
                {
                    totalTiles = tiles.Count;
                }

                progress.AddCounts(totalTiles, missingTiles);
                progress.ReportCounting(zoom - Fragment_Preferences.MinZoom + 1, zoomLevels);
                Log.Information("Zoom level '{Zoom}': '{Total}' tiles, '{Missing}' to download. Totals: '{TotalSum}' tiles, '{MissingSum}' to download", zoom, totalTiles, missingTiles, progress.Total, progress.Missing);

                if (totalTiles > 0)
                {
                    work.Add((zoom, tiles));
                }
            }

            return work;
        }

        /// <returns>The number of tiles that could not be downloaded</returns>
        private static async Task<int> DownloadTilesAsync(IEnumerable<AwesomeTiles.Tile> tiles, int zoom, TileDownloadTarget target, int id, TileProgress progress, CancellationToken cancellationToken)
        {
            int failedDownloads = 0;

            try
            {
                await tiles.ParallelForEachAsync(async tile =>
                {
                    //The tiles that are left are not downloaded
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    bool wasMissing = false;

                    try
                    {
                        (bool tileWasMissing, bool failed) = await ProcessTileAsync(zoom, tile.X, tile.Y, target, id, cancellationToken);
                        wasMissing = tileWasMissing;

                        if (failed)
                        {
                            Interlocked.Increment(ref failedDownloads);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Write(ex.LogLevel(), ex, "Failed to process tile {Zoom}/{X}/{Y}", zoom, tile.X, tile.Y);
                        Interlocked.Increment(ref failedDownloads);
                    }

                    //Update progress as the tile is processed, even if unsuccessful
                    progress.TileProcessed(wasMissing);
                });
            }
            catch (Exception ex)
            {
                Log.Write(ex.LogLevel(), ex, "DownloadRasterImageMap - DownloadTilesAsync()");
            }

            return failedDownloads;
        }

        /// <summary>Downloads the tile when it is missing or stale, and makes sure it references the id.</summary>
        private static async Task<(bool WasMissing, bool Failed)> ProcessTileAsync(int zoom, int x, int y, TileDownloadTarget target, int id, CancellationToken cancellationToken)
        {
            int tmsY = OsmToTms(zoom, y);

            //A tile that is up to date is not downloaded again, it only has to reference the id. Its data is not read for that.
            //If the tile has been removed since it was looked up, it is downloaded
            MapTile? existing = MbTileCache.FindTileInfo(target.Database, zoom, x, tmsY);
            if (existing != null && !IsStale(existing.CreateDate) && MbTileCache.AddReference(target.Database, zoom, x, tmsY, id))
            {
                return (WasMissing: false, Failed: false);
            }

            byte[]? data = await DownloadTileAsync(target.CreateRequest, zoom, x, y, target.IsValidTile, cancellationToken);
            if (data == null)
            {
                return (WasMissing: true, Failed: true);
            }

            //Updates the tile that is there (keeping its id and its references), or creates it
            if (!MbTileCache.SaveDownloadedTile(target.Database, zoom, x, tmsY, data, id))
            {
                Log.Error("Failed to write tile {Zoom}/{X}/{TmsY} to the database", zoom, x, tmsY);
                return (WasMissing: true, Failed: true);
            }

            return (WasMissing: true, Failed: false);
        }

        /// <summary>Downloads a satellite tile, for the map.</summary>
        /// <returns>The tile, or <c>null</c> if it could not be downloaded or is not a JPEG image.</returns>
        internal static Task<byte[]?> DownloadSatelliteTileAsync(TileRequestFactory createRequest, int zoom, int x, int y, CancellationToken cancellationToken)
        {
            return DownloadTileAsync(createRequest, zoom, x, y, TileImage.IsJpeg, cancellationToken);
        }

        /// <summary>Downloads a tile, and checks it.</summary>
        /// <returns>The tile, or <c>null</c> if it could not be downloaded or is not the expected type of image.</returns>
        private static async Task<byte[]?> DownloadTileAsync(TileRequestFactory createRequest, int zoom, int x, int y, Func<byte[], bool> isValidTile, CancellationToken cancellationToken)
        {
            byte[]? data = await DownloadWithRetryAsync(() => createRequest(zoom, x, y), cancellationToken);
            if (data == null)
            {
                return null;
            }

            if (!isValidTile(data))
            {
                //A server under heavy load can answer with a web page instead of the tile
                Log.Information("Tile {Zoom}/{X}/{Y} is not the expected type of image, it is not saved", zoom, x, y);
                return null;
            }

            return data;
        }

        /// <summary>Downloads the data, and tries again if that may help. The request is created for every attempt.</summary>
        /// <returns>The data, or <c>null</c> if it could not be downloaded or the download was cancelled.</returns>
        internal static async Task<byte[]?> DownloadWithRetryAsync(Func<Task<HttpRequestMessage>> createRequest, CancellationToken cancellationToken)
        {
            for (int attempt = 1; attempt <= MaxDownloadAttempts; attempt++)
            {
                (DownloadOutcome outcome, byte[]? data) = await TryDownloadAsync(createRequest, cancellationToken);

                if (outcome == DownloadOutcome.Success)
                {
                    return data;
                }

                if (outcome == DownloadOutcome.Permanent || attempt == MaxDownloadAttempts || cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                await Task.Delay(RetryDelayMilliseconds * attempt);
            }

            return null;
        }

        internal static async Task<byte[]?> DownloadImageAsync(string imageUrl)
        {
            (DownloadOutcome outcome, byte[]? data) = await TryDownloadAsync(() => Task.FromResult(CreateGetRequest(imageUrl)), CancellationToken.None);
            return outcome == DownloadOutcome.Success ? data : null;
        }

        private static HttpRequestMessage CreateGetRequest(string url)
        {
            return new HttpRequestMessage(HttpMethod.Get, url);
        }

        /// <summary>For tile servers that deliver the tile at a URL.</summary>
        private static TileRequestFactory CreateGetRequestFactory(string urlTemplate)
        {
            return (zoom, x, y) => Task.FromResult(CreateGetRequest(BuildTileUrl(urlTemplate, zoom, x, y)));
        }

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (request, certificate, chain, sslPolicyErrors) => IsCertificateAcceptable(request, sslPolicyErrors),
            };

            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        }

        /// <summary>
        /// Certificates are validated as normal. The only exception is the Custom tile server selected in the
        /// preferences, as it may use a self-signed certificate.
        /// </summary>
        private static bool IsCertificateAcceptable(HttpRequestMessage? request, SslPolicyErrors sslPolicyErrors)
        {
            if (sslPolicyErrors == SslPolicyErrors.None)
            {
                return true;
            }

            string? host = request?.RequestUri?.Host;
            if (host == null || !IsCustomServerHost(host))
            {
                return false;
            }

            Log.Debug("Accepting an unverified certificate for the custom tile server ({SslPolicyErrors})", sslPolicyErrors);
            return true;
        }

        //A map has many tiles: the user is told once for each server, not once for each tile
        private static void TellUserDownloadWasRefused(string host)
        {
            if (RefusedHosts.TryAdd(host, true))
            {
                Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.map_server_refused));
            }
        }

        private static async Task<(DownloadOutcome Outcome, byte[]? Data)> TryDownloadAsync(Func<Task<HttpRequestMessage>> createRequest, CancellationToken cancellationToken)
        {
            //The URL is not logged: it contains the access token
            try
            {
                using HttpRequestMessage request = await createRequest().ConfigureAwait(false);
                using HttpResponseMessage response = await SharedHttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.OK)
                {
                    byte[] data = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    return (DownloadOutcome.Success, data);
                }

                //Retry timeouts, rate limiting and server errors. Anything else (401, 403, 404...) will not change by asking again
                bool retryable = response.StatusCode == HttpStatusCode.RequestTimeout
                    || response.StatusCode == HttpStatusCode.TooManyRequests
                    || (int)response.StatusCode >= 500;

                //The token or the credentials are refused, which only the user can fix. A token endpoint may use 400 for that
                bool refused = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    || (response.StatusCode == HttpStatusCode.BadRequest && request.RequestUri?.AbsoluteUri == CopernicusTiles.TokenUrl);
                if (refused)
                {
                    TellUserDownloadWasRefused(request.RequestUri?.Host ?? string.Empty);
                }

                //A missing tile or a server that is busy or broken is nothing to report. Anything else means the request is wrong
                bool expected = refused || retryable || response.StatusCode == HttpStatusCode.NotFound;
                Log.Write(expected ? Serilog.Events.LogEventLevel.Information : Serilog.Events.LogEventLevel.Warning,
                    "Download failed with status {StatusCode}", (int)response.StatusCode);
                return (retryable ? DownloadOutcome.Retryable : DownloadOutcome.Permanent, null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                //The user cancelled, there is nothing to try again
                return (DownloadOutcome.Permanent, null);
            }
            catch (AuthenticationException)
            {
                //Signing in failed (it is logged). It has had its own retries, so the tile is not asked for again
                return (DownloadOutcome.Permanent, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                Log.Information(ex, "Download failed");
                return (DownloadOutcome.Retryable, null);
            }
            catch (Exception ex)
            {
                Log.Write(ex.LogLevel(), ex, "DownloadRasterImageMap - TryDownloadAsync()");
                return (DownloadOutcome.Permanent, null);
            }
        }

        public static void LoadTileLayer()
        {
            try
            {
                var tileSource = TileCache.CreateTileSource();
                if (tileSource == null)
                {
                    Log.Information("TileSource is null");

                    //Without a tile layer there is nothing to give credit for
                    MapAttribution.Hide();
                    return;
                }

                Mapsui.Map map = Fragments.Fragment_map.Map;
                var tileLayer = new TileLayer(tileSource)
                {
                    Name = Fragment_Preferences.TileLayerName,
                };

                MapAttribution.Apply(tileLayer, ResolveBrowseTileServer().SourceName);
                map.Layers.Insert(0, tileLayer);
            }
            catch (Exception ex)
            {
                Log.Write(ex.LogLevel(), ex, "DownloadRasterImageMap - LoadTileLayer()");
            }
        }

        /// <summary>Removes the tile layers of the map: the map, and the satellite imagery if it has been shown.</summary>
        public static void RemoveTileLayers()
        {
            Mapsui.Map map = Fragments.Fragment_map.Map;

            foreach (var layer in map.Layers.FindLayer(Fragment_Preferences.TileLayerName).Concat(map.Layers.FindLayer(Fragment_Preferences.SatelliteLayerName)).ToList())
            {
                map.Layers.Remove(layer);
            }
        }

        /// <summary>
        /// Shows the map, or the satellite imagery of the provider selected in the preferences, on the map. The layer of the satellite imagery is
        /// added the first time it is shown. The layer that is not shown is switched off, so it does not download tiles.
        /// </summary>
        /// <returns>The imagery that is shown: <paramref name="imagery"/>, or the map if the satellite imagery can't be shown (the user is told why).</returns>
        public static async Task<MapImagery> ShowImageryAsync(MapImagery imagery)
        {
            //The map of the view that asked for it: the view can be replaced while a provider is signed in to
            Mapsui.Map map = Fragments.Fragment_map.Map;

            TileLayer? mapLayer = FindTileLayer(map, Fragment_Preferences.TileLayerName);
            if (mapLayer == null)
            {
                Log.Error("DownloadRasterImageMap - The map has no tile layer to show the imagery with");
                return MapImagery.Map;
            }

            TileLayer? satelliteLayer = FindTileLayer(map, Fragment_Preferences.SatelliteLayerName);
            if (imagery == MapImagery.Satellite && satelliteLayer == null)
            {
                satelliteLayer = await AddSatelliteLayerAsync(map);
            }

            if (imagery == MapImagery.Satellite && satelliteLayer != null)
            {
                mapLayer.Enabled = false;
                satelliteLayer.Enabled = true;
                MapAttribution.ApplySatellite(satelliteLayer, GetSatelliteSourceName());
                map.Refresh();
                return MapImagery.Satellite;
            }

            mapLayer.Enabled = true;
            if (satelliteLayer != null)
            {
                satelliteLayer.Enabled = false;
            }

            MapAttribution.Apply(mapLayer, ResolveBrowseTileServer().SourceName);
            map.Refresh();
            return MapImagery.Map;
        }

        private static TileLayer? FindTileLayer(Mapsui.Map map, string name)
        {
            return map.Layers.FindLayer(name).OfType<TileLayer>().FirstOrDefault();
        }

        /// <summary>
        /// Adds the layer of the satellite imagery of the provider selected in the preferences, switched off. It shows the tiles
        /// in the offline database of the provider, and downloads the ones that are not in it.
        /// </summary>
        /// <returns>The layer, or <c>null</c> if the provider can't be used (the user is told why).</returns>
        private static async Task<TileLayer?> AddSatelliteLayerAsync(Mapsui.Map map)
        {
            SatelliteProvider? satellite = await PrepareSatelliteProviderAsync();
            if (satellite == null)
            {
                return null;
            }

            var tileSource = new SatelliteTileSource(
                new GlobalSphericalMercator(Fragment_Preferences.MinZoom, satellite.Server.MaxZoom),
                satellite.Server.DisplayName,
                OpenSatelliteCache(satellite.Server.SourceName),
                satellite.CreateRequest);

            //A layer that is switched on is asked for tiles. It goes above the map, and below the routes, tracks and POIs
            var layer = new TileLayer(tileSource)
            {
                Name = Fragment_Preferences.SatelliteLayerName,
                Enabled = false,
            };
            map.Layers.Insert(1, layer);

            return layer;
        }

        /// <summary>Copies the cached tiles covering the GPX into a new MBTiles file.</summary>
        public static async Task ExportMapTilesAsync(GpxClass gpx, string fileName)
        {
            SQLiteConnection? exportDb = null;
            bool progressVisible = false;

            try
            {
                if (MbTileCache.SqlConn == null)
                {
                    Log.Error("DownloadRasterImageMap - The tile cache database is not open, there are no tiles to export");
                    Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.map_tile_db_not_open_export));
                    return;
                }

                //Save tiles here
                exportDb = OpenOrCreateDatabase(fileName, ExportTileFormat, MapAttribution.GetDatabaseAttribution(ResolveBrowseTileServer().SourceName));
                if (exportDb == null)
                {
                    return;
                }

                var progress = new TileProgress(showMissingCount: false, ReportToProgressDialog);
                ShowProgress(TileCache.GetString(Resource.String.ExportingTiles), progress.InitialMessage);
                progressVisible = true;

                SQLiteConnection target = exportDb;
                await Task.Run(() => ExportTiles(gpx, target, progress));

                Log.Debug("Done exporting tiles to '{FileName}'", fileName);
            }
            catch (Exception ex)
            {
                Log.Write(ex.LogLevel(), ex, "DownloadRasterImageMap - ExportMapTilesAsync()");
            }
            finally
            {
                exportDb?.Dispose();

                if (progressVisible)
                {
                    Progressbar.UpdateProgressBar.Dismiss();
                }
            }
        }

        private static void ExportTiles(GpxClass gpx, SQLiteConnection exportDb, TileProgress progress)
        {
            var segments = TileCorridor.GetSegments(gpx);
            var work = PlanZoomLevels(zoom => TileCorridor.GetTiles(segments, zoom), Fragment_Preferences.MaxZoom, progress, database: null, CancellationToken.None);

            int exported = 0;
            int skipped = 0;

            //One transaction for the whole export, instead of one per tile
            exportDb.RunInTransaction(() =>
            {
                foreach ((int zoom, IReadOnlyList<AwesomeTiles.Tile> tiles) in work)
                {
                    foreach (var tile in tiles)
                    {
                        try
                        {
                            MapTile? maptile = MbTileCache.FindTile(zoom, tile.X, OsmToTms(zoom, tile.Y));
                            if (maptile == null)
                            {
                                //Never downloaded
                                skipped++;
                                Log.Information("Tile {Zoom}/{X}/{Y} is not in the tile cache and is not exported", zoom, tile.X, tile.Y);
                            }
                            else
                            {
                                //Clear the ID and reference
                                maptile.Id = 0;
                                maptile.Reference = string.Empty;

                                exportDb.Insert(maptile);
                                exported++;
                            }
                        }
                        catch (Exception ex)
                        {
                            skipped++;
                            Log.Write(ex.LogLevel(), ex, "Failed to export tile {Zoom}/{X}/{Y}", zoom, tile.X, tile.Y);
                        }

                        progress.TileProcessed(wasMissing: false);
                    }
                }
            });

            Log.Information("Exported {Exported} tiles, skipped {Skipped}", exported, skipped);

            if (skipped > 0)
            {
                Utils.Misc.ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.map_tiles_export_skipped), skipped));
            }
        }

        #region Progress

        //The progress bar can be used from any thread
        private static void ShowProgress(string title, string message)
        {
            _ = Progressbar.UpdateProgressBar.CreateGUIAsync(title);
            Progressbar.UpdateProgressBar.MessageBody = message;
        }

        private static void ReportToProgressDialog(int percent, string message)
        {
            Progressbar.UpdateProgressBar.Progress = percent;
            Progressbar.UpdateProgressBar.MessageBody = message;
        }

        /// <summary>
        /// Thread safe progress of a tile download/export, reported as a percentage and a message. The first part of the
        /// progress bar is used while counting the tiles, the rest while processing them. Updates are throttled.
        /// </summary>
        private sealed class TileProgress
        {
            private const int CountingPercent = 10;
            private const long MinReportIntervalMilliseconds = 250;

            private readonly bool _showMissingCount;
            private readonly Action<int, string> _report;
            private int _done;
            private int _remainingMissing;
            private long _lastReportTick;

            /// <param name="report">Shows the progress. It is given the percentage and the message, and can be called from any thread.</param>
            public TileProgress(bool showMissingCount, Action<int, string> report)
            {
                _showMissingCount = showMissingCount;
                _report = report;
            }

            public int Total { get; private set; }

            public int Missing { get; private set; }

            public string InitialMessage => FormatMessage(0, Missing);

            //Only called while counting, which is single threaded
            public void AddCounts(int total, int missing)
            {
                Total += total;
                Missing += missing;
                _remainingMissing += missing;
            }

            public void ReportCounting(int step, int steps)
            {
                int percent = Math.Min(CountingPercent, step * CountingPercent / Math.Max(steps, 1));
                Report(percent, 0, _remainingMissing, force: true);
            }

            public void TileProcessed(bool wasMissing)
            {
                int done = Interlocked.Increment(ref _done);
                int remainingMissing = wasMissing ? Interlocked.Decrement(ref _remainingMissing) : Volatile.Read(ref _remainingMissing);

                int percent = Total == 0 ? 100 : CountingPercent + (int)((long)done * (100 - CountingPercent) / Total);
                Report(Math.Min(percent, 100), done, remainingMissing, force: done >= Total);
            }

            private void Report(int percent, int done, int remainingMissing, bool force)
            {
                if (!force)
                {
                    long now = Environment.TickCount64;
                    long last = Interlocked.Read(ref _lastReportTick);
                    if (now - last < MinReportIntervalMilliseconds || Interlocked.CompareExchange(ref _lastReportTick, now, last) != last)
                    {
                        return;
                    }
                }

                _report(percent, FormatMessage(done, remainingMissing));
            }

            private string FormatMessage(int done, int remainingMissing)
            {
                return _showMissingCount
                ? string.Format(TileCache.GetString(Resource.String.tile_download_progress_with_missing), done, Total, remainingMissing)
                : string.Format(TileCache.GetString(Resource.String.tile_download_progress), done, Total);
            }
        }

        #endregion
    }
}