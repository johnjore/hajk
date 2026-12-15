
using Google.Android.Material.Navigation;
using GPXUtils;
using hajk.Data;
using hajk.Fragments;
using hajk.Location.WakeLock;
using hajk.Models;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Nts.Extensions;
using Mapsui.Projections;
using Mapsui.Styles;
using NetTopologySuite.Geometries;
using Serilog;
using SharpGPX;
using SharpGPX.Extensions.Topografix;
using SharpGPX.GPX1_1;
using System.Globalization;

namespace hajk
{
    /// <summary>
    /// Records the track that is being walked, keeps a checkpoint file so a recording survives a crash or a reboot,
    /// and warns when the user leaves the route or track that is being followed.
    /// <para>
    /// A recording is a "session". It starts with <see cref="StartRecording"/> and ends with <see cref="StopRecordingAsync"/>.
    /// While a session is paused, <see cref="IsSessionActive"/> is still true but <see cref="IsRecording"/> is false.
    /// </para>
    /// <para>
    /// Threading: the state of a session, the menu and the map are only changed on the main thread. Location updates are
    /// delivered there by <see cref="LocationForegroundService"/>, and the public methods move themselves to the main thread.
    /// Only the off-route check runs on a thread pool thread, and it only reads.
    /// The main thread must never block on the database, so every database call here is awaited.
    /// </para>
    /// </summary>
    internal static class RecordTrack
    {
        //Preference keys
        private const string RecordingTrackKey = "RecordingTrack";
        private const string RecordingIntervalKey = "freq";
        private const string DrawTrackKey = "DrawTrackOnGui";
        private const string OffRouteWarningKey = "EnableOffRouteWarning";
        private const string OffRouteDistanceKey = "OffTrackDistanceWarning_m";
        private const string OffRouteCheckIntervalKey = "freq_s_OffRoute";
        private const string OffRouteSnoozeKey = "OffTrackRouteSnooze_m";

        //Two points are needed for something that can be called a track
        private const int MinimumWaypointsToSave = 2;

        //The checkpoint file is written every n waypoints
        private const int CheckpointEveryWaypoints = 100;

        //Fixes that are worse than this are not recorded
        private const float MaxAccuracyMeters = 50f;
        private const double MaxSpeedMetersPerSecond = 10;
        internal static readonly TimeSpan MaxFixAge = TimeSpan.FromSeconds(10);

        //Fixes do not arrive at exactly the recording interval, so a fix that is slightly early is still used
        private static readonly TimeSpan IntervalTolerance = TimeSpan.FromMilliseconds(500);

        private static readonly object OffRouteLock = new();

        private static bool _sessionActive;
        private static System.Threading.Timer? _offRouteTimer;
        private static DateTime _offRouteSnoozedUntilUtc;   //No off-route checks before this moment. Only used on the main thread, like the timer
        private static List<wptType>? _followedPoints;      //All points of the route or track being followed, for the off-route check
        private static int _offRouteDialogShowing;          //1 while the off-route dialog is on screen
        private static SymbolStyle? _waypointStyle;

        /// <summary>
        /// The recording in progress. A new object replaces it when a recording ends, so a saved track never shares
        /// its waypoints with the next recording.
        /// </summary>
        public static GpxClass TrackGpx { get; private set; } = new();

        /// <summary>True from <see cref="StartRecording"/> until <see cref="StopRecordingAsync"/>, also while paused.</summary>
        public static bool IsSessionActive => _sessionActive;

        /// <summary>True while locations are added to the recording. False when paused or when there is no recording.</summary>
        public static bool IsRecording => Preferences.Get(RecordingTrackKey, false);

        private static bool DrawTrackOnMap => Preferences.Get(DrawTrackKey, Fragment_Preferences.DrawTrackOnGui_b);

        #region Start, pause, resume, stop

        /// <summary>
        /// Starts a recording. If a recording is paused it is resumed. If one is running, only the route being followed
        /// (<see cref="MainActivity.ActiveRoute"/>) is taken over, so nothing that was recorded is lost.
        /// </summary>
        public static void StartRecording()
        {
            if (!MainThread.IsMainThread)
            {
                MainThread.BeginInvokeOnMainThread(StartRecording);
                return;
            }

            try
            {
                if (!_sessionActive)
                {
                    BeginSession(new GpxClass());
                }

                Preferences.Set(RecordingTrackKey, true);

                //Keep recording when the device is idle in battery-save mode
                Alarms.Schedule();

                _followedPoints = GetFollowedPoints(MainActivity.ActiveRoute);
                RestartOffRouteTimer();

                if (MainActivity.ActiveRoute != null)
                {
                    //Route ID from the database, so a restored recording can find the route again
                    TrackGpx.Metadata.keywords = MainActivity.ActiveRoute.Metadata.keywords;
                }

                UpdateMenus(recording: true);
                SaveCheckpoint();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RecordTrack - StartRecording()");
            }
        }

        /// <summary>Stops adding locations to the recording. The recording itself is kept.</summary>
        public static void PauseRecording()
        {
            if (!MainThread.IsMainThread)
            {
                MainThread.BeginInvokeOnMainThread(PauseRecording);
                return;
            }

            if (!_sessionActive)
            {
                return;
            }

            Preferences.Set(RecordingTrackKey, false);
            Alarms.Cancel();
            UpdatePauseMenu(paused: true);
        }

        /// <summary>Continues a paused recording.</summary>
        public static void ResumeRecording()
        {
            if (!MainThread.IsMainThread)
            {
                MainThread.BeginInvokeOnMainThread(ResumeRecording);
                return;
            }

            if (!_sessionActive)
            {
                return;
            }

            Preferences.Set(RecordingTrackKey, true);
            Alarms.Schedule();
            UpdatePauseMenu(paused: false);
        }

        /// <summary>
        /// Ends the recording and asks if the track is to be saved. When the answer is No, the recording is discarded:
        /// it is dropped from memory and the checkpoint file is deleted. If the question could not be asked, or saving fails,
        /// the checkpoint file is kept, so the recording can be loaded the next time the app starts.
        /// </summary>
        /// <returns>True if the track was saved.</returns>
        public static async Task<bool> StopRecordingAsync()
        {
            if (!MainThread.IsMainThread)
            {
                return await MainThread.InvokeOnMainThreadAsync<bool>(StopRecordingAsync);
            }

            if (!_sessionActive)
            {
                return false;
            }

            //The recording is detached first, so a new recording can start while this one is being saved
            GpxClass recording = TrackGpx;
            EndSession();

            try
            {
                if (recording.Waypoints.Count < MinimumWaypointsToSave)
                {
                    Log.Information("RecordTrack - StopRecordingAsync() - {Count} waypoint(s) recorded, nothing to save", recording.Waypoints.Count);
                    DeleteCheckpoint();
                    return false;
                }

                MessageDialog dialog = new(Platform.CurrentActivity);
                MessageDialog.MessageResult answer = await dialog.ShowAsync(Platform.AppContext.GetString(Resource.String.track_title), Platform.AppContext.GetString(Resource.String.save_track_question), Android.Resource.Attribute.DialogIcon, false, MessageDialog.MessageResult.Yes, MessageDialog.MessageResult.No);
                if (answer == MessageDialog.MessageResult.No)
                {
                    Log.Information("RecordTrack - StopRecordingAsync() - The track is not saved, deleting the checkpoint file");
                    DeleteCheckpointIfIdle();
                    return false;
                }

                if (answer != MessageDialog.MessageResult.Yes)
                {
                    //The dialog could not be shown. Do not throw the recording away without an answer
                    Log.Warning("RecordTrack - StopRecordingAsync() - The dialog could not be shown, the checkpoint file is kept");
                    return false;
                }

                await SaveTrackAsync(recording);
                DeleteCheckpointIfIdle();

                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RecordTrack - StopRecordingAsync()");
                await new MessageDialog(Platform.CurrentActivity).ShowAsync(Platform.AppContext.GetString(Resource.String.track_title), Platform.AppContext.GetString(Resource.String.track_could_not_be_saved));
                return false;
            }
        }

        /// <summary>
        /// Called when the activity is destroyed. Recording stops with the location service, so what has been recorded is
        /// written to the checkpoint file and the alarm is cancelled. Without this the alarm would keep waking the device.
        /// </summary>
        public static void SuspendRecording()
        {
            if (!_sessionActive)
            {
                return;
            }

            try
            {
                SaveCheckpoint();
                Preferences.Set(RecordingTrackKey, false);
                Alarms.Cancel();

                _offRouteTimer?.Dispose();
                _offRouteTimer = null;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RecordTrack - SuspendRecording()");
            }
        }

        /// <summary>Starts a session with the given recording, which is empty for a new recording.</summary>
        private static void BeginSession(GpxClass recording)
        {
            TrackGpx = recording;
            _sessionActive = true;

            //Rebuild the elevation totals from what has been recorded already (a restored recording)
            RollingElevationAnalyzer.Initialize(smoothingWindow: 3, noiseBand: 0.35, minimumGain: 4.0);
            foreach (wptType waypoint in recording.Waypoints.Where(point => point.eleSpecified))
            {
                RollingElevationAnalyzer.AddElevation(GetRawElevation(waypoint));
            }

            if (recording.Waypoints.Count > 0 && DrawTrackOnMap)
            {
                DrawWholeTrack();
            }
            else
            {
                //Whatever is drawn belongs to an earlier recording
                ClearTrackDrawing();
            }
        }

        /// <summary>Ends the session without saving anything. Also used to start from a clean state.</summary>
        private static void EndSession()
        {
            Preferences.Set(RecordingTrackKey, false);
            Alarms.Cancel();

            _offRouteTimer?.Dispose();
            _offRouteTimer = null;
            _followedPoints = null;

            MainActivity.ActiveRoute = null;
            TrackGpx = new GpxClass();
            _sessionActive = false;

            UpdateMenus(recording: false);
        }

        #endregion

        #region Recording locations

        /// <summary>
        /// Adds a location to the recording when it is time for the next one and the fix is good enough.
        /// Called by <see cref="LocationForegroundService"/> for every location update.
        /// </summary>
        public static void OnLocationChanged(Android.Locations.Location? location)
        {
            if (location == null || !_sessionActive || !IsRecording)
            {
                return;
            }

            if (!MainThread.IsMainThread)
            {
                MainThread.BeginInvokeOnMainThread(() => OnLocationChanged(location));
                return;
            }

            try
            {
                wptTypeCollection waypoints = TrackGpx.Waypoints;
                wptType? previous = waypoints.LastOrDefault();
                DateTime fixTime = DateTimeOffset.FromUnixTimeMilliseconds(location.Time).UtcDateTime;

                //Wait for the recording interval, except for the first two points and when an alarm woke the device for this fix
                if (previous != null && waypoints.Count >= 2 && !Alarms.WaitingForLocation)
                {
                    TimeSpan interval = TimeSpan.FromSeconds(Utils.Misc.GetIntPreference(RecordingIntervalKey, Fragment_Preferences.freq_s, 1));
                    if (fixTime - previous.time.ToUniversalTime() < interval - IntervalTolerance)
                    {
                        return;
                    }
                }

                if (DateTime.UtcNow - fixTime > MaxFixAge)
                {
                    Log.Debug("RecordTrack - Discarding location, too old: {FixTime}", fixTime);
                    return;
                }

                if (location.HasAccuracy && location.Accuracy > MaxAccuracyMeters)
                {
                    Log.Debug("RecordTrack - Discarding location, insufficient accuracy: {Accuracy:N2}", location.Accuracy);
                    return;
                }

                if (location.HasSpeed && location.Speed > MaxSpeedMetersPerSecond)
                {
                    Log.Debug("RecordTrack - Discarding location, speed too great for walking: {Speed:N2}", location.Speed);
                    return;
                }

                wptType waypoint = new()
                {
                    lat = (decimal)location.Latitude,
                    lon = (decimal)location.Longitude,
                    time = fixTime,
                    timeSpecified = true,
                };

                //Is it possible to have covered the distance in the time that has passed?
                if (previous != null)
                {
                    TimeSpan elapsed = fixTime - previous.time.ToUniversalTime();
                    if (elapsed <= TimeSpan.Zero)
                    {
                        Log.Debug("RecordTrack - Discarding location, it is not newer than the previous one");
                        return;
                    }

                    double distance_m = new PositionHandler().CalculateDistance(ToPosition(previous), ToPosition(waypoint), DistanceType.Meters);
                    double speed = distance_m / elapsed.TotalSeconds;
                    if (speed > MaxSpeedMetersPerSecond)
                    {
                        Log.Debug("RecordTrack - Discarding location, speed too great for walking: {Speed:N2} ({Distance}m in {Seconds}s)", speed, distance_m, elapsed.TotalSeconds);
                        return;
                    }
                }

                //Only recorded fixes are given to the elevation analyzer, or the totals would count the ones that were discarded
                if (location.HasAltitude)
                {
                    waypoint.ele = (decimal)RollingElevationAnalyzer.AddElevation(location.Altitude);    //Smoothed
                    waypoint.eleSpecified = true;
                    waypoint.cmt = location.Altitude.ToString(CultureInfo.InvariantCulture);              //Raw elevation from the GPS
                }
                else if (previous != null)
                {
                    //No elevation from this fix. Keep the previous value, so there is no jump, but do not claim it was specified
                    waypoint.ele = previous.ele;
                }

                waypoints.Add(waypoint);
                Log.Debug("RecordTrack - The recording has {Count} waypoints", waypoints.Count);

                if (waypoints.Count % CheckpointEveryWaypoints == 0)
                {
                    SaveCheckpoint();
                }

                if (DrawTrackOnMap)
                {
                    DrawLatestWaypoint();
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RecordTrack - OnLocationChanged()");
            }
        }

        private static double GetRawElevation(wptType waypoint)
        {
            return double.TryParse(waypoint.cmt, NumberStyles.Float, CultureInfo.InvariantCulture, out double raw) ? raw : (double)waypoint.ele;
        }

        private static GPXUtils.Position ToPosition(wptType waypoint)
        {
            return new GPXUtils.Position((double)waypoint.lat, (double)waypoint.lon, 0, false, null);
        }

        private static double CalculateDistanceMeters(IReadOnlyList<wptType> waypoints)
        {
            PositionHandler handler = new();
            double distance_m = 0;

            for (int i = 1; i < waypoints.Count; i++)
            {
                distance_m += handler.CalculateDistance(ToPosition(waypoints[i - 1]), ToPosition(waypoints[i]), DistanceType.Meters);
            }

            return distance_m;
        }

        #endregion

        #region Save the track

        private static async Task SaveTrackAsync(GpxClass recording)
        {
            string name = DateTime.Now.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);
            string appName = Platform.AppContext.Resources?.GetString(Resource.String.app_name) ?? "walkabout";
            string description = Platform.AppContext.GetString(Resource.String.Track_generated_by_walkabout);

            GpxClass track = new()
            {
                Metadata = new metadataType()
                {
                    author = new personType(appName),
                    name = name, //TODO: The name of the route that was followed, or a name picked by the user
                    desc = description,
                },
            };

            track.Tracks.Add(new trkType()
            {
                name = name,
                trkseg = new trksegTypeCollection().AddItem(
                    new trksegType()
                    {
                        trkpt = recording.Waypoints,
                    })
            });
            track.Metadata.bounds = track.GetBounds();

            float distance_km = (float)(CalculateDistanceMeters(recording.Waypoints) / 1000.0);
            (int ascent, int descent) = Elevation.CalculateAscentDescent(track.Tracks[0]);
            (int hours, int minutes) = Naismith.CalculateTime(distance_km, Fragment_Preferences.naismith_speed_kmh, ascent, descent);

            string? thumbnail = await DisplayMapItems.CreateThumbnailAsync(GPXType.Track, track);

            wptType start = recording.Waypoints[0];
            GPXDataRouteTrack routeTrack = new()
            {
                GPXType = GPXType.Track,
                Name = name,
                Distance = distance_km,
                Ascent = ascent,
                Descent = descent,
                Description = description,
                GPX = track.ToXml(),
                ImageBase64String = thumbnail,
                ShenandoahsScale = ShenandoahsHikingDifficulty.CalculateScale(distance_km, ascent),
                NaismithTravelTime = $"{hours:D2}:{minutes:D2}",
                GPXStartLocation = $"{start.lat.ToString(CultureInfo.InvariantCulture)},{start.lon.ToString(CultureInfo.InvariantCulture)}",
            };

            await RouteDatabase.SaveRouteTrackAsync(routeTrack);
        }

        #endregion

        #region Checkpoint

        /// <summary>
        /// Writes the recording to the checkpoint file. The file is replaced in one step, so a crash while writing cannot
        /// destroy the previous checkpoint. Does nothing when there is no recording.
        /// </summary>
        public static void SaveCheckpoint()
        {
            if (!_sessionActive)
            {
                return;
            }

            try
            {
                string temporaryFile = Fragment_Preferences.CheckpointGPX + ".tmp";
                TrackGpx.ToFile(temporaryFile);
                File.Move(temporaryFile, Fragment_Preferences.CheckpointGPX, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RecordTrack - SaveCheckpoint() - Failed to save '{File}'", Fragment_Preferences.CheckpointGPX);
            }
        }

        /// <summary>Deletes the checkpoint file of a recording that has ended, unless a new recording has started and owns it now.</summary>
        private static void DeleteCheckpointIfIdle()
        {
            if (!_sessionActive)
            {
                DeleteCheckpoint();
            }
        }

        private static void DeleteCheckpoint()
        {
            try
            {
                Log.Debug("RecordTrack - Deleting the checkpoint file");
                File.Delete(Fragment_Preferences.CheckpointGPX);
                File.Delete(Fragment_Preferences.CheckpointGPX + ".tmp");
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "RecordTrack - Failed to delete the checkpoint file");
            }
        }

        /// <summary>
        /// Called when the app starts. Offers to continue the recording that was in progress when the app ended.
        /// Await it, or start it without waiting: it returns when the user has answered and the recording is restored.
        /// </summary>
        public static async Task RestoreCheckpointAsync()
        {
            try
            {
                //The activity is new, so its menu and map do not match a recording of an earlier activity
                await MainThread.InvokeOnMainThreadAsync(EndSession);

                string file = Fragment_Preferences.CheckpointGPX;
                if (!File.Exists(file))
                {
                    return;
                }

                //Everything slow is done here, off the UI thread, which must never block on the database
                GpxClass checkpoint = GpxClass.FromXml(await File.ReadAllTextAsync(file));
                if (checkpoint.Waypoints.Count == 0)
                {
                    Log.Information("RecordTrack - RestoreCheckpointAsync() - The checkpoint file has no waypoints");
                    DeleteCheckpoint();
                    return;
                }

                MessageDialog.MessageResult answer = await new MessageDialog(Platform.CurrentActivity).ShowAsync(Platform.AppContext.GetString(Resource.String.recording_title), Platform.AppContext.GetString(Resource.String.load_checkpoint_file_question), Android.Resource.Attribute.DialogIcon, false, MessageDialog.MessageResult.Yes, MessageDialog.MessageResult.No);
                if (answer == MessageDialog.MessageResult.No)
                {
                    DeleteCheckpoint();
                    return;
                }

                if (answer != MessageDialog.MessageResult.Yes)
                {
                    Log.Warning("RecordTrack - RestoreCheckpointAsync() - The dialog could not be shown. The checkpoint file is kept");
                    return;
                }

                GPXDataRouteTrack? followedRoute = null;
                GpxClass? followedGpx = null;
                if (int.TryParse(checkpoint.Metadata.keywords, out int routeId) && routeId >= 0)
                {
                    followedRoute = await RouteDatabase.GetRouteTrackAsync(routeId);
                    if (followedRoute?.GPX != null)
                    {
                        followedGpx = GpxClass.FromXml(followedRoute.GPX);
                    }
                }

                await MainThread.InvokeOnMainThreadAsync(() => ResumeFromCheckpoint(checkpoint, followedRoute, followedGpx));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RecordTrack - RestoreCheckpointAsync() - Failed to resume from the checkpoint file");
            }
        }

        private static void ResumeFromCheckpoint(GpxClass checkpoint, GPXDataRouteTrack? followedRoute, GpxClass? followedGpx)
        {
            if (followedRoute != null && followedGpx != null)
            {
                Log.Debug("RecordTrack - Adding the route being followed to the map");
                DisplayMapItems.AddRouteTrackToMap(followedRoute, false, followedRoute.Name + "|" + followedRoute.Id, false);

                MainActivity.ActiveRoute = followedGpx;
                MainActivity.ActiveRoute.Metadata.keywords = followedRoute.Id.ToString();
            }

            BeginSession(checkpoint);
            DisplayMapItems.ZoomToGpx(checkpoint);
            StartRecording();
        }

        #endregion

        #region Map and menus

        private static GenericCollectionLayer<List<IFeature>>? FindTrackLayer()
        {
            return Fragment_map.Map.Layers.FindLayer(Fragment_Preferences.Layer_Track).FirstOrDefault() as GenericCollectionLayer<List<IFeature>>;
        }

        private static GenericCollectionLayer<List<IFeature>> AddTrackLayer()
        {
            GenericCollectionLayer<List<IFeature>> layer = new()
            {
                Name = Fragment_Preferences.Layer_Track,
                Tag = Fragment_Preferences.Layer_Track,
                Style = DisplayMapItems.CreateStyle("Red"),
            };

            Fragment_map.Map.Layers.Add(layer);
            return layer;
        }

        private static void ClearTrackDrawing()
        {
            GenericCollectionLayer<List<IFeature>>? layer = FindTrackLayer();
            if (layer != null)
            {
                layer.Features.Clear();
                layer.DataHasChanged();
            }
        }

        /// <summary>Draws every waypoint of the recording. Used for a restored recording, and when the layer was removed from the map.</summary>
        private static void DrawWholeTrack()
        {
            GenericCollectionLayer<List<IFeature>> layer = FindTrackLayer() ?? AddTrackLayer();
            layer.Features.Clear();

            wptTypeCollection waypoints = TrackGpx.Waypoints;
            for (int i = 0; i < waypoints.Count; i++)
            {
                AddWaypointFeatures(layer, i > 0 ? waypoints[i - 1] : null, waypoints[i]);
            }

            layer.DataHasChanged();
        }

        /// <summary>Draws the waypoint that was recorded last, and the line to it from the one before.</summary>
        private static void DrawLatestWaypoint()
        {
            GenericCollectionLayer<List<IFeature>>? layer = FindTrackLayer();
            if (layer == null)
            {
                //The layer is not on the map (yet), for example after the map was cleared. Draw everything
                DrawWholeTrack();
                return;
            }

            wptTypeCollection waypoints = TrackGpx.Waypoints;
            int last = waypoints.Count - 1;
            AddWaypointFeatures(layer, last > 0 ? waypoints[last - 1] : null, waypoints[last]);
            layer.DataHasChanged();
        }

        private static void AddWaypointFeatures(GenericCollectionLayer<List<IFeature>> layer, wptType? previous, wptType current)
        {
            var currentPoint = SphericalMercator.FromLonLat((double)current.lon, (double)current.lat).ToCoordinate();

            //Line from the previous waypoint
            if (previous != null)
            {
                var previousPoint = SphericalMercator.FromLonLat((double)previous.lon, (double)previous.lat).ToCoordinate();
                layer.Features.Add(new GeometryFeature
                {
                    Geometry = new LineString([previousPoint, currentPoint])
                });
            }

            //The waypoint
            var feature = new GeometryFeature { Geometry = currentPoint.ToPoint() };
            feature.Styles.Add(_waypointStyle ??= CreateWaypointStyle());
            layer.Features.Add(feature);
        }

        private static SymbolStyle CreateWaypointStyle()
        {
            return new SymbolStyle
            {
                SymbolScale = 0.7f,
                MaxVisible = 3.0f,
                MinVisible = 0.0f,
                RotateWithMap = true,
                SymbolRotation = 0,
                SymbolType = SymbolType.Ellipse,
                Fill = new Mapsui.Styles.Brush { FillStyle = FillStyle.Hollow, Color = Mapsui.Styles.Color.Transparent, Background = Mapsui.Styles.Color.Transparent },
                Outline = new Pen { Color = Mapsui.Styles.Color.Red, Width = 1.0f },
            };
        }

        private static void UpdateMenus(bool recording)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    var activity = Platform.CurrentActivity;
                    if (activity == null)
                    {
                        return;
                    }

                    if (recording)
                    {
                        activity.FindViewById<AndroidX.AppCompat.Widget.Toolbar>(Resource.Id.toolbar)?.Menu?.FindItem(Resource.Id.action_clearmap)?.SetEnabled(true);
                    }

                    NavigationView? nav = activity.FindViewById<NavigationView>(Resource.Id.nav_view);
                    nav?.Menu?.FindItem(Resource.Id.nav_recordtrack)?.SetTitle(recording ? Resource.String.Stop_Recording : Resource.String.Record_Track);
                    nav?.Menu?.FindItem(Resource.Id.nav_PauseResumeRecordTrack)?.SetTitle(Resource.String.PauseRecord_Track)?.SetEnabled(recording);
                    nav?.Invalidate();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "RecordTrack - UpdateMenus()");
                }
            });
        }

        private static void UpdatePauseMenu(bool paused)
        {
            try
            {
                NavigationView? nav = Platform.CurrentActivity?.FindViewById<NavigationView>(Resource.Id.nav_view);
                nav?.Menu?.FindItem(Resource.Id.nav_PauseResumeRecordTrack)?.SetTitle(paused ? Resource.String.ResumeRecord_Track : Resource.String.PauseRecord_Track);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RecordTrack - UpdatePauseMenu()");
            }
        }

        #endregion

        #region Off-route warning

        /// <summary>All points of the route, or the track, that is being followed. Null if there are none.</summary>
        private static List<wptType>? GetFollowedPoints(GpxClass? gpx)
        {
            if (gpx == null)
            {
                return null;
            }

            rteType? route = gpx.Routes.FirstOrDefault();
            List<wptType> points = route != null
                ? route.rtept.ToList()
                : gpx.Tracks.SelectMany(track => track.trkseg).SelectMany(segment => segment.trkpt).ToList();

            return points.Count > 0 ? points : null;
        }

        private static void RestartOffRouteTimer()
        {
            _offRouteTimer?.Dispose();
            _offRouteTimer = null;

            if (_followedPoints == null)
            {
                return;
            }

            _offRouteSnoozedUntilUtc = DateTime.MinValue;
            _offRouteTimer = new System.Threading.Timer(CheckOffRoute, null, TimeSpan.Zero, GetOffRouteCheckInterval());
        }

        private static TimeSpan GetOffRouteCheckInterval()
        {
            return TimeSpan.FromSeconds(Utils.Misc.GetIntPreference(OffRouteCheckIntervalKey, Fragment_Preferences.freq_OffRoute_s, 1));
        }

        /// <summary>
        /// Called when a setting is changed. The off-route timer got the check interval that was set when it was created,
        /// so a new interval has to be given to it here. Other settings are ignored.
        /// </summary>
        internal static void OnSettingChanged(string? key)
        {
            if (key != OffRouteCheckIntervalKey)
            {
                return;
            }

            try
            {
                if (_offRouteTimer == null)
                {
                    return;
                }

                //A snooze that is running is kept. Otherwise the next check is one new interval from now
                TimeSpan interval = GetOffRouteCheckInterval();
                TimeSpan snoozeLeft = _offRouteSnoozedUntilUtc - DateTime.UtcNow;
                _offRouteTimer.Change(snoozeLeft > TimeSpan.Zero ? snoozeLeft : interval, interval);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RecordTrack - OnSettingChanged()");
            }
        }

        /// <summary>Runs on a thread pool thread. Warns when the current location is further from the route than allowed.</summary>
        private static void CheckOffRoute(object? state)
        {
            //A check that takes longer than the interval must not run twice at the same time
            if (!Monitor.TryEnter(OffRouteLock))
            {
                return;
            }

            try
            {
                if (!Preferences.Get(OffRouteWarningKey, Fragment_Preferences.EnableOffRouteWarning))
                {
                    return;
                }

                List<wptType>? route = _followedPoints;
                Android.Locations.Location? fix = LocationForegroundService.GetLocation();
                if (route == null || fix == null)
                {
                    return;
                }

                GPXUtils.Position here = new(fix.Latitude, fix.Longitude, 0, false, null);
                int maxDistance_m = Utils.Misc.GetIntPreference(OffRouteDistanceKey, Fragment_Preferences.OffTrackDistanceWarning_m, 1);

                if (IsOnRoute(route, here, maxDistance_m))
                {
                    return;
                }

                Log.Debug("RecordTrack - CheckOffRoute() - More than {Distance}m from the route", maxDistance_m);
                WarnOffRoute();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RecordTrack - CheckOffRoute()");
            }
            finally
            {
                Monitor.Exit(OffRouteLock);
            }
        }

        /// <summary>True if the position is within the distance of a point of the route, or of a line between two points.</summary>
        private static bool IsOnRoute(List<wptType> points, GPXUtils.Position position, double maxDistance_m)
        {
            foreach (wptType point in points)
            {
                if (CrossTrackCalculations.CalculateDistance(point, position) <= maxDistance_m)
                {
                    return true;
                }
            }

            //Points can be further apart than the allowed distance
            for (int i = 1; i < points.Count; i++)
            {
                if (IsNearLine(points[i - 1], points[i], position, maxDistance_m))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsNearLine(wptType a, wptType b, GPXUtils.Position position, double maxDistance_m)
        {
            Tuple<double[], double> crossTrack = CrossTrackCalculations.CalculateCrossTrackDistance(a, b, position);
            double crossTrackDistance_m = crossTrack.Item2;

            //Not a number when a and b are the same point, and then there is no line
            if (double.IsNaN(crossTrackDistance_m) || crossTrackDistance_m > maxDistance_m)
            {
                return false;
            }

            //The cross track distance is to the whole great circle through a and b. The closest point must be between them
            GPXUtils.Position closest = CrossTrackCalculations.CalculateCrossTrackPosition(a, b, position, crossTrack.Item1);
            double ab_m = CrossTrackCalculations.CalculateDistance(a, b);

            return CrossTrackCalculations.CalculateDistance(a, closest) <= ab_m
                && CrossTrackCalculations.CalculateDistance(b, closest) <= ab_m;
        }

        private static void WarnOffRoute()
        {
            //One dialog at a time. The phone vibrates at every check for as long as the user is off the route
            if (Interlocked.CompareExchange(ref _offRouteDialogShowing, 1, 0) == 0)
            {
                MainThread.BeginInvokeOnMainThread(async () =>
                {
                    try
                    {
                        int snooze_m = Utils.Misc.GetIntPreference(OffRouteSnoozeKey, Fragment_Preferences.OffRouteSnooze_m, 1);

                        var resources = Platform.CurrentActivity?.Resources;
                        string title = resources?.GetString(Resource.String.OffRouteAlarm) ?? string.Empty;
                        string message = resources?.GetString(Resource.String.IgnoreAlarmFor) + " " + snooze_m + " " + resources?.GetString(Resource.String.Minutes);

                        MessageDialog.MessageResult answer = await new MessageDialog(Platform.CurrentActivity).ShowAsync(title, message, Android.Resource.Attribute.DialogIcon, false, MessageDialog.MessageResult.Yes, MessageDialog.MessageResult.No);
                        if (answer == MessageDialog.MessageResult.Yes)
                        {
                            SnoozeOffRouteChecks(snooze_m);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "RecordTrack - WarnOffRoute()");
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _offRouteDialogShowing, 0);
                    }
                });
            }

            try
            {
                Vibration.Vibrate(TimeSpan.FromSeconds(3));
            }
            catch (FeatureNotSupportedException ex)
            {
                Log.Debug(ex, "RecordTrack - Vibrate is not supported on this device");
            }
        }

        /// <summary>No off-route checks for the given time. The checks after that are at the normal interval.</summary>
        private static void SnoozeOffRouteChecks(int minutes)
        {
            _offRouteSnoozedUntilUtc = DateTime.UtcNow.AddMinutes(minutes);
            _offRouteTimer?.Change(TimeSpan.FromMinutes(minutes), GetOffRouteCheckInterval());
        }

        #endregion
    }
}
