//AI-REVIEWED 2026-12-29 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
namespace hajk.Models
{
    /// <summary>
    /// The preferences in a backup, saved as a JSON file. The property names are the names in the file.
    /// The names of the preferences themselves (the keys in the preference store) are not the same, see <c>Backup</c> and <c>Fragment_restore</c>.
    /// </summary>
    public sealed class SettingsBackup
    {
        /// <summary>
        /// The version of the file layout. Raise it when a property is renamed or changes meaning: a file with another
        /// version is not restored, as the settings that are not in it would be restored as 0 or false.
        /// </summary>
        public const int CurrentFormat = 2;

        /// <summary>0 in a file that has no format, as the files made before the format was added</summary>
        public int Format { get; set; }

        //What to include in a backup
        public bool BackupPreferences { get; set; }
        public bool BackupRouteTrackData { get; set; }
        public bool BackupPoiData { get; set; }
        public bool BackupMapTiles { get; set; }
        public bool BackupElevationData { get; set; }
        public int KeepBackupCount { get; set; }
        public bool EnableBackupAtStartup { get; set; }

        //Map
        public bool DrawPoiOnGui { get; set; }
        public bool DrawTracksOnGui { get; set; }
        public bool DrawTrackOnGui { get; set; }
        public bool MapLockNorth { get; set; }
        public string? TileBrowseSource { get; set; }
        public string? SatelliteBrowseSource { get; set; }
        public string? CopernicusClientId { get; set; }
        public string? CopernicusClientSecret { get; set; }
        public string? CustomServerUrl { get; set; }
        public string? CustomToken { get; set; }
        public string? CustomAttributionText { get; set; }
        public string? CustomAttributionUrl { get; set; }
        public string? CustomSatelliteServerUrl { get; set; }
        public string? CustomSatelliteToken { get; set; }
        public string? CustomSatelliteAttributionText { get; set; }
        public string? CustomSatelliteAttributionUrl { get; set; }
        public string? MapboxToken { get; set; }
        public string? StadiaToken { get; set; }
        public string? ThunderforestToken { get; set; }
        public long MapScale { get; set; }
        public string? MapUtmZone { get; set; }
        public string? Map2DImagery { get; set; }

        //3D view
        public string? Map3DImagery { get; set; }
        public string? Map3DColourMode { get; set; }
        public int Map3DExaggeration { get; set; }

        //Track recording and off-route warning
        public int TrackRecordingIntervalSeconds { get; set; }
        public bool EnableOffRouteWarning { get; set; }
        public int OffRouteCheckIntervalSeconds { get; set; }
        public int OffTrackDistanceWarningMeters { get; set; }
        public int OffTrackRouteSnoozeMinutes { get; set; }

        //Bulk download selection. Null in a backup that does not have it
        public bool? BulkDownloadRoutes { get; set; }
        public bool? BulkDownloadTracks { get; set; }
        public bool? BulkDownloadPois { get; set; }

        //GPX routes and tracks sorting
        public int GpxSortingChoice { get; set; }
        public int GpxSortingOrder { get; set; }

        //Logging
        public bool EnableLog { get; set; }
    }
}
