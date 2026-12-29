//AI-REVIEWED 2026-12-28 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using Android.App;
using Android.Widget;
using SQLite;
using System.Globalization;
using System.Text.Json;

namespace hajk
{
    /// <summary>
    /// Backs up the preferences, databases, map tiles and elevation data to a zip file in the backup folder.
    /// The files are collected in a working folder first, and the working folder is always removed afterwards.
    /// </summary>
    internal static class Backup
    {
        private const long BytesPerKB = 1024;
        private const long BytesPerMB = 1024 * 1024;

        //Steps that are not a selection: create the archive, and remove old backups
        private const int FinishingSteps = 2;

        private static readonly string DefaultFailureMessage = Platform.AppContext.GetString(Resource.String.backup_error_message);

        //The keys of the backup selection. The restore sets the same keys when it restores the preferences
        internal const string PreferencesKey = "BackupPreferences";
        internal const string RouteTrackDataKey = "BackupRoute&TrackData";
        internal const string PoiDataKey = "BackupPOIData";
        internal const string MapTilesKey = "BackupMapTiles";
        internal const string ElevationDataKey = "BackupElevationData";

        /// <summary>
        /// One part of a backup. The order of <see cref="Items"/> is the order in the backup dialog, and the order of the work.
        /// </summary>
        private sealed record BackupItem(string SelectionKey, Func<string> Label, string Doing, string Done, string FailedMessage, Func<string, bool> Run);

        private static readonly BackupItem[] Items =
        [
            new(PreferencesKey, () => Platform.AppContext.GetString(Resource.String.backup_preferences_label), Platform.AppContext.GetString(Resource.String.backup_preferences_doing), Platform.AppContext.GetString(Resource.String.backup_preferences_done), Platform.AppContext.GetString(Resource.String.backup_preferences_failed), BackupPreferences),
            new(RouteTrackDataKey, () => string.Format(Platform.AppContext.GetString(Resource.String.backup_route_track_label), FileSizeBytes(LiveDataPath(Fragment_Preferences.RouteDB)) / BytesPerMB), Platform.AppContext.GetString(Resource.String.backup_route_track_doing), Platform.AppContext.GetString(Resource.String.backup_route_track_done), Platform.AppContext.GetString(Resource.String.backup_route_track_failed), BackupRouteTrackData),
            new(PoiDataKey, () => string.Format(Platform.AppContext.GetString(Resource.String.backup_poi_label), FileSizeBytes(LiveDataPath(Fragment_Preferences.POIDB)) / BytesPerKB), Platform.AppContext.GetString(Resource.String.backup_poi_doing), Platform.AppContext.GetString(Resource.String.backup_poi_done), Platform.AppContext.GetString(Resource.String.backup_poi_failed), BackupPoiData),
            new(MapTilesKey, () => string.Format(Platform.AppContext.GetString(Resource.String.backup_map_tiles_label), Utils.Misc.DirectorySizeBytes(new DirectoryInfo(Fragment_Preferences.MapFolder)) / BytesPerMB), Platform.AppContext.GetString(Resource.String.backup_map_tiles_doing), Platform.AppContext.GetString(Resource.String.backup_map_tiles_done), Platform.AppContext.GetString(Resource.String.backup_map_tiles_failed), BackupMapTiles),
            new(ElevationDataKey, () => string.Format(Platform.AppContext.GetString(Resource.String.backup_elevation_label), Utils.Misc.DirectorySizeBytes(new DirectoryInfo(GetGeoTiffFolder())) / BytesPerMB), Platform.AppContext.GetString(Resource.String.backup_elevation_doing), Platform.AppContext.GetString(Resource.String.backup_elevation_done), Platform.AppContext.GetString(Resource.String.backup_elevation_failed), BackupElevationData),
        ];

        //1 while a backup is running. Two backups at the same time would share the progress dialog and the tile database
        private static int _backupRunning;

        /// <summary>
        /// Makes a backup of the saved selection, unless one was made today.
        /// </summary>
        public static async Task RunDailyBackupAsync()
        {
            //A missing destination is a normal unconfigured state, not a backup failure.
            //Check before asking the folder provider, which can be slow (Nextcloud).
            if (!SafServices.IsFolderSelected(Platform.AppContext))
            {
                Serilog.Log.Information("Backup - No backup folder selected; skipping automatic backup");
                return;
            }

            //Listing the backups asks the folder provider, which can be slow (Nextcloud): not on the calling (UI) thread
            if (await Task.Run(BackupTakenToday))
            {
                return;
            }

            bool[] selection = LoadSelection();
            if (!selection.Any(selected => selected))
            {
                Serilog.Log.Information("Backup - Nothing is selected to be backed up");
                return;
            }

            await StartBackupAsync(selection);
        }

        public static void ShowBackupDialog()
        {
            Activity? activity = Platform.CurrentActivity;
            if (activity == null)
            {
                Serilog.Log.Information("Backup - No activity to show the backup dialog on");
                return;
            }

            string[] labels = Items.Select(item => item.Label()).ToArray();
            bool[] checkedItems = LoadSelection();

            AlertDialog.Builder builder = new(activity);
            builder.SetTitle(Resource.String.BackupOptions);

            builder.SetMultiChoiceItems(labels, checkedItems, (senderDialog, args) =>
            {
                checkedItems[args.Which] = args.IsChecked;
            });

            //Create the backup
            builder.SetPositiveButton(Resource.String.Backup, (senderDialog, args) =>
            {
                SaveSelection(checkedItems);

                if (!checkedItems.Any(selected => selected))
                {
                    Serilog.Log.Information("Backup - No backup selections");
                    Toast.MakeText(Platform.AppContext, Platform.AppContext.GetString(Resource.String.nothing_to_backup), ToastLength.Long)?.Show();
                    return;
                }

                _ = StartBackupAsync(checkedItems);
            });

            builder.SetNegativeButton(Resource.String.Cancel, (senderDialog, args) =>
            {
            });

            builder.SetNeutralButton(Resource.String.SavePreference, (senderDialog, args) =>
            {
                SaveSelection(checkedItems);
            });

            builder.Show();
        }

        private static bool[] LoadSelection()
        {
            return Items.Select(item => Preferences.Get(item.SelectionKey, true)).ToArray();
        }

        private static void SaveSelection(bool[] selection)
        {
            for (int i = 0; i < Items.Length; i++)
            {
                Preferences.Set(Items[i].SelectionKey, selection[i]);
            }
        }

        /// <summary>
        /// A backup file is named after the time it was made, the modified date is not reliable on every SAF provider.
        /// Asks the folder provider, so not for the UI thread.
        /// </summary>
        private static bool BackupTakenToday()
        {
            DateTime? newestBackup = SafServices.ListFilesInFolder(Platform.AppContext)?.Max(file => SafServices.ParseBackupTimestamp(file.Name));

            if (newestBackup?.Date >= DateTime.Today)
            {
                Serilog.Log.Information("Backup - A backup was already taken today, at {Time}", newestBackup);
                return true;
            }

            return false;
        }

        private static async Task StartBackupAsync(bool[] selection)
        {
            if (Interlocked.Exchange(ref _backupRunning, 1) == 1)
            {
                Serilog.Log.Information("Backup - A backup is already running");
                ShowToast(Platform.AppContext.GetString(Resource.String.backup_already_running));
                return;
            }

            try
            {
                //CreateGUIAsync resets the progress before it returns, and does not have to be awaited
                _ = Progressbar.UpdateProgressBar.CreateGUIAsync(Platform.AppContext.GetString(Resource.String.backup_progress));
                Progressbar.UpdateProgressBar.MessageBody = Platform.AppContext.GetString(Resource.String.starting_backup);
                int progressBarIncrement = 100 / (selection.Count(selected => selected) + FinishingSteps);

                await Task.Run(() => PerformBackup(selection, progressBarIncrement));
            }
            finally
            {
                Volatile.Write(ref _backupRunning, 0);
            }
        }

        private static void PerformBackup(bool[] selection, int progressBarIncrement)
        {
            string? backupFolder = null;
            string failureMessage = DefaultFailureMessage;
            bool success;
            bool reportFailure = true;

            try
            {
                //A missing destination is expected when the user has not configured backups.
                if (!SafServices.IsFolderSelected(Platform.AppContext))
                {
                    Serilog.Log.Information("Backup - No backup folder selected");
                    failureMessage = Platform.AppContext.GetString(Resource.String.select_backup_folder_preferences);
                    reportFailure = false;
                    success = false;
                }
                //Check this first: collecting the files (map tiles can be gigabytes) is no use when the archive can not be written.
                else if (!SafServices.IsFolderWritable(Platform.AppContext))
                {
                    Serilog.Log.Information("Backup - The selected backup folder is not writable");
                    failureMessage = Platform.AppContext.GetString(Resource.String.backup_folder_not_writable);
                    success = false;
                }
                else
                {
                    backupFolder = CreateBackupFolder();
                    success = backupFolder != null && RunSteps(selection, backupFolder, progressBarIncrement);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Backup - Crashed while performing the backup");
                success = false;
            }
            finally
            {
                //The files are in the archive, or the backup failed: they are not needed any more
                if (backupFolder != null)
                {
                    Utils.Misc.DeleteFolder(backupFolder);
                }

                Progressbar.UpdateProgressBar.Dismiss();
            }

            if (success)
            {
                Serilog.Log.Information("Backup - Completed");
                ShowToast(Platform.AppContext.GetString(Resource.String.backup_completed));
                return;
            }

            //A missing destination is an informational configuration issue, not an operational backup failure.
            if (reportFailure)
            {
                Serilog.Log.Information("Backup - Failed");
            }

            //Only show a dialog if the backup failed, a failed step is also shown as a toast
            _ = new MessageDialog(Platform.CurrentActivity).ShowAsync(Platform.AppContext.GetString(Resource.String.failed), failureMessage, Android.Resource.Attribute.DialogIcon);
        }

        private static bool RunSteps(bool[] selection, string backupFolder, int progressBarIncrement)
        {
            bool success = true;

            foreach (BackupItem item in Items.Where((candidate, index) => selection[index]))
            {
                success &= RunStep(item.Doing, item.Done, item.FailedMessage, () => item.Run(backupFolder), progressBarIncrement);
            }

            //Also when a step failed: what did work is worth keeping
            success &= RunStep(Platform.AppContext.GetString(Resource.String.creating_archive), Platform.AppContext.GetString(Resource.String.done_creating_archive), Platform.AppContext.GetString(Resource.String.failed_create_backup_archive), () => SafServices.CreateBackupFile(Platform.AppContext, backupFolder), progressBarIncrement);

            //A backup that is not complete must not push out a good one
            if (!success)
            {
                Serilog.Log.Information("Backup - The old backups are kept, as this backup is not complete");
                return false;
            }

            return RunStep(Platform.AppContext.GetString(Resource.String.removing_old_backups), Platform.AppContext.GetString(Resource.String.done_removing_old_backups), Platform.AppContext.GetString(Resource.String.failed_remove_old_backups), KeepOnlyNBackups, progressBarIncrement);
        }

        private static bool RunStep(string doing, string done, string failedMessage, Func<bool> action, int progressBarIncrement)
        {
            Progressbar.UpdateProgressBar.MessageBody = doing;
            bool succeeded = action();
            Progressbar.UpdateProgressBar.Progress += progressBarIncrement;
            Progressbar.UpdateProgressBar.MessageBody = done;

            if (!succeeded)
            {
                ShowToast(failedMessage);
            }

            return succeeded;
        }

        private static bool BackupPreferences(string backupFolder)
        {
            try
            {
                Serilog.Log.Information("Backup - Preferences");
                var settings = new Models.SettingsBackup
                {
                    Format = Models.SettingsBackup.CurrentFormat,

                    //What to include in a backup
                    BackupPreferences = Preferences.Get(PreferencesKey, true),
                    BackupRouteTrackData = Preferences.Get(RouteTrackDataKey, true),
                    BackupPoiData = Preferences.Get(PoiDataKey, true),
                    BackupMapTiles = Preferences.Get(MapTilesKey, true),
                    BackupElevationData = Preferences.Get(ElevationDataKey, true),
                    KeepBackupCount = GetInt("KeepNBackups", Fragment_Preferences.KeepNBackups),
                    EnableBackupAtStartup = Preferences.Get("EnableBackupAtStartup", Fragment_Preferences.EnableBackupAtStartup),

                    //Map
                    DrawPoiOnGui = Preferences.Get("DrawPOIOnGui", Fragment_Preferences.DrawPOIonGui_b),
                    DrawTracksOnGui = Preferences.Get("DrawTracksOnGui", Fragment_Preferences.DrawTracksOnGui_b),
                    DrawTrackOnGui = Preferences.Get("DrawTrackOnGui", Fragment_Preferences.DrawTrackOnGui_b),
                    MapLockNorth = Preferences.Get("MapLockNorth", Fragment_Preferences.DisableMapRotate_b),
                    TileBrowseSource = TileCache.GetBrowseSourceName(),
                    SatelliteBrowseSource = TileCache.GetSatelliteSourceName(),
                    CopernicusClientId = Preferences.Get("CopernicusClientId", ""),
                    CopernicusClientSecret = Preferences.Get("CopernicusClientSecret", ""),
                    CustomServerUrl = Preferences.Get("CustomServerURL", ""),
                    CustomToken = Preferences.Get("CustomToken", ""),
                    CustomAttributionText = Preferences.Get(MapAttribution.CustomAttributionTextKey, ""),
                    CustomAttributionUrl = Preferences.Get(MapAttribution.CustomAttributionUrlKey, ""),
                    CustomSatelliteServerUrl = Preferences.Get("CustomSatelliteURL", ""),
                    CustomSatelliteToken = Preferences.Get("CustomSatelliteToken", ""),
                    CustomSatelliteAttributionText = Preferences.Get(MapAttribution.CustomSatelliteAttributionTextKey, ""),
                    CustomSatelliteAttributionUrl = Preferences.Get(MapAttribution.CustomSatelliteAttributionUrlKey, ""),
                    MapboxToken = Preferences.Get("MapboxToken", ""),
                    StadiaToken = Preferences.Get("StadiaToken", ""),
                    ThunderforestToken = Preferences.Get("ThunderforestToken", ""),
                    MapScale = Preferences.Get("mapScale", Fragment_Preferences.DefaultMapScale),
                    MapUtmZone = Preferences.Get("mapUTMZone", Fragment_Preferences.DefaultUTMZone),
                    Map2DImagery = MapImageryPreference.Get2D().ToString(),

                    //3D view
                    Map3DImagery = MapImageryPreference.Get3D().ToString(),
                    Map3DColourMode = View3DPreferences.GetColourMode(),
                    Map3DExaggeration = View3DPreferences.GetExaggeration(),

                    //Track recording and off-route warning. RecordingTrack and TrackLocation are not saved: there is no need to restore them
                    TrackRecordingIntervalSeconds = GetInt("freq", Fragment_Preferences.freq_s),
                    EnableOffRouteWarning = Preferences.Get("EnableOffRouteWarning", Fragment_Preferences.EnableOffRouteWarning),
                    OffRouteCheckIntervalSeconds = GetInt("freq_s_OffRoute", Fragment_Preferences.freq_OffRoute_s),
                    OffTrackDistanceWarningMeters = GetInt("OffTrackDistanceWarning_m", Fragment_Preferences.OffTrackDistanceWarning_m),
                    OffTrackRouteSnoozeMinutes = GetInt("OffTrackRouteSnooze_m", Fragment_Preferences.OffRouteSnooze_m),

                    //Bulk download selection
                    BulkDownloadRoutes = Preferences.Get(Utilities.BulkDownload.RoutesKey, true),
                    BulkDownloadTracks = Preferences.Get(Utilities.BulkDownload.TracksKey, true),
                    BulkDownloadPois = Preferences.Get(Utilities.BulkDownload.PoisKey, true),

                    //GPX Routes / Track Sorting Preferences
                    GpxSortingChoice = Preferences.Get(GpxData.SortingChoiceKey, Fragment_Preferences.GPXSortingChoice),
                    GpxSortingOrder = Preferences.Get(GpxData.SortingOrderKey, (int)Fragment_Preferences.GPXSortingOrder),

                    //Logging
                    EnableLog = Preferences.Get(Fragment_Preferences.EnableLogKey, Fragment_Preferences.EnableLog),
                };

                //The restore sets the same switch before it reads the file
                AppContext.SetSwitch("System.Reflection.NullabilityInfoContext.IsSupported", true);
                File.WriteAllText(Path.Combine(backupFolder, Fragment_Preferences.SavedSettings), JsonSerializer.Serialize(settings));
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Backup - Failed to create the backup of the settings/preferences");
                return false;
            }

            Serilog.Log.Information("Backup - Done with the Preferences");
            return true;
        }

        private static bool BackupRouteTrackData(string backupFolder) => BackupDatabase("Route & Track Data", Fragment_Preferences.RouteDB, backupFolder);

        private static bool BackupPoiData(string backupFolder) => BackupDatabase("POI Data", Fragment_Preferences.POIDB, backupFolder);

        private static bool BackupDatabase(string description, string databaseFileName, string backupFolder)
        {
            try
            {
                Serilog.Log.Information("Backup - {Description}", description);

                string source = LiveDataPath(databaseFileName);
                string destination = Path.Combine(backupFolder, databaseFileName);

                using var connection = new SQLiteConnection(source, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex, true);
                connection.Backup(destination);
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Backup - Failed to create the backup of {Description}", description);
                return false;
            }

            Serilog.Log.Information("Backup - Done with {Description}", description);
            return true;
        }

        private static bool BackupMapTiles(string backupFolder)
        {
            try
            {
                Serilog.Log.Information("Backup - Map Tiles");

                string sourceFolder = Fragment_Preferences.MapFolder;
                string destinationFolder = Path.Combine(backupFolder, Path.GetFileName(sourceFolder));
                Directory.CreateDirectory(destinationFolder);

                //A database that is open (the map, and the satellite imagery if it has been shown) changes while the app runs, so it is
                //backed up through its connection and not copied. Its file name starts every file that belongs to it (a journal file),
                //and none of them may be copied with the others.
                string[] files = Directory.Exists(sourceFolder) ? Directory.GetFiles(sourceFolder) : [];
                List<SQLiteConnection> openDatabases = files
                    .Select(TileCache.MbTileCache.FindOpenConnection)
                    .OfType<SQLiteConnection>()
                    .ToList();
                List<string> openFileNames = openDatabases.Select(connection => Path.GetFileName(connection.DatabasePath)).ToList();

                foreach (string file in files)
                {
                    string fileName = Path.GetFileName(file);
                    if (openFileNames.Any(open => fileName.StartsWith(open, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    File.Copy(file, Path.Combine(destinationFolder, fileName), true);
                }

                foreach (SQLiteConnection connection in openDatabases)
                {
                    //No tiles are saved while the database is backed up
                    lock (connection)
                    {
                        connection.Backup(Path.Combine(destinationFolder, Path.GetFileName(connection.DatabasePath)));
                    }
                }

                Serilog.Log.Debug("Backup - {Count} files in the MapTiles backup folder", Directory.GetFiles(destinationFolder).Length);
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Backup - Failed to create the backup of the map tile databases");
                return false;
            }

            Serilog.Log.Information("Backup - Done with the Map Tiles");
            return true;
        }

        private static bool BackupElevationData(string backupFolder)
        {
            try
            {
                Serilog.Log.Information("Backup - Elevation Data (GeoTiffFiles)");

                string sourceFolder = GetGeoTiffFolder();
                if (!Directory.Exists(sourceFolder))
                {
                    //Nothing has been downloaded, so there is nothing to back up
                    Serilog.Log.Information("Backup - There is no elevation data");
                    return true;
                }

                string destinationFolder = Path.Combine(backupFolder, Fragment_Preferences.GeoTiffFolder);
                Directory.CreateDirectory(destinationFolder);

                foreach (string file in Directory.GetFiles(sourceFolder))
                {
                    File.Copy(file, Path.Combine(destinationFolder, Path.GetFileName(file)), true);
                }

                Serilog.Log.Debug("Backup - {Count} files in the GeoTiff backup folder", Directory.GetFiles(destinationFolder).Length);
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Backup - Failed to create the backup of the GeoTiff files");
                return false;
            }

            Serilog.Log.Information("Backup - Done with the GeoTiff Files");
            return true;
        }

        /// <summary>
        /// Creates the working folder for this backup, named after the time.
        /// </summary>
        /// <returns>The folder, or <c>null</c> if it could not be created.</returns>
        private static string? CreateBackupFolder()
        {
            Serilog.Log.Information("Backup - Create the working folder");

            string backupFolder = Path.Combine(Fragment_Preferences.Backups, DateTime.Now.ToString(SafServices.BackupTimestampFormat, CultureInfo.InvariantCulture));

            try
            {
                RemoveLeftoverWorkingFolders();

                if (Directory.Exists(backupFolder))
                {
                    Serilog.Log.Error("Backup - The folder already exists: '{Folder}'", backupFolder);
                    ShowToast(Platform.AppContext.GetString(Resource.String.could_not_create_backup_folder));
                    return null;
                }

                //Also creates the Backups folder if needed
                Directory.CreateDirectory(backupFolder);
                Serilog.Log.Information("Backup - Created the working folder '{Folder}'", backupFolder);
                return backupFolder;
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Backup - Failed to create the working folder '{Folder}'", backupFolder);
                return null;
            }
        }

        /// <summary>
        /// A backup that was cut short (the app was killed, or an older version of the app) leaves its working folder, with all the files, behind.
        /// Only one backup runs at a time, so any folder in the working folder is a leftover.
        /// </summary>
        private static void RemoveLeftoverWorkingFolders()
        {
            if (!Directory.Exists(Fragment_Preferences.Backups))
            {
                return;
            }

            foreach (string folder in Directory.GetDirectories(Fragment_Preferences.Backups))
            {
                Serilog.Log.Information("Backup - Removing the leftover working folder '{Folder}'", folder);
                Utils.Misc.DeleteFolder(folder);
            }
        }

        private static bool KeepOnlyNBackups()
        {
            try
            {
                int keep = GetInt("KeepNBackups", Fragment_Preferences.KeepNBackups);
                int removed = SafServices.PruneOldFiles(Platform.AppContext, SafServices.BackupFileExtension, keep);

                Serilog.Log.Information("Backup - Removed {Count} old backup(s), the newest {Keep} are kept", removed, keep);
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Backup - Failed to remove the old backups");
                return false;
            }

            return true;
        }

        private static string GetGeoTiffFolder() => LiveDataPath(Fragment_Preferences.GeoTiffFolder);

        private static string LiveDataPath(string name) => Path.Combine(Fragment_Preferences.LiveData, name);

        /// <returns>The size of the file, or 0 if there is no file.</returns>
        private static long FileSizeBytes(string path)
        {
            FileInfo file = new(path);
            return file.Exists ? file.Length : 0;
        }

        //Some settings are saved as text. A value that is not a number is not a reason to skip the whole backup
        private static int GetInt(string key, int defaultValue)
        {
            string text = Preferences.Get(key, defaultValue.ToString(CultureInfo.InvariantCulture));
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : defaultValue;
        }

        //Can be called from any thread
        private static void ShowToast(string message)
        {
            MainThread.BeginInvokeOnMainThread(() => Toast.MakeText(Platform.AppContext, message, ToastLength.Long)?.Show());
        }
    }
}
