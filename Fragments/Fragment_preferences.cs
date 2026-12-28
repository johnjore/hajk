using Android.App;
using Android.Content;
using Android.OS;
using Android.Views;
using AndroidX.DocumentFile.Provider;
using AndroidX.Preference;
using Google.Android.Material.FloatingActionButton;
using hajk.Fragments;
using hajk.Location.WakeLock;
using hajk.Models;
using Serilog;

namespace hajk
{
    public class Fragment_Preferences : PreferenceFragmentCompat, ISharedPreferencesOnSharedPreferenceChangeListener
    {
        //Fragment names
        public const string Fragment_Map = "Fragment_Map";
        public const string Fragment_GPX = "Fragment_GPX";
        public const string Fragment_Settings = "Fragment_Settings";
        public const string Fragment_RouteEditor = "route-editor";      //Page that is open over the route/track list
        public const string Fragment_3DViewer = "gpx-3d";               //Page that is open over the route/track list
        public const string Fragment_Dialog = "dialog";                 //Tag of the dialog that is shown on top of the screen
        public const string Fragment_PosInfo = "Fragment_posinfo";      //Tag of the panel with information about the tapped route or track

        //Mapsui Layer Names
        public const string Layer_Poi = "Poi";
        public const string Layer_Route = "Route";
        public const string Layer_Track = "Track";

        //GeoTiff
        public const string COGGeoTiffServer = "https://s3.amazonaws.com/elevation-tiles-prod/v2/geotiff/"; //V2 of Cloud Optimized GeoTiff Server
        public static readonly int Elevation_Tile_Zoom = 14;            //Best AWS bucket has
        public static readonly double ElevationDistanceLookup = 90.0;   //Add additional waypoints every n meters

        //Settings
        public static readonly int freq_s = 5;                          //How often do we get/save current position for track recordings
        public static readonly bool DrawTrackOnGui_b = true;            //Draw recorded track on screen, or not
        public static readonly bool EnableOffRouteWarning = true;       //Enable warning if Off-Route
        public static readonly int OffTrackDistanceWarning_m = 100;     //Warn if distance from route is greater than n meters
        public static readonly int freq_OffRoute_s = 60;                //How often to check if OffRoute
        public static readonly int OffRouteSnooze_m = 5;                //Default alarm snooze in minutes
        public static readonly bool DrawPOIonGui_b = true;              //Draw POI on GUI at Startup
        public static readonly bool DrawTracksOnGui_b = true;           //Draw Tracks on GUI at Startup
        public static readonly bool DisableMapRotate_b = false;         //Disable Map Rotate. Lock North up
        public static readonly int KeepNBackups = 10;                   //Backup copies to keep
        public static readonly bool EnableBackupAtStartup = true;       //Enable backup when starting app (once per day)
        public static readonly bool EnableWakeLock = true;              //Enable the usage of wakelock to get GPS data?
        public const string EnableLogKey = "EnableLog";                 //Preference key of the "Enable log" setting
        public const string TrackLocationKey = "TrackLocation";         //Preference key: the map follows the current location
#if DEBUG
        public static readonly bool EnableLog = true;                   //Send log messages to Sentry. On by default in DEBUG builds
#else
        public static readonly bool EnableLog = false;                  //Send log messages to Sentry. Off by default in PROD builds
#endif
        public const int WakeLockInterval = 300;                        //How long before each wakelock requests

        //GPX Routes / Tracks Sorting Values
        public static readonly SortOrder GPXSortingOrder = SortOrder.Ascending; //Sort list in ascending or descending order
        public static readonly string[] SortByOrder = [                //GPX Sorting Options - Do NOT change the order
            Android.App.Application.Context.GetString(Resource.String.sort_ascending),
            Android.App.Application.Context.GetString(Resource.String.sort_descending)];
        public static readonly int GPXSortingChoice = 0;                //Default sorting option for GPX routes/tracks
        public static readonly string[] SortByOptions = [               //GPX Sorting Options - Do NOT change the order
            Android.App.Application.Context.GetString(Resource.String.sort_distance_from_here),
            Android.App.Application.Context.GetString(Resource.String.sort_date_added),
            Android.App.Application.Context.GetString(Resource.String.sort_name),
            Android.App.Application.Context.GetString(Resource.String.sort_route_track_length),
            Android.App.Application.Context.GetString(Resource.String.sort_shenandoah_rating),
            Android.App.Application.Context.GetString(Resource.String.sort_ascent),
            Android.App.Application.Context.GetString(Resource.String.sort_naismith_travel_time)];

        //Runtime only
        public const string POIDB = "POI.db3";                          //Database to store all POI (WayPoints)
        public const string RouteDB = "Routes.db3";                     //Database to store all routes
        public const string SavedSettings = "SavedSettings.json";       //Saved Application Settings / Preferences
        public const string logFile = "walkabout_.txt";                 //Log file
        public const string GeoTiffFolder = "GeoTiff";                  //Folder for all GeoTiff Files
        public const string TileLayerName = "OSM";                      //Name of Tilelayer
        public const string SatelliteLayerName = "Satellite";           //Name of the tile layer of the satellite imagery
        public static readonly string rootPath = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Personal);
        public static readonly string LiveData = rootPath + "/" + "LiveData";   //Live Data
        public static readonly string Backups = rootPath + "/" + "Backups";                 //Working folder Backups
        public static readonly string MapFolder = LiveData + "/" + "MapTiles";              //Folder to store offline tiles (one file per MapSource)
        public static readonly string CheckpointGPX = LiveData + "/" + "Checkpoint.gpx";    //Checkpoint file for GPX recordings
        //Folder for sharing files - Cleaned up app at startup. Must be "Sharing" below the app's files folder: that is what the file provider hands out (Resources/Xml/file_paths.xml).
        //Not below rootPath, as the Personal folder is not the files folder on every device (on some it is the "Documents" folder in it)
        public static readonly string ShareFolder = Path.Combine(Android.App.Application.Context.FilesDir?.AbsolutePath ?? rootPath, "Sharing");

        public const int MinZoom = 0;                                   //MinZoom level to use
        public const int MaxZoom = 16;                                  //MaxZoom level to use
        public const int LocationTimer = 1000;                          //How often new LocationData is provided (ms)
        public const int LocationDistance = 0;                          //Minimum distance for new LocationData
        public static readonly int OfflineMaxAge = 90;                  //Don't refresh tiles until this threshold in days

        //Startup, camera and log upload
        public static readonly TimeSpan CacheDatabaseTimeout = TimeSpan.FromSeconds(30);   //How long the startup backup waits for the tile cache database, before it is skipped until the next start
        public const long MaxSentryAttachmentBytes = 20 * 1024 * 1024;  //Log files of this size or larger are not attached when uploading log files
        public const string SentryDsnPlaceholder = "__SENTRY_DSN__";    //Sentry DSN in Resources/values/secrets.xml of a build that was not given one. azure-pipelines.yml replaces it
        public const string StillImageCameraAction = "android.media.action.STILL_IMAGE_CAMERA"; //Opens the camera app

        //Location Service
        public const int SERVICE_RUNNING_NOTIFICATION_ID = 11000;
        public const string NOTIFICATION_CHANNEL_ID = "no.jore.walkabout";
        public static readonly string channelName = Android.App.Application.Context.GetString(Resource.String.location_service_channel_name);
        public const string SERVICE_STARTED_KEY = "has_service_been_started";
        public const string ACTION_START_SERVICE = "walkabout.action.START_SERVICE";
        public const string ACTION_STOP_SERVICE = "walkabout.action.STOP_SERVICE";
        public const string ACTION_MAIN_ACTIVITY = "walkabout.action.MAIN_ACTIVITY";

        //Tile / MapSources
        public const string TileBrowseSource = TileCache.OpenStreetMapSourceName;   //Default Tile Server
        public const string SatelliteBrowseSource = TileCache.EoxCloudlessSourceName;                //Default satellite imagery provider

        public static readonly List<MapSource> SatelliteSources = [
            //EOX has tiles up to zoom level 14, and a new layer every year. Sentinel-2 has a resolution of 10 m, which is what zoom level 14 shows
            new MapSource(TileCache.EoxCloudlessSourceName, @"https://tiles.maps.eox.at/wmts/1.0.0/s2cloudless-2025_3857/default/g/{z}/{y}/{x}.jpg", "", DefaultKeyResourceId: Resource.String.DefaultSatellite_EOXCloudless, DisplayNameResourceId: Resource.String.satellite_source_eox_cloudless, MaxZoom: 14),
            new MapSource(TileCache.CopernicusSourceName, @"https://sh.dataspace.copernicus.eu/api/v1/process", "", DefaultKeyResourceId: Resource.String.DefaultSatellite_CopernicusSentinel, DisplayNameResourceId: Resource.String.satellite_source_copernicus, MaxZoom: 14),
            new MapSource(TileCache.MapboxSourceName, @"https://api.mapbox.com/v4/mapbox.satellite/{z}/{x}/{y}.jpg90?access_token=", "MapboxToken", DefaultKeyResourceId: Resource.String.DefaultSatellite_Mapbox, DisplayNameResourceId: Resource.String.map_source_mapbox),
            new MapSource(TileCache.CustomSourceName, "CustomSatelliteURL", "CustomSatelliteToken", DefaultKeyResourceId: Resource.String.DefaultSatellite_Custom, DisplayNameResourceId: Resource.String.map_source_custom),
        ];

        public static readonly List<MapSource> MapSources = [
            new MapSource(TileCache.OpenStreetMapSourceName, @"https://{s}.tile.openstreetmap.org/{z}/{x}/{y}.png", "", DefaultKeyResourceId: Resource.String.DefaultMap_OpenStreetMap, DisplayNameResourceId: Resource.String.map_source_openstreetmap),
            new MapSource(TileCache.MapboxSourceName, @"https://api.mapbox.com/styles/v1/mapbox/outdoors-v12/tiles/{z}/{x}/{y}?access_token=", "MapboxToken", DefaultKeyResourceId: Resource.String.DefaultMap_Mapbox, DisplayNameResourceId: Resource.String.map_source_mapbox),
            new MapSource(TileCache.ThunderforestSourceName, @"https://tile.thunderforest.com/outdoors/{z}/{x}/{y}.png?apikey=", "ThunderforestToken", DefaultKeyResourceId: Resource.String.DefaultMap_Thunderforest, DisplayNameResourceId: Resource.String.map_source_thunderforest),
            new MapSource(TileCache.StadiaMapsSourceName, @"https://tiles.stadiamaps.com/tiles/outdoors/{z}/{x}/{y}.png?api_key=", "StadiaToken", DefaultKeyResourceId: Resource.String.DefaultMap_StadiaMaps, DisplayNameResourceId: Resource.String.map_source_stadia_maps),
            new MapSource(TileCache.CustomSourceName, "CustomServerURL", "CustomToken", DefaultKeyResourceId: Resource.String.DefaultMap_Custom, DisplayNameResourceId: Resource.String.map_source_custom),
        ];

        //Rogaining
        public const long DefaultMapScale = 25000L;                     //Default Map Scale
        public const string DefaultUTMZone = "54H";                     //Default UTM Zone

        //Naismith's
        public const decimal naismith_ascent = 10;                      //1 minute per 10m of ascent (alternative: 8.33m)
        public const decimal naismith_descent = 50;                     //1 minute per 50m of descent (alternative: 16.67m)
        public const decimal naismith_speed_kmh = 3.5M;                 //Walking speed in km/h
        public const decimal naismith_min_per_2hour = 15.0M;            //15min break every 2h

        //Preferences that hold credentials, a server address or an access token: their value is not shown
        //Resource ids are read when needed, not cached in a static field that is initialized with the constants above
        private static int[] GetSensitiveKeyResources()
        {
            return
            [
                Resource.String.StadiaToken,
                Resource.String.MapboxToken,
                Resource.String.CopernicusClientId,
                Resource.String.CopernicusClientSecret,
                Resource.String.ThunderforestToken,
                Resource.String.CustomServerURL,
                Resource.String.CustomToken,
                Resource.String.CustomSatelliteURL,
                Resource.String.CustomSatelliteToken,
            ];
        }

        private bool IsSensitiveKey(string key)
        {
            return GetSensitiveKeyResources().Any(keyResource => Context?.GetString(keyResource) == key);
        }

        public override void OnCreatePreferences(Bundle? savedInstanceState, string? rootKey)
        {
            //Load Preference layout
            SetPreferencesFromResource(Resource.Xml.Preferences, rootKey);

            //Select Backup Folder
            Preference? backupPref = FindPreferenceByResource(Resource.String.BackupFolderKey);
            UpdateBackupFolderSummary(backupPref);
            if (backupPref != null)
            {
                backupPref.PreferenceClick += (sender, e) =>
                {
                    // Call SAF folder picker
                    if (Platform.CurrentActivity != null)
                    {
                        SafServices.RequestFolderSelection(Platform.CurrentActivity);
                    }
                };
            }

            //The "Set as default" checkboxes of the map and satellite imagery providers
            SetUpDefaultSourceCheckBoxes(Resource.String.OSM_Browse_Source, MapSources);
            SetUpDefaultSourceCheckBoxes(Resource.String.Satellite_Browse_Source, SatelliteSources);

            //Set Summary to "Not Set" or "Hidden" for sensitive fields
            foreach (int keyResource in GetSensitiveKeyResources())
            {
                SetSummary(FindPreferenceByResource(keyResource) as EditTextPreference);
            }

            //Hide FloatingActionButton
            SetFloatingActionButtonsVisibility(ViewStates.Invisible);

            //Create callback for when a setting is changed
            PreferenceManager.GetDefaultSharedPreferences(Platform.AppContext)?.RegisterOnSharedPreferenceChangeListener(this);
        }

        private Preference? FindPreferenceByResource(int keyResource)
        {
            string? key = Context?.GetString(keyResource);

            return string.IsNullOrEmpty(key) ? null : FindPreference(key);
        }

        /// <summary>
        /// Makes the "Set as default" checkboxes of a list of providers work like radio buttons: exactly one is ticked, the
        /// default. The checkboxes do not store anything themselves (they are not persistent, see Preferences.xml). The
        /// setting <paramref name="settingKeyResource"/> holds the name of the default provider, as it did before.
        /// </summary>
        private void SetUpDefaultSourceCheckBoxes(int settingKeyResource, IReadOnlyList<MapSource> sources)
        {
            string? settingKey = GetString(settingKeyResource);
            if (settingKey == null)
            {
                Serilog.Log.Error("Fragment_Preferences - There is no preference key for resource {Resource}", settingKeyResource);
                return;
            }

            string defaultSource = Preferences.Get(settingKey, sources[0].Name);

            var checkBoxes = new List<CheckBoxPreference>();
            foreach (MapSource source in sources)
            {
                if (FindPreferenceByResource(source.DefaultKeyResourceId) is not CheckBoxPreference checkBox)
                {
                    Log.Error("Fragment_Preferences - There is no checkbox to set '{Source}' as the default", source.Name);
                    continue;
                }

                checkBox.Checked = source.Name == defaultSource;
                checkBoxes.Add(checkBox);

                checkBox.PreferenceChange += (sender, e) =>
                {
                    //One provider is always the default. The one that is ticked can't be unticked, tick another one instead
                    if (checkBox.Checked)
                    {
                        e.Handled = false;
                        return;
                    }

                    Preferences.Set(settingKey, source.Name);
                    foreach (CheckBoxPreference other in checkBoxes.Where(x => x != checkBox))
                    {
                        other.Checked = false;
                    }

                    e.Handled = true;
                };
            }
        }

        private static void SetSummary(EditTextPreference? etp)
        {
            if (etp == null)
            {
                return;
            }

            etp.Summary = etp.Context?.GetString(string.IsNullOrEmpty(etp.Text) ? Resource.String.NotSet : Resource.String.Hidden);
        }

        /// <summary>
        /// Shows the name of the selected backup folder. Nothing is changed if no folder has been selected.
        /// </summary>
        private static void UpdateBackupFolderSummary(Preference? pref)
        {
            if (pref == null)
            {
                return;
            }

            string? uri = PreferenceManager.GetDefaultSharedPreferences(Platform.AppContext)?.GetString(SafServices.PrefKeySafFolderUri, null);
            if (uri == null)
            {
                return;
            }

            DocumentFile? folder = DocumentFile.FromTreeUri(Platform.AppContext, Android.Net.Uri.Parse(uri));
            pref.Summary = string.Format(Android.App.Application.Context.GetString(Resource.String.backup_folder_summary), folder?.Name);
        }

        public void OnSharedPreferenceChanged(ISharedPreferences? prefs, string? key)
        {
            if (prefs == null || key == null)
            {
                return;
            }

            //Whatever has already read a setting keeps using the old value until it is told, so a change would need a restart
            Alarms.OnSettingChanged(key);
            Utilities.BatteryOptimization.OnSettingChanged(key);
            RecordTrack.OnSettingChanged(key);
            MainActivity.OnSettingChanged(key);

            //Update Summary
            if (key.Equals(SafServices.PrefKeySafFolderUri))
            {
                UpdateBackupFolderSummary(FindPreferenceByResource(Resource.String.BackupFolderKey));
            }

            //The value of a token or server address is hidden. A cleared value (the key is removed) must show "Not Set" again
            if (IsSensitiveKey(key) && FindPreference(key) is EditTextPreference editTextPref)
            {
                string setting = prefs.GetString(key, "") ?? "";
                editTextPref.Summary = Context?.GetString(setting.Length == 0 ? Resource.String.NotSet : Resource.String.Hidden);
            }
        }

        public override void OnDestroy()
        {
            //Stop listening, or this fragment is kept alive by the preferences
            PreferenceManager.GetDefaultSharedPreferences(Platform.AppContext)?.UnregisterOnSharedPreferenceChangeListener(this);

            bool lockMapRotation = Preferences.Get("MapLockNorth", false);
            if (Fragment_map.Map != null)
            {
                if (lockMapRotation)
                {
                    Fragment_map.Map.Navigator.RotateTo(0, 0);
                }

                Fragment_map.Map.Navigator.RotationLock = lockMapRotation;
            }

            Log.Verbose("Set map rotation (lock or not): {LockMapRotation}", lockMapRotation);

            //Show FloatingActionButton
            SetFloatingActionButtonsVisibility(ViewStates.Visible);

            base.OnDestroy();
        }

        private static void SetFloatingActionButtonsVisibility(ViewStates visibility)
        {
            Activity? activity = Platform.CurrentActivity;
            if (activity == null)
            {
                return;
            }

            foreach (int buttonId in new[] { Resource.Id.fabCompass, Resource.Id.fabCamera })
            {
                FloatingActionButton? button = activity.FindViewById<FloatingActionButton>(buttonId);
                if (button != null)
                {
                    //The compass control is not useful without a magnetic-field sensor
                    button.Visibility = buttonId == Resource.Id.fabCompass && !CompassData.IsAvailable
                        ? ViewStates.Gone
                        : visibility;
                }
            }
        }
    }
}
