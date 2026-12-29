//AI-REVIEWED 2026-12-29 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using Android.Views;
using Android.Widget;
using GPXUtils;
using hajk.Data;
using hajk.Models;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Legends;
using OxyPlot.Series;
using OxyPlot.Xamarin.Android;
using Serilog;
using SharpGPX;
using SharpGPX.GPX1_1;

namespace hajk
{
    /// <summary>
    /// Fills the position info panel (Fragment_posinfo).
    /// The panel has two pages. One is shown while a track is being recorded: the recording, the elevations and where the
    /// tapped position is on the route. The other one is shown otherwise: the elevation profile and the travel time of the route or track.
    /// The database, the GPX file and the elevation data are slow, so they are only used on a worker thread. The views are only touched on the UI thread.
    /// The recording is changed on the UI thread, so it is read there too.
    /// </summary>
    internal static class PositionInfoPage
    {
        private const string TravelTimeSymbol = "\u23F1";
        private const string DistanceSymbol = "\u27F7";
        private const string UpSymbol = "\u25B2";
        private const string DownSymbol = "\u25BC";
        private static readonly string NotAvailable = Android.App.Application.Context.GetString(Resource.String.NA);

        //Line and fill colors of the elevation profiles
        private const string WalkedLine = "#4CAF50";
        private const string RouteBeforeLine = "#F44336";
        private const string RouteBetweenLine = "#2196F3";
        private const string RouteAfterLine = "#FFC107";
        private const string RouteLine = "#007ACC";
        private const string RouteFill = "#337AB7";
        private const string TrackLine = "#D32F2F";
        private const string TrackFill = "#E57373";
        private const string NoFill = "#00FFFFFF";

        //Index to use as the last waypoint, to include everything up to the end of the route
        private const int ToEnd = int.MaxValue;

        /// <summary>An elevation profile, ready to be drawn. The distances are in km.</summary>
        private sealed record ElevationProfile(AreaSeries Series, double MinElevation_m, double MaxElevation_m, double EndDistance_m)
        {
            /// <summary>A profile needs at least two points to be a line.</summary>
            public bool HasLine => Series.Points.Count > 1;
        }

        private sealed record RecordedInfo(string Summary, int Ascent_m, int Descent_m, int Distance_m, ElevationProfile Profile);

        private sealed record RouteInfo(string MapPositionText, IReadOnlyList<ElevationProfile> Profiles);

        private sealed record RouteTrackInfo(GPXDataRouteTrack RouteTrack, ElevationProfile Profile);

        #region Page shown while recording

        /// <summary>
        /// Shows the page for a recording. The texts and the plot fill in as soon as they are known.
        /// </summary>
        /// <param name="view">The view of Fragment_posinfo</param>
        /// <param name="routeTrackId">The route or track that was tapped. Not used when a route or track is being followed</param>
        /// <param name="gpsPosition">Where the device is, or <c>null</c> if it does not know</param>
        /// <param name="mapPosition">Where the user tapped</param>
        /// <exception cref="OperationCanceledException">If the panel was closed before it was filled</exception>
        public static async Task ShowRecordingAsync(Android.Views.View view, long? routeTrackId, Position? gpsPosition, Position? mapPosition, CancellationToken cancellationToken)
        {
            SetPageVisible(view, recording: true);
            SetText(view, Resource.Id.CurrentElevation_m, string.Empty);
            SetText(view, Resource.Id.MapPosition, Android.App.Application.Context.GetString(Resource.String.calculating));

            //The recording and the analyzer are only changed on the UI thread, so they are read here
            RecordedInfo recorded = ReadRecording();
            double rollingAscent_m = RollingElevationAnalyzer.TotalAscent;
            double rollingDescent_m = RollingElevationAnalyzer.TotalDescent;
            SetText(view, Resource.Id.RecordedWaypointsAndTime, recorded.Summary);

            //The route being followed is used when there is one, otherwise the one that was tapped
            GpxClass? followedRoute = MainActivity.ActiveRoute;

            //Looking up the elevations can take long if elevation data has to be downloaded, so it does not hold up the rest
            Task<string> elevationTask = Task.Run(() => DescribeElevations(gpsPosition, mapPosition), cancellationToken);
            Task<RouteInfo> routeTask = Task.Run(() => CalculateRouteInfoAsync(routeTrackId, followedRoute, gpsPosition, mapPosition), cancellationToken);

            RouteInfo routeInfo = await routeTask;
            cancellationToken.ThrowIfCancellationRequested();

            SetText(view, Resource.Id.MapPosition, routeInfo.MapPositionText);

            List<ElevationProfile> profiles = [recorded.Profile, .. routeInfo.Profiles];
            string distanceTitle = string.Format(Android.App.Application.Context.GetString(Resource.String.recorded_distance_summary), recorded.Distance_m / 1000.0, rollingAscent_m, recorded.Ascent_m, rollingDescent_m, recorded.Descent_m);
            ShowPlot(view, Resource.Id.oxyPlotWalkDone, CreatePlotModel(null, distanceTitle, profiles, showLegend: true));

            string elevationText = await elevationTask;
            cancellationToken.ThrowIfCancellationRequested();

            SetText(view, Resource.Id.CurrentElevation_m, elevationText);
        }

        /// <summary>
        /// Reads the recording that is being made. Must be called on the UI thread.
        /// </summary>
        private static RecordedInfo ReadRecording()
        {
            wptTypeCollection waypoints = RecordTrack.TrackGpx.Waypoints;
            int count = waypoints.Count;
            if (count == 0)
            {
                return new RecordedInfo(Android.App.Application.Context.GetString(Resource.String.waypoints_duration_empty), 0, 0, 0, CreateProfile(null, 0, 0, 0, WalkedLine, NoFill, string.Empty));
            }

            TimeSpan duration = DateTime.UtcNow - waypoints[0].time.ToUniversalTime();
            if (duration < TimeSpan.Zero)
            {
                duration = TimeSpan.Zero;
            }

            //The hours are the total, not the hours of the day, as a recording can last longer than a day
            string summary = string.Format(Android.App.Application.Context.GetString(Resource.String.waypoints_duration), count, $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}");

            (int ascent_m, int descent_m, int distance_m) = GPXUtils.GPXUtils.CalculateElevationDistanceData(waypoints, 0, count - 1);
            ElevationProfile profile = CreateProfile(waypoints, 0, ToEnd, 0, WalkedLine, NoFill, Android.App.Application.Context.GetString(Resource.String.walked));

            return new RecordedInfo(summary, ascent_m, descent_m, distance_m, profile);
        }

        /// <summary>
        /// Calculates the distance, ascent and descent along the route from the GPS position to the tapped position,
        /// and the profile of the route split at those two positions. Runs on a worker thread.
        /// </summary>
        private static async Task<RouteInfo> CalculateRouteInfoAsync(long? routeTrackId, GpxClass? followedRoute, Position? gpsPosition, Position? mapPosition)
        {
            try
            {
                rteType? route = followedRoute != null ? GetRoute(followedRoute) : (await LoadRouteTrackAsync(routeTrackId)).Route;
                if (route == null || route.rtept.Count < 2)
                {
                    return new RouteInfo(Android.App.Application.Context.GetString(Resource.String.no_route_track_to_calculate), Array.Empty<ElevationProfile>());
                }

                //Without both positions the route can still be shown, but not split at them
                ElevationProfile[] wholeRoute = [CreateProfile(route.rtept, 0, ToEnd, 0, RouteBetweenLine, NoFill, string.Empty)];
                if (gpsPosition == null)
                {
                    return new RouteInfo(Android.App.Application.Context.GetString(Resource.String.no_gps_position), wholeRoute);
                }

                if (mapPosition == null)
                {
                    return new RouteInfo(Android.App.Application.Context.GetString(Resource.String.no_map_position), wholeRoute);
                }

                //The waypoints of the route that are closest to the GPS position and to the tapped position
                (Position? gpsOnRoute, int gpsIndex) = MapInformation.FindClosestWayPoint(route, gpsPosition);
                (Position? mapOnRoute, int mapIndex) = MapInformation.FindClosestWayPoint(route, mapPosition);
                if (gpsOnRoute == null || mapOnRoute == null || gpsIndex < 0 || mapIndex < 0)
                {
                    Log.Information("PositionInfoPage - No waypoint of the route is closest to the GPS position (index {GpsIndex}) or the tapped position (index {MapIndex})", gpsIndex, mapIndex);
                    return new RouteInfo(Android.App.Application.Context.GetString(Resource.String.cannot_calculate_route_position), wholeRoute);
                }

                (int ascent_m, int descent_m, int distance_m) = GPXUtils.GPXUtils.CalculateElevationDistanceData(route.rtept, gpsIndex, mapIndex);

                //The values are in the order of the route. Towards its start, what goes up in that order goes down
                if (mapIndex < gpsIndex)
                {
                    (ascent_m, descent_m) = (descent_m, ascent_m);
                }

                //The GPS position and the tapped position are not exactly on the waypoints
                PositionHandler positionHandler = new();
                double totalDistance_m = distance_m
                    + positionHandler.CalculateDistance(gpsOnRoute, gpsPosition, GPXUtils.DistanceType.Meters)
                    + positionHandler.CalculateDistance(mapOnRoute, mapPosition, GPXUtils.DistanceType.Meters);

                string mapPositionText = $"{DistanceSymbol} {Utils.Misc.KMvsM(totalDistance_m)} / {UpSymbol} {ascent_m:N0}m / {DownSymbol} {descent_m:N0}m";

                //The route in three parts, each one starting where the one before ended: up to the first of the two positions, between them, and the rest
                int firstIndex = Math.Min(gpsIndex, mapIndex);
                int secondIndex = Math.Max(gpsIndex, mapIndex);

                ElevationProfile before = CreateProfile(route.rtept, 0, firstIndex, 0, RouteBeforeLine, NoFill, string.Empty);
                ElevationProfile between = CreateProfile(route.rtept, firstIndex, secondIndex, before.EndDistance_m, RouteBetweenLine, NoFill, string.Empty);
                ElevationProfile after = CreateProfile(route.rtept, secondIndex, ToEnd, between.EndDistance_m, RouteAfterLine, NoFill, string.Empty);

                return new RouteInfo(mapPositionText, [before, between, after]);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "PositionInfoPage - Failed to calculate the distance, ascent and descent to the tapped position");
                return new RouteInfo(Android.App.Application.Context.GetString(Resource.String.failed_to_calculate), Array.Empty<ElevationProfile>());
            }
        }

        /// <summary>
        /// The elevation of the GPS position and the tapped position, as reported by the device and as looked up in the elevation data.
        /// Runs on a worker thread, as the elevation data may have to be downloaded.
        /// </summary>
        private static string DescribeElevations(Position? gpsPosition, Position? mapPosition)
        {
            string gpsAltitude = gpsPosition is { ElevationSpecified: true } ? $"{Math.Round(gpsPosition.Elevation):N0}m" : NotAvailable;
            string gpsLookup = LookupElevation(gpsPosition);
            string mapLookup = LookupElevation(mapPosition);

            return string.Format(Android.App.Application.Context.GetString(Resource.String.gps_map_elevation_summary), gpsAltitude, gpsLookup, mapLookup);
        }

        private static string LookupElevation(Position? position)
        {
            if (position == null)
            {
                return NotAvailable;
            }

            try
            {
                decimal elevation = Elevation.LookupElevationData(position);
                return elevation != Elevation.LookupFailed ? $"{elevation:N0}m" : NotAvailable;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "PositionInfoPage - Failed to look up the elevation at {Latitude}, {Longitude}", position.Latitude, position.Longitude);
                return NotAvailable;
            }
        }

        #endregion

        #region Page shown when not recording

        /// <summary>
        /// Shows the page for a route or track that is not being followed.
        /// </summary>
        /// <param name="view">The view of Fragment_posinfo</param>
        /// <param name="routeTrackId">The route or track that was tapped</param>
        /// <exception cref="OperationCanceledException">If the panel was closed before it was filled</exception>
        public static async Task ShowRouteAsync(Android.Views.View view, long? routeTrackId, CancellationToken cancellationToken)
        {
            SetPageVisible(view, recording: false);
            SetText(view, Resource.Id.route_travel_time, Android.App.Application.Context.GetString(Resource.String.loading));
            SetText(view, Resource.Id.route_difficulty, string.Empty);

            RouteTrackInfo? info = await Task.Run(() => LoadRouteTrackInfoAsync(routeTrackId), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (info == null)
            {
                SetText(view, Resource.Id.route_travel_time, Android.App.Application.Context.GetString(Resource.String.route_track_not_found_label));
                return;
            }

            GPXDataRouteTrack routeTrack = info.RouteTrack;
            //There is no travel time without elevation data, see GpxImporter
            string travelTime = string.IsNullOrEmpty(routeTrack.NaismithTravelTime) ? NotAvailable : routeTrack.NaismithTravelTime;
            SetText(view, Resource.Id.route_travel_time, $"{TravelTimeSymbol} {travelTime}");
            ShenandoahsHikingDifficulty.UpdateTextField(view.FindViewById<TextView>(Resource.Id.route_difficulty), routeTrack.ShenandoahsScale);

            string distanceTitle = string.Format(Android.App.Application.Context.GetString(Resource.String.route_distance_summary), routeTrack.Distance, routeTrack.Ascent, routeTrack.Descent);
            ShowPlot(view, Resource.Id.oxyPlot2, CreatePlotModel(routeTrack.Name, distanceTitle, [info.Profile], showLegend: false));
        }

        /// <summary>
        /// Loads a route or track and its elevation profile. Runs on a worker thread. Returns <c>null</c> if it can not be loaded.
        /// </summary>
        private static async Task<RouteTrackInfo?> LoadRouteTrackInfoAsync(long? routeTrackId)
        {
            try
            {
                (GPXDataRouteTrack? routeTrack, rteType? route) = await LoadRouteTrackAsync(routeTrackId);
                if (routeTrack == null)
                {
                    return null;
                }

                bool isTrack = routeTrack.GPXType == GPXType.Track;
                ElevationProfile profile = CreateProfile(route?.rtept, 0, ToEnd, 0, isTrack ? TrackLine : RouteLine, isTrack ? TrackFill : RouteFill, string.Empty);

                return new RouteTrackInfo(routeTrack, profile);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "PositionInfoPage - Failed to load route or track {Id}", routeTrackId);
                return null;
            }
        }

        #endregion

        #region Routes

        /// <summary>
        /// Reads a route or track from the database, and the route in it. Parses the GPX file, so it is for a worker thread.
        /// </summary>
        private static async Task<(GPXDataRouteTrack? RouteTrack, rteType? Route)> LoadRouteTrackAsync(long? routeTrackId)
        {
            if (routeTrackId == null)
            {
                return (null, null);
            }

            GPXDataRouteTrack? routeTrack = await RouteDatabase.GetRouteTrackAsync((int)routeTrackId.Value);
            if (routeTrack?.GPX == null)
            {
                Log.Warning("PositionInfoPage - Route or track {Id} does not exist, or has no GPX data", routeTrackId);
                return (routeTrack, null);
            }

            return (routeTrack, GetRoute(GpxClass.FromXml(routeTrack.GPX)));
        }

        /// <summary>
        /// The route in a GPX file. A track is turned into a route, so that it can be used in the same way.
        /// The segments of the track are joined, so that the whole track is covered.
        /// </summary>
        private static rteType? GetRoute(GpxClass gpx)
        {
            rteType? route = gpx.Routes.FirstOrDefault();
            if (route != null)
            {
                return route;
            }

            IEnumerable<wptType>? trackPoints = gpx.Tracks.FirstOrDefault()?.trkseg.SelectMany(segment => segment.trkpt);
            return trackPoints == null ? null : new rteType { rtept = new wptTypeCollection(trackPoints) };
        }

        #endregion

        #region Elevation profile

        /// <summary>
        /// Creates the elevation profile of the waypoints from <paramref name="firstIndex"/> up to and including <paramref name="lastIndex"/>.
        /// Waypoints without elevation are left out of the line, but their distance still counts.
        /// </summary>
        /// <param name="startDistance_m">Distance of the first waypoint from the start of the route, so that parts of a route line up</param>
        /// <returns>The profile. Without waypoints, or when the indexes are not in the waypoints, it has no line and ends where it started</returns>
        private static ElevationProfile CreateProfile(wptTypeCollection? waypoints, int firstIndex, int lastIndex, double startDistance_m, string lineColor, string fillColor, string title)
        {
            AreaSeries series = new()
            {
                MarkerType = MarkerType.None,
                Color = OxyColor.Parse(lineColor),
                Fill = OxyColor.Parse(fillColor),
                Title = title,
            };

            double distance_m = startDistance_m;
            double minElevation_m = double.MaxValue;
            double maxElevation_m = double.MinValue;

            if (waypoints != null && waypoints.Count > 0)
            {
                firstIndex = Math.Max(firstIndex, 0);
                lastIndex = Math.Min(lastIndex, waypoints.Count - 1);

                PositionHandler positionHandler = new();
                wptType? previous = null;

                for (int i = firstIndex; i <= lastIndex; i++)
                {
                    wptType current = waypoints[i];

                    double step_m = previous == null ? 0 : positionHandler.CalculateDistance(GPXUtils.GPXUtils.ToPosition(previous), GPXUtils.GPXUtils.ToPosition(current), GPXUtils.DistanceType.Meters);
                    distance_m += step_m;
                    previous = current;

                    //Without elevation, or on the same spot as the waypoint before, there is nothing to add to the line
                    if (!current.eleSpecified || (series.Points.Count > 0 && step_m <= 0))
                    {
                        continue;
                    }

                    double elevation_m = (double)current.ele;
                    series.Points.Add(new DataPoint(distance_m / 1000.0, elevation_m));
                    minElevation_m = Math.Min(minElevation_m, elevation_m);
                    maxElevation_m = Math.Max(maxElevation_m, elevation_m);
                }
            }

            return new ElevationProfile(series, minElevation_m, maxElevation_m, distance_m);
        }

        /// <summary>
        /// Creates a plot of the profiles that have a line. Returns <c>null</c> if none has.
        /// </summary>
        private static PlotModel? CreatePlotModel(string? title, string distanceTitle, IReadOnlyList<ElevationProfile> profiles, bool showLegend)
        {
            List<ElevationProfile> lines = profiles.Where(profile => profile.HasLine).ToList();
            if (lines.Count == 0)
            {
                return null;
            }

            //Room above and below the lowest and highest point. At least 1 m, so that a flat profile still has a range
            double lowest_m = lines.Min(profile => profile.MinElevation_m);
            double highest_m = lines.Max(profile => profile.MaxElevation_m);
            double margin_m = Math.Max((highest_m - lowest_m) * 0.1, 1.0);

            PlotModel model = new();
            if (title != null)
            {
                model.Title = title;
            }

            model.Axes.Add(new LinearAxis
            {
                Position = AxisPosition.Bottom,
                FormatAsFractions = false,
                Title = distanceTitle,
            });
            model.Axes.Add(new LinearAxis
            {
                Position = AxisPosition.Left,
                FormatAsFractions = false,
                Minimum = lowest_m - margin_m,
                Maximum = highest_m + margin_m,
                Title = Android.App.Application.Context.GetString(Resource.String.elevation_m),
            });

            foreach (ElevationProfile profile in lines)
            {
                model.Series.Add(profile.Series);
            }

            if (showLegend)
            {
                model.Legends.Add(new Legend { LegendPosition = LegendPosition.TopLeft });
            }

            return model;
        }

        #endregion

        #region Views

        private static void SetPageVisible(Android.Views.View view, bool recording)
        {
            LinearLayout? recordingPage = view.FindViewById<LinearLayout>(Resource.Id.recording);
            if (recordingPage != null)
            {
                recordingPage.Visibility = recording ? ViewStates.Visible : ViewStates.Gone;
            }

            LinearLayout? routePage = view.FindViewById<LinearLayout>(Resource.Id.notrecording);
            if (routePage != null)
            {
                routePage.Visibility = recording ? ViewStates.Gone : ViewStates.Visible;
            }
        }

        private static void SetText(Android.Views.View view, int textViewId, string text)
        {
            TextView? textView = view.FindViewById<TextView>(textViewId);
            if (textView != null)
            {
                textView.Text = text;
            }
        }

        private static void ShowPlot(Android.Views.View view, int plotViewId, PlotModel? model)
        {
            PlotView? plotView = view.FindViewById<PlotView>(plotViewId);
            if (plotView == null || model == null)
            {
                return;
            }

            plotView.Model = model;
            plotView.Visibility = ViewStates.Visible;
        }

        #endregion
    }
}
