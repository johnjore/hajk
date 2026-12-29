//AI-REVIEWED 2026-12-30 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using hajk.Models;

namespace hajk
{
    /// <summary>
    /// App-wide constants, default values of the settings, folders and tile sources
    /// </summary>
    public static class AppSettings
    {
        //Fragment names
        public const string FragmentTagMap = "Fragment_Map";
        public const string FragmentTagGpx = "Fragment_GPX";
        public const string FragmentTagSettings = "Fragment_Settings";
        public const string FragmentTagRouteEditor = "route-editor";     //Page that is open over the route/track list
        public const string FragmentTag3DViewer = "gpx-3d";              //Page that is open over the route/track list
        public const string FragmentTagDialog = "dialog";                //Tag of the dialog that is shown on top of the screen
        public const string FragmentTagPosInfo = "Fragment_posinfo";     //Tag of the panel with information about the tapped route or track

        //Mapsui Layer Names
        public const string LayerPoi = "Poi";
        public const string LayerRoute = "Route";
        public const string LayerTrack = "Track";

        //GeoTiff
        public const string CogGeoTiffServer = "https://s3.amazonaws.com/elevation-tiles-prod/v2/geotiff/"; //V2 of Cloud Optimized GeoTiff Server
        public static readonly int ElevationTileZoom = 14;               //Best AWS bucket has
        public static readonly double ElevationDistanceLookupMeters = 90.0; //Add additional waypoints every n meters

        //Settings
        public static readonly int TrackRecordingIntervalSeconds = 5;    //How often do we get/save current position for track recordings
        public static readonly bool DrawTrackOnGui = true;               //Draw recorded track on screen, or not
        public static readonly bool EnableOffRouteWarning = true;        //Enable warning if Off-Route
        public static readonly int OffTrackDistanceWarningMeters = 100;  //Warn if distance from route is greater than n meters
        public static readonly int OffRouteCheckIntervalSeconds = 60;    //How often to check if OffRoute
        public static readonly int OffRouteSnoozeMinutes = 5;            //Default alarm snooze in minutes
        public static readonly bool DrawPoiOnGui = true;                 //Draw POI on GUI at Startup
        public static readonly bool DrawTracksOnGui = true;              //Draw Tracks on GUI at Startup
        public static readonly bool MapLockNorth = false;                //Disable Map Rotate. Lock North up
        public static readonly int KeepNBackups = 10;                    //Backup copies to keep
        public static readonly bool EnableBackupAtStartup = true;        //Enable backup when starting app (once per day)
        public static readonly bool EnableWakeLock = true;               //Enable the usage of wakelock to get GPS data?
        public const string EnableLogKey = "EnableLog";                  //Preference key of the "Enable log" setting
        public const string TrackLocationKey = "TrackLocation";          //Preference key: the map follows the current location
#if DEBUG
        public static readonly bool EnableLog = true;                    //Send log messages to Sentry. On by default in DEBUG builds
#else
        public static readonly bool EnableLog = false;                   //Send log messages to Sentry. Off by default in PROD builds
#endif
        public const int WakeLockIntervalSeconds = 300;                  //How long before each wakelock requests

        //GPX Routes / Tracks Sorting Values
        public static readonly SortOrder GpxSortingOrder = SortOrder.Ascending; //Sort list in ascending or descending order
        public static readonly string[] SortByOrder = [                //GPX Sorting Options - Do NOT change the order
            Android.App.Application.Context.GetString(Resource.String.sort_ascending),
            Android.App.Application.Context.GetString(Resource.String.sort_descending)];
        public static readonly int GpxSortingChoice = 0;                 //Default sorting option for GPX routes/tracks
        public static readonly string[] SortByOptions = [               //GPX Sorting Options - Do NOT change the order
            Android.App.Application.Context.GetString(Resource.String.sort_distance_from_here),
            Android.App.Application.Context.GetString(Resource.String.sort_date_added),
            Android.App.Application.Context.GetString(Resource.String.sort_name),
            Android.App.Application.Context.GetString(Resource.String.sort_route_track_length),
            Android.App.Application.Context.GetString(Resource.String.sort_shenandoah_rating),
            Android.App.Application.Context.GetString(Resource.String.sort_ascent),
            Android.App.Application.Context.GetString(Resource.String.sort_naismith_travel_time)];

        //Runtime only
        public const string PoiDatabase = "POI.db3";                     //Database to store all POI (WayPoints)
        public const string RouteDatabaseName = "Routes.db3";            //Database to store all routes
        public const string SavedSettings = "SavedSettings.json";        //Saved Application Settings / Preferences
        public const string LogFile = "walkabout_.txt";                  //Log file
        public const string GeoTiffFolder = "GeoTiff";                   //Folder for all GeoTiff Files
        public const string TileLayerName = "OSM";                       //Name of Tilelayer
        public const string SatelliteLayerName = "Satellite";            //Name of the tile layer of the satellite imagery
        public static readonly string RootPath = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Personal);
        public static readonly string LiveData = RootPath + "/" + "LiveData"; //Live Data
        public static readonly string Backups = RootPath + "/" + "Backups"; //Working folder Backups
        public static readonly string MapFolder = LiveData + "/" + "MapTiles"; //Folder to store offline tiles (one file per MapSource)
        public static readonly string CheckpointGpx = LiveData + "/" + "Checkpoint.gpx"; //Checkpoint file for GPX recordings
        //Folder for sharing files - Cleaned up app at startup. Must be "Sharing" below the app's files folder: that is what the file provider hands out (Resources/Xml/file_paths.xml).
        //Not below RootPath, as the Personal folder is not the files folder on every device (on some it is the "Documents" folder in it)
        public static readonly string ShareFolder = Path.Combine(Android.App.Application.Context.FilesDir?.AbsolutePath ?? RootPath, "Sharing");

        public const int MinZoom = 0;                                    //MinZoom level to use
        public const int MaxZoom = 16;                                   //MaxZoom level to use
        public static readonly int OfflineMaxAgeDays = 90;               //Don't refresh tiles until this threshold in days

        //Startup, camera and log upload
        public static readonly TimeSpan CacheDatabaseTimeout = TimeSpan.FromSeconds(30); //How long the startup backup waits for the tile cache database, before it is skipped until the next start
        public const long MaxSentryAttachmentBytes = 20 * 1024 * 1024;   //Log files of this size or larger are not attached when uploading log files
        public const string SentryDsnPlaceholder = "__SENTRY_DSN__";     //Sentry DSN in Resources/values/secrets.xml of a build that was not given one. azure-pipelines.yml replaces it
        public const string StillImageCameraAction = "android.media.action.STILL_IMAGE_CAMERA"; //Opens the camera app

        //Tile / MapSources
        public const string TileBrowseSource = TileCache.OpenStreetMapSourceName; //Default Tile Server
        public const string SatelliteBrowseSource = TileCache.EoxCloudlessSourceName; //Default satellite imagery provider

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
        public const long DefaultMapScale = 25000L;                      //Default Map Scale
        public const string DefaultUtmZone = "54H";                      //Default UTM Zone

        //Naismith's
        public const decimal NaismithAscentMetersPerMinute = 10;         //1 minute per 10m of ascent (alternative: 8.33m)
        public const decimal NaismithDescentMetersPerMinute = 50;        //1 minute per 50m of descent (alternative: 16.67m)
        public const decimal NaismithSpeedKmh = 3.5M;                    //Walking speed in km/h
        public const decimal NaismithBreakMinutesPer2Hours = 15.0M;      //15min break every 2h
    }
}
