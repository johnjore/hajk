using Android.Widget;
using GeoTiffCOG;
using GPXUtils;
using hajk.Progressbar;
using Mapsui.Projections;
using SharpGPX;
using SharpGPX.GPX1_1;
using System.Net;

namespace hajk
{
    /// <summary>
    /// Downloads elevation data (Cloud Optimized GeoTiff files) and uses them to look up elevations, ascent and descent.
    /// </summary>
    internal static class Elevation
    {
        //Elevation used for positions where the elevation is not known
        private const decimal MissingElevation = -99999;

        //Returned by LookupElevationData(Position) when the elevation could not be found
        internal const decimal LookupFailed = -2;

        //Lower values are errors in the elevation data
        private const decimal LowestPlausibleElevation = -100;

        private const int MaxDownloadAttempts = 10;
        private const int MaxParallelDownloads = 4;
        private const string PlaceholderExtension = ".hajk";
        private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);

        //One client for all downloads. The server certificate is validated
        private static readonly HttpClient DownloadClient = new() { Timeout = DownloadTimeout };

        private enum DownloadResult
        {
            Downloaded,
            NoData,
            Failed,
        }

        private static string GeoTiffFolder => Path.Combine(Fragment_Preferences.LiveData, Fragment_Preferences.GeoTiffFolder);

        #region Download

        /// <summary>Counts elevation tiles of a GPX, and those that are not yet available locally.</summary>
        internal static (int Total, int Missing) GetTileStatus(GpxClass gpx)
        {
            List<AwesomeTiles.Tile> tiles = GetElevationTiles(gpx);
            return (tiles.Count, tiles.Count(tile => !IsDownloaded(GetTileFileName(tile.Zoom, tile.X, tile.Y))));
        }

        /// <summary>
        /// The elevation tiles along the routes and tracks: those of the terrain of the 3D view, and those within the corridor of
        /// every point. A GPX without a route or track (a POI) has those of its bounds.
        /// </summary>
        private static List<AwesomeTiles.Tile> GetElevationTiles(GpxClass gpx)
        {
            var segments = TileCorridor.GetSegments(gpx);
            int zoom = Fragment_Preferences.Elevation_Tile_Zoom;
            if (segments.All(segment => segment.Count == 0))
            {
                return GPXUtils.GPXUtils.GetTileRange(zoom, gpx)?.ToList() ?? [];
            }

            return TileCorridor.GetTiles(segments, zoom)
                .Concat(Fragments.Fragment_gpx_3d.GetTerrainElevationTiles(gpx))
                .DistinctBy(tile => (tile.X, tile.Y))
                .ToList();
        }

        /// <summary>
        /// Download Elevation data files (GeoTiff) from AWS S3 bucket
        /// </summary>
        /// <returns><c>true</c> if all the tiles are available. <c>false</c> if the tiles could not be determined, or some failed to download.</returns>
        public static Task<bool> DownloadElevationData(GpxClass gpx, OfflineMapProgress progress)
        {
            return progress.RunAsync(DownloadStep.Elevation, () => DownloadMissingTilesAsync(gpx, progress));
        }

        private static async Task<bool> DownloadMissingTilesAsync(GpxClass gpx, OfflineMapProgress progress)
        {
            try
            {
                Directory.CreateDirectory(GeoTiffFolder);

                List<AwesomeTiles.Tile> tiles = GetElevationTiles(gpx);
                if (tiles.Count == 0)
                {
                    return false;
                }

                List<AwesomeTiles.Tile> missingTiles = tiles.Where(tile => !IsDownloaded(GetTileFileName(tile.Zoom, tile.X, tile.Y))).ToList();
                Serilog.Log.Information("Need to download {Count} elevation tiles", missingTiles.Count);

                //Nothing to download?
                if (missingTiles.Count == 0)
                {
                    ShowToast(Platform.AppContext.GetString(Resource.String.elevation_tiles_already_downloaded), ToastLength.Short);
                    return true;
                }

                int failedTiles = await DownloadElevationTilesAsync(missingTiles, progress);
                if (progress.IsCancelled)
                {
                    return false;
                }

                if (failedTiles > 0)
                {
                    ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.elevation_tiles_failed), failedTiles), ToastLength.Long);
                }

                return failedTiles == 0;
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Elevation - DownloadMissingTilesAsync()");
                return false;
            }
        }

        /// <returns>The number of tiles that failed to download. The tiles that are not reached when the user cancels are not counted.</returns>
        private static async Task<int> DownloadElevationTilesAsync(List<AwesomeTiles.Tile> tiles, OfflineMapProgress progress)
        {
            int doneCount = 0;
            int failedCount = 0;

            try
            {
                var options = new ParallelOptions { MaxDegreeOfParallelism = MaxParallelDownloads };
                object countLock = new();

                await Parallel.ForEachAsync(tiles, options, async (tile, _) =>
                {
                    //The tiles that are left are not downloaded
                    if (progress.IsCancelled)
                    {
                        return;
                    }

                    DownloadResult result = await DownloadTileAsync(tile, GetTileFileName(tile.Zoom, tile.X, tile.Y), progress.CancellationToken);
                    if (result == DownloadResult.Failed)
                    {
                        Serilog.Log.Information("Failed to download elevation tile x/y: {X}/{Y}, id: {Id}", tile.X, tile.Y, tile.Id);
                    }

                    //Counted and reported together, so the progress never goes backwards
                    lock (countLock)
                    {
                        if (result == DownloadResult.Failed)
                        {
                            failedCount++;
                        }
                        else
                        {
                            doneCount++;
                        }

                        int percent = (doneCount + failedCount) * 100 / tiles.Count;
                        progress.Report(DownloadStep.Elevation, percent, string.Format(Platform.AppContext.GetString(Resource.String.tile_download_progress), doneCount + failedCount, tiles.Count));
                    }
                });

                if (progress.IsCancelled)
                {
                    Serilog.Log.Information("Downloading elevation tiles is cancelled");
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Elevation - DownloadElevationTilesAsync()");

                //The tiles that were not reached did not download
                failedCount = tiles.Count - doneCount;
            }

            return failedCount;
        }

        //No UI work in here, so it never needs to continue on the calling thread (ConfigureAwait(false)).
        //LookupElevationData(Position) blocks on this from the UI thread, which would deadlock otherwise
        private static async Task<DownloadResult> DownloadTileAsync(AwesomeTiles.Tile tile, string fileName, CancellationToken cancellationToken)
        {
            string url = $"{Fragment_Preferences.COGGeoTiffServer}{tile.Zoom}/{tile.X}/{tile.Y}.tif";

            for (int attempt = 1; attempt <= MaxDownloadAttempts; attempt++)
            {
                try
                {
                    using HttpResponseMessage response = await DownloadClient.GetAsync(url, cancellationToken).ConfigureAwait(false);

                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        WriteFile(fileName, await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
                        Serilog.Log.Information("Downloaded elevation tile x/y: {X}/{Y}, id: {Id} from '{Url}'", tile.X, tile.Y, tile.Id, url);
                        return DownloadResult.Downloaded;
                    }

                    if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        //The server has no data for this tile. Leave a placeholder, so it is not asked for again
                        File.WriteAllBytes(fileName + PlaceholderExtension, Array.Empty<byte>());
                        Serilog.Log.Information("No elevation data for tile x/y: {X}/{Y}, id: {Id}", tile.X, tile.Y, tile.Id);
                        return DownloadResult.NoData;
                    }

                    Serilog.Log.Information("Failed to download elevation tile x/y: {X}/{Y} on attempt {Attempt}, status {Status}", tile.X, tile.Y, attempt, response.StatusCode);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    //The user cancelled, there is nothing to try again
                    return DownloadResult.Failed;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                {
                    Serilog.Log.Information(ex, "Failed to download elevation tile x/y: {X}/{Y} on attempt {Attempt}", tile.X, tile.Y, attempt);
                }

                if (attempt < MaxDownloadAttempts)
                {
                    await Task.Delay(RetryDelay).ConfigureAwait(false);
                }
            }

            return DownloadResult.Failed;
        }

        //A file is only visible under its final name when it is complete
        private static void WriteFile(string fileName, byte[] data)
        {
            string temporaryFileName = fileName + ".tmp";
            File.WriteAllBytes(temporaryFileName, data);
            File.Move(temporaryFileName, fileName, overwrite: true);
        }

        //Only if the file or the placeholder does not exist, do we need to download
        private static bool IsDownloaded(string fileName)
        {
            return File.Exists(fileName) || File.Exists(fileName + PlaceholderExtension);
        }

        internal static string GetTileFileName(int zoom, int x, int y)
        {
            return Path.Combine(GeoTiffFolder, $"{zoom}-{x}-{y}.tif");
        }

        private static AwesomeTiles.Tile? GetTile(double latitude, double longitude)
        {
            var position = new Position(latitude, longitude, 0, false, null);
            return GPXUtils.GPXUtils.GetTileRange(Fragment_Preferences.Elevation_Tile_Zoom, position)?.FirstOrDefault();
        }

        #endregion

        #region Lookup

        /// <summary>
        /// Lookup elevation data for a route and return the same route with the elevation fields populated
        /// </summary>
        public static rteType? LookupElevationData(rteType? route, OfflineMapProgress progress)
        {
            if (route != null)
            {
                LookupElevations(route.rtept, progress);
            }

            return route;
        }

        /// <summary>
        /// Lookup elevation data for a track (all of its segments) and return the same track with the elevation fields populated
        /// </summary>
        public static trkType? LookupElevationData(trkType? track, OfflineMapProgress progress)
        {
            if (track != null)
            {
                LookupElevations(track.trkseg.SelectMany(segment => segment.trkpt), progress);
            }

            return track;
        }

        /// <summary>
        /// Lookup the elevation at a position, downloading the elevation tile if needed. Blocks while downloading.
        /// </summary>
        /// <returns>The elevation in meters, or -2 if it could not be found</returns>
        public static decimal LookupElevationData(Position position)
        {
            try
            {
                AwesomeTiles.Tile? tile = GetTile(position.Latitude, position.Longitude);
                if (tile == null)
                {
                    return LookupFailed;
                }

                //Do we have the tile?
                string fileName = GetTileFileName(tile.Zoom, tile.X, tile.Y);
                if (!File.Exists(fileName) && DownloadTileAsync(tile, fileName, CancellationToken.None).GetAwaiter().GetResult() != DownloadResult.Downloaded)
                {
                    return LookupFailed;
                }

                //Lookup elevation at that location. GeoTiff has a Dispose() but does not implement IDisposable, so 'using' can't be used
                var geoTiff = new GeoTiff(fileName);
                try
                {
                    var (easting, northing) = SphericalMercator.FromLonLat(position.Longitude, position.Latitude);
                    return Convert.ToDecimal(geoTiff.GetElevationAtLatLon(northing, easting));
                }
                finally
                {
                    geoTiff.Dispose();
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Elevation - Failed to get elevation data for position {Position}", position);
                return LookupFailed;
            }
        }

        private static void LookupElevations(IEnumerable<wptType> pointsToLookup, OfflineMapProgress progress)
        {
            List<wptType> points = pointsToLookup.ToList();
            if (points.Count == 0)
            {
                return;
            }

            int doneCount = 0;
            int lastPercent = -1;

            //The points are looked up after the tiles are downloaded, in the same step
            progress.Report(DownloadStep.Elevation, 0, string.Format(Platform.AppContext.GetString(Resource.String.elevation_lookup_progress), 0, points.Count));

            //Only update the progress when the percentage changes
            void ReportProgress()
            {
                doneCount++;
                int percent = (int)Math.Floor((decimal)doneCount * 100 / points.Count);
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    progress.Report(DownloadStep.Elevation, percent, string.Format(Platform.AppContext.GetString(Resource.String.elevation_lookup_progress), doneCount, points.Count));
                }
            }

            try
            {
                //Open each elevation tile once, and look up all of its points
                IEnumerable<IGrouping<string?, wptType>> pointsPerFile = points
                    .GroupBy(point => GetTile((double)point.lat, (double)point.lon) is { } tile ? GetTileFileName(tile.Zoom, tile.X, tile.Y) : null)
                    .OrderBy(group => group.Key);

                foreach (IGrouping<string?, wptType> group in pointsPerFile)
                {
                    if (group.Key == null || !File.Exists(group.Key))
                    {
                        Serilog.Log.Information("Elevation tile is missing, no elevation for {Count} points: '{FileName}'", group.Count(), group.Key);
                        foreach (wptType point in group)
                        {
                            SetMissing(point);
                            ReportProgress();
                        }

                        continue;
                    }

                    Serilog.Log.Information("Looking up elevation data in '{FileName}'", group.Key);
                    //GeoTiff has a Dispose() but does not implement IDisposable, so 'using' can't be used
                    var geoTiff = new GeoTiff(group.Key);
                    try
                    {
                        foreach (wptType point in group)
                        {
                            SetElevation(point, geoTiff, group.Key);
                            ReportProgress();
                        }
                    }
                    finally
                    {
                        geoTiff.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Elevation - Failed to update GPX with elevation data");
                progress.End(DownloadStep.Elevation, StepOutcome.Failed);
                return;
            }

            progress.End(DownloadStep.Elevation, StepOutcome.Done);
        }

        private static void SetElevation(wptType point, GeoTiff geoTiff, string fileName)
        {
            var (easting, northing) = SphericalMercator.FromLonLat((double)point.lon, (double)point.lat);

            try
            {
                decimal elevation = Convert.ToDecimal(geoTiff.GetElevationAtLatLon(northing, easting));

                if (elevation > LowestPlausibleElevation)
                {
                    point.ele = elevation;
                    point.eleSpecified = true;
                }
                else
                {
                    SetMissing(point);
                    Serilog.Log.Information("Elevation data is lower than -100m, {Elevation}, for x:{X} and y:{Y} in {FileName}", elevation, easting, northing, fileName);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Failed to lookup elevation data for x:{X} and y:{Y} in {FileName}", easting, northing, fileName);
                SetMissing(point);
            }
        }

        private static void SetMissing(wptType point)
        {
            point.ele = MissingElevation;
            point.eleSpecified = false;
        }

        #endregion

        #region Ascent and descent

        /// <summary>
        /// Loop through a list of Positions with elevation data and calculate how much ascent and descent
        /// </summary>
        /// <returns>ascent and descent in meters</returns>
        public static (int ascent, int descent) CalculateAscentDescent(List<Position> positions)
        {
            return CalculateAscentDescent(positions.Where(position => position.ElevationSpecified).Select(position => (double)position.Elevation));
        }

        /// <summary>
        /// Loop through a route with elevation data and calculate how much ascent and descent
        /// </summary>
        /// <returns>ascent and descent in meters</returns>
        public static (int ascent, int descent) CalculateAscentDescent(rteType route)
        {
            return CalculateAscentDescent(route.rtept.Where(point => point.eleSpecified).Select(point => (double)point.ele));
        }

        /// <summary>
        /// Loop through a track (all of its segments) with elevation data and calculate how much ascent and descent
        /// </summary>
        /// <returns>ascent and descent in meters</returns>
        public static (int ascent, int descent) CalculateAscentDescent(trkType track)
        {
            int ascent = 0;
            int descent = 0;

            // Elevation jumps between separate GPX segments are not travelled distance.
            // Use an independent analyzer for each continuous segment.
            foreach (trksegType segment in track.trkseg)
            {
                (int segmentAscent, int segmentDescent) = CalculateAscentDescent(
                    segment.trkpt.Where(point => point.eleSpecified).Select(point => (double)point.ele));
                ascent += segmentAscent;
                descent += segmentDescent;
            }

            return (ascent, descent);
        }

        private static (int ascent, int descent) CalculateAscentDescent(IEnumerable<double> elevations)
        {
            try
            {
                //Own analyzer: the one used while recording a track must not be reset by this calculation
                var analyzer = new ElevationAnalyzer();

                foreach (double elevation in elevations)
                {
                    double smoothed = analyzer.AddElevation(elevation);
                    Serilog.Log.Verbose("Raw: {Raw:F2}, Smoothed: {Smoothed:F2}, Ascent: {Ascent:F2}, Descent: {Descent:F2}", elevation, smoothed, analyzer.TotalAscent, analyzer.TotalDescent);
                }

                return ((int)analyzer.TotalAscent, (int)analyzer.TotalDescent);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Elevation - CalculateAscentDescent()");
                return (0, 0);
            }
        }

        #endregion

        //Can be called from any thread
        private static void ShowToast(string message, ToastLength length)
        {
            MainThread.BeginInvokeOnMainThread(() => Toast.MakeText(Platform.AppContext, message, length)?.Show());
        }
    }
}
