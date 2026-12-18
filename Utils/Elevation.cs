using Android.Widget;
using GeoTiffCOG;
using GPXUtils;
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

        /// <summary>Counts elevation tiles covering a GPX that are not yet available locally.</summary>
        internal static (int Total, int Missing) GetTileStatus(GpxClass gpx)
        {
            List<AwesomeTiles.Tile> tiles = GetElevationTiles(gpx, null);
            int missing = tiles.Count(tile => !IsDownloaded(GetTileFileName(tile)));
            return (tiles.Count, missing);
        }

        /// <summary>
        /// Download Elevation data files (GeoTiff) from AWS S3 bucket
        /// </summary>
        /// <returns><c>true</c> if all the tiles are available. <c>false</c> if the tiles could not be determined, or some failed to download.</returns>
        public static async Task<bool> DownloadElevationData(GpxClass gpx, boundsType? bounds = null)
        {
            try
            {
                Directory.CreateDirectory(GeoTiffFolder);

                List<AwesomeTiles.Tile> tiles = GetElevationTiles(gpx, bounds);
                if (tiles.Count == 0)
                {
                    return false;
                }

                List<AwesomeTiles.Tile> missingTiles = tiles.Where(tile => !IsDownloaded(GetTileFileName(tile))).ToList();
                Serilog.Log.Information("Need to download {Count} elevation tiles", missingTiles.Count);

                //Nothing to download?
                if (missingTiles.Count == 0)
                {
                    ShowToast(Platform.AppContext.GetString(Resource.String.elevation_tiles_already_downloaded), ToastLength.Short);
                    return true;
                }

                int failedTiles = await DownloadElevationTilesAsync(missingTiles);
                if (failedTiles > 0)
                {
                    ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.elevation_tiles_failed), failedTiles), ToastLength.Long);
                }

                return failedTiles == 0;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Elevation - DownloadElevationData()");
                return false;
            }
        }

        /// <summary>
        /// Returns DEM tiles intersecting the same 3 km GPX corridor used by the 3D map renderer.
        /// Waypoint-only GPX data (POIs) retains its point/bounds-based coverage.
        /// </summary>
        private static List<AwesomeTiles.Tile> GetElevationTiles(GpxClass gpx, boundsType? fallbackBounds)
        {
            var segments = TileDownloadServices.GetRouteSegments(gpx);
            int zoom = Fragment_Preferences.Elevation_Tile_Zoom;
            if (segments.Count == 0)
            {
                AwesomeTiles.TileRange? fallbackRange = fallbackBounds == null
                    ? GPXUtils.GPXUtils.GetTileRange(zoom, gpx)
                    : GPXUtils.GPXUtils.GetTileRange(zoom, fallbackBounds);
                return fallbackRange?.ToList() ?? new List<AwesomeTiles.Tile>();
            }

            int tileCount = 1 << zoom;
            var tiles = new List<AwesomeTiles.Tile>();
            foreach ((int x, int y) in TileDownloadServices.GetCorridorTileCoordinates(
                segments, zoom, TileCache.ThreeDCorridorRadiusMeters))
            {
                double longitude = ((x + 0.5) / tileCount) * 360.0 - 180.0;
                double mercatorY = Math.PI - (2.0 * Math.PI * (y + 0.5) / tileCount);
                double latitude = Math.Atan(Math.Sinh(mercatorY)) * 180.0 / Math.PI;
                AwesomeTiles.Tile? tile = AwesomeTiles.Tile.CreateAroundLocation(latitude, longitude, zoom);
                if (tile != null) tiles.Add(tile);
            }

            return tiles;
        }

        /// <returns>The number of tiles that failed to download</returns>
        private static async Task<int> DownloadElevationTilesAsync(List<AwesomeTiles.Tile> tiles)
        {
            int doneCount = 0;
            int failedCount = 0;

            //Progress bar
            _ = Progressbar.UpdateProgressBar.CreateGUIAsync(Platform.AppContext.GetString(Resource.String.downloading_elevation_tiles));
            Progressbar.UpdateProgressBar.Progress = 0;
            Progressbar.UpdateProgressBar.MessageBody = $"{doneCount} of {tiles.Count}";

            try
            {
                foreach (AwesomeTiles.Tile tile in tiles)
                {
                    DownloadResult result = await DownloadTileAsync(tile, GetTileFileName(tile));
                    if (result == DownloadResult.Failed)
                    {
                        failedCount++;
                        Serilog.Log.Warning("Failed to download elevation tile x/y: {X}/{Y}, id: {Id}", tile.X, tile.Y, tile.Id);
                    }
                    else
                    {
                        doneCount++;
                    }

                    //Update progress bar
                    Progressbar.UpdateProgressBar.Progress = (int)Math.Floor((decimal)(doneCount + failedCount) * 100 / tiles.Count);
                    Progressbar.UpdateProgressBar.MessageBody = $"{doneCount + failedCount} of {tiles.Count}";
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Elevation - DownloadElevationTilesAsync()");

                //The tiles that were not reached did not download
                failedCount = tiles.Count - doneCount;
            }
            finally
            {
                Progressbar.UpdateProgressBar.Dismiss();
            }

            return failedCount;
        }

        //No UI work in here, so it never needs to continue on the calling thread (ConfigureAwait(false)).
        //LookupElevationData(Position) blocks on this from the UI thread, which would deadlock otherwise
        private static async Task<DownloadResult> DownloadTileAsync(AwesomeTiles.Tile tile, string fileName)
        {
            string url = $"{Fragment_Preferences.COGGeoTiffServer}{tile.Zoom}/{tile.X}/{tile.Y}.tif";

            for (int attempt = 1; attempt <= MaxDownloadAttempts; attempt++)
            {
                try
                {
                    using HttpResponseMessage response = await DownloadClient.GetAsync(url).ConfigureAwait(false);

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

        private static string GetTileFileName(AwesomeTiles.Tile tile)
        {
            return Path.Combine(GeoTiffFolder, $"{tile.Zoom}-{tile.X}-{tile.Y}.tif");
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
        public static rteType? LookupElevationData(rteType? route)
        {
            if (route != null)
            {
                LookupElevations(route.rtept);
            }

            return route;
        }

        /// <summary>
        /// Lookup elevation data for a track (all of its segments) and return the same track with the elevation fields populated
        /// </summary>
        public static trkType? LookupElevationData(trkType? track)
        {
            if (track != null)
            {
                LookupElevations(track.trkseg.SelectMany(segment => segment.trkpt));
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
                string fileName = GetTileFileName(tile);
                if (!File.Exists(fileName) && DownloadTileAsync(tile, fileName).GetAwaiter().GetResult() != DownloadResult.Downloaded)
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

        private static void LookupElevations(IEnumerable<wptType> pointsToLookup)
        {
            List<wptType> points = pointsToLookup.ToList();
            if (points.Count == 0)
            {
                return;
            }

            int doneCount = 0;
            int lastPercent = -1;

            //Progressbar
            MainThread.BeginInvokeOnMainThread(() =>
            {
                _ = Progressbar.UpdateProgressBar.CreateGUIAsync(Platform.AppContext.GetString(Resource.String.looking_up_elevation_data));
                Progressbar.UpdateProgressBar.Progress = 0;
                Progressbar.UpdateProgressBar.MessageBody = $"0 of {points.Count}";
            });

            //Only update the progress bar when the percentage changes
            void ReportProgress()
            {
                doneCount++;
                int percent = (int)Math.Floor((decimal)doneCount * 100 / points.Count);
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    Progressbar.UpdateProgressBar.Progress = percent;
                    Progressbar.UpdateProgressBar.MessageBody = $"{doneCount} of {points.Count}";
                }
            }

            try
            {
                //Open each elevation tile once, and look up all of its points
                IEnumerable<IGrouping<string?, wptType>> pointsPerFile = points
                    .GroupBy(point => GetTile((double)point.lat, (double)point.lon) is { } tile ? GetTileFileName(tile) : null)
                    .OrderBy(group => group.Key);

                foreach (IGrouping<string?, wptType> group in pointsPerFile)
                {
                    if (group.Key == null || !File.Exists(group.Key))
                    {
                        Serilog.Log.Warning("Elevation tile is missing, no elevation for {Count} points: '{FileName}'", group.Count(), group.Key);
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
                Serilog.Log.Error(ex, "Elevation - Failed to update GPX with elevation data");
            }
            finally
            {
                Progressbar.UpdateProgressBar.Dismiss();
            }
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
                    Serilog.Log.Warning("Elevation data is lower than -100m, {Elevation}, for x:{X} and y:{Y} in {FileName}", elevation, easting, northing, fileName);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Failed to lookup elevation data for x:{X} and y:{Y} in {FileName}", easting, northing, fileName);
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
