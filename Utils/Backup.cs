using Android.App;
using Android.Widget;
using AndroidX.DocumentFile.Provider;
using SQLite;
using System.Globalization;
using System.Text.Json;

namespace hajk
{
    /// <summary>
    /// Backs up the preferences, databases, map tiles and elevation data to a zip file in the backup folder.
    /// </summary>
    internal static class Backup
    {
        //Positions in the backup selection. Must match the order of SelectionKeys, and the items in the backup dialog
        private const int PreferencesIndex = 0;
        private const int RouteTrackDataIndex = 1;
        private const int PoiDataIndex = 2;
        private const int MapTilesIndex = 3;
        private const int ElevationDataIndex = 4;

        private static readonly string[] SelectionKeys =
        [
            "BackupPreferences",
            "BackupRoute&TrackData",
            "BackupPOIData",
            "BackupMapTiles",
            "BackupElevationData",
        ];

        //Steps that are not a selection: create the archive, and remove old backups
        private const int FinishingSteps = 2;

        private sealed record BackupStep(int SelectionIndex, string Doing, string Done, string FailedMessage, Func<string, bool> Run);

        private static readonly BackupStep[] Steps =
        [
            new(PreferencesIndex, "Preferences...", "Done with Preferences", "Could not backup Preferences", BackupPreferences),
            new(RouteTrackDataIndex, "Route & track data...", "Done with route & track data", "Could not backup Route & Track data", BackupRouteTrackData),
            new(PoiDataIndex, "POI Data...", "Done with POI Data", "Could not backup POI Data", BackupPOIData),
            new(MapTilesIndex, "Map Tiles...", "Done with map tiles", "Could not backup map tiles", BackupMapTiles),
            new(ElevationDataIndex, "Elevation data...", "Done with elevation data", "Failed to backup Elevation data", BackupElevationData),
        ];

        /// <summary>
        /// Makes a backup of the saved selection, unless one was made today.
        /// </summary>
        public static async Task RunDailyBackupAsync()
        {
            if (BackupTakenToday())
            {
                return;
            }

            bool[] selection = LoadSelection();
            if (!selection.Any(selected => selected))
            {
                Serilog.Log.Information("Nothing is selected to be backed up");
                return;
            }

            await StartBackupAsync(selection);
        }

        public static void ShowBackupDialog()
        {
            if (Platform.CurrentActivity == null)
            {
                Serilog.Log.Error("Backup - No activity to show the backup dialog on");
                return;
            }

            //Size of live data
            long routeDbMB = new FileInfo(Path.Combine(Fragment_Preferences.LiveData, Fragment_Preferences.RouteDB)).Length / 1024 / 1024;
            long poiDbKB = new FileInfo(Path.Combine(Fragment_Preferences.LiveData, Fragment_Preferences.POIDB)).Length / 1024;
            long mapSizeMB = Utils.Misc.DirectorySizeBytes(new DirectoryInfo(Fragment_Preferences.MapFolder)) / 1024 / 1024;
            long geoTiffMB = Utils.Misc.DirectorySizeBytes(new DirectoryInfo(GetGeoTiffFolder())) / 1024 / 1024;

            //Warning: Do NOT Change order, it must match the selection indexes!
            string[] items =
            [
                "Preferences",
                $"Route/Track Data ({routeDbMB} MB)",
                $"POI Data ({poiDbKB} KB)",
                $"Map Tiles ({mapSizeMB} MB)",
                $"Elevation Data ({geoTiffMB} MB)",
            ];

            bool[] checkedItems = LoadSelection();

            //Create dialogbox
            AlertDialog.Builder builder = new(Platform.CurrentActivity);
            builder.SetTitle(Resource.String.BackupOptions);

            //Update GUI
            builder.SetMultiChoiceItems(items, checkedItems, (senderDialog, args) =>
            {
                checkedItems[args.Which] = args.IsChecked;
            });

            //Create the backup
            builder.SetPositiveButton(Resource.String.Backup, (senderDialog, args) =>
            {
                SaveSelection(checkedItems);

                if (!checkedItems.Any(selected => selected))
                {
                    Serilog.Log.Warning("No backup selections");
                    Toast.MakeText(Platform.AppContext, "Nothing to backup", ToastLength.Long)?.Show();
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
            return SelectionKeys.Select(key => Preferences.Get(key, true)).ToArray();
        }

        private static void SaveSelection(bool[] selection)
        {
            for (int i = 0; i < SelectionKeys.Length; i++)
            {
                Preferences.Set(SelectionKeys[i], selection[i]);
            }
        }

        /// <summary>
        /// A backup file is named after the time it was made, the modified date is not reliable on every SAF provider.
        /// </summary>
        private static bool BackupTakenToday()
        {
            List<DocumentFile>? backupFiles = SafServices.ListFilesInFolder(Platform.AppContext);
            if (backupFiles == null)
            {
                return false;
            }

            foreach (DocumentFile file in backupFiles)
            {
                Serilog.Log.Debug("Backup file: {Name} / {Length} bytes", file.Name, file.Length());

                if (SafServices.ParseBackupTimestamp(file.Name)?.Date >= DateTime.Today)
                {
                    Serilog.Log.Information("Backup already taken today '{Date}'", DateTime.Today.ToString("yyMMdd", CultureInfo.InvariantCulture));
                    return true;
                }
            }

            return false;
        }

        private static async Task StartBackupAsync(bool[] selection)
        {
            //Create progress bar
            _ = Progressbar.UpdateProgressBar.CreateGUIAsync("Backup Progress");
            Progressbar.UpdateProgressBar.Progress = 0;
            Progressbar.UpdateProgressBar.MessageBody = "Starting backup";
            int progressBarIncrement = 100 / (selection.Count(selected => selected) + FinishingSteps);

            await Task.Run(() => PerformBackups(selection, progressBarIncrement));
        }

        private static bool PerformBackups(bool[] selection, int progressBarIncrement)
        {
            bool success = true;

            try
            {
                string? backupFolder = CreateBackupFolder();
                if (string.IsNullOrEmpty(backupFolder))
                {
                    Serilog.Log.Error("No backup folder to use");
                    success = false;
                }
                else
                {
                    string folder = backupFolder;

                    foreach (BackupStep step in Steps.Where(step => selection[step.SelectionIndex]))
                    {
                        success &= RunStep(step.Doing, step.Done, step.FailedMessage, () => step.Run(folder), progressBarIncrement);
                    }

                    success &= RunStep("Creating archive", "Done creating archive", "Failed to create backup archive", () => SafServices.CreateBackupFile(Platform.AppContext, folder), progressBarIncrement);
                    success &= RunStep("Removing old backups", "Done removing old backups", "Failed to remove oldest backup(s)", KeepOnlyNBackups, progressBarIncrement);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Crashed while performing backup");
                success = false;
            }
            finally
            {
                //Remove progress bar
                Progressbar.UpdateProgressBar.Dismiss();
            }

            if (success)
            {
                Serilog.Log.Information("Backup completed");
                ShowToast("Backup completed");
            }
            else
            {
                //Only show dialog box if any of the backup steps failed
                Serilog.Log.Error("Backup failed");
                var dialog = new MessageDialog(Platform.CurrentActivity);
                _ = dialog.ShowAsync("Failed", "Could not create backup", Android.Resource.Attribute.DialogIcon);
            }

            return success;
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
                Serilog.Log.Information("Backing up Preferences");
                var prefSettings = new Models.DefaultPrefSettings.DefaultPrefSettings
                {
                    //No need to save these
                    //RecordingTrack = Preferences.Get("RecordingTrack", Fragment_Preferences.RecordingTrack),
                    //TrackLocation = Preferences.Get("TrackLocation", false),

                    DrawPOIOnGui = Preferences.Get("DrawPOIOnGui", Fragment_Preferences.DrawPOIonGui_b),
                    freq_s_OffRoute = GetInt("freq_s_OffRoute", Fragment_Preferences.freq_OffRoute_s),
                    EnableOffRouteWarning = Preferences.Get("EnableOffRouteWarning", Fragment_Preferences.EnableOffRouteWarning),
                    OffTrackDistanceWarning_m = GetInt("OffTrackDistanceWarning_m", Fragment_Preferences.OffTrackDistanceWarning_m),
                    OffTrackRouteSnooze_m = GetInt("OffTrackRouteSnooze_m", Fragment_Preferences.OffRouteSnooze_m),

                    DrawTracksOnGui = Preferences.Get("DrawTracksOnGui", Fragment_Preferences.DrawTracksOnGui_b),
                    DrawTrackOnGui = Preferences.Get("DrawTrackOnGui", Fragment_Preferences.DrawTrackOnGui_b),
                    freq = GetInt("freq", Fragment_Preferences.freq_s),
                    MapLockNorth = Preferences.Get("MapLockNorth", Fragment_Preferences.DisableMapRotate_b),
                    OSM_Browse_Source = Preferences.Get(Platform.AppContext.GetString(Resource.String.OSM_Browse_Source), Fragment_Preferences.TileBrowseSource),
                    CustomServerURL = Preferences.Get("CustomServerURL", ""),
                    CustomToken = Preferences.Get("CustomToken", ""),
                    MapboxToken = Preferences.Get("MapboxToken", ""),
                    StadiaToken = Preferences.Get("StadiaToken", ""),
                    ThunderforestToken = Preferences.Get("ThunderforestToken", ""),

                    mapScale = Preferences.Get("mapScale", Fragment_Preferences.DefaultMapScale),
                    mapUTMZone = Preferences.Get("mapUTMZone", Fragment_Preferences.DefaultUTMZone),

                    //Backup Settings
                    BackupPreferences = Preferences.Get(SelectionKeys[PreferencesIndex], true),
                    BackupRouteTrackData = Preferences.Get(SelectionKeys[RouteTrackDataIndex], true),
                    BackupPOIData = Preferences.Get(SelectionKeys[PoiDataIndex], true),
                    BackupMapTiles = Preferences.Get(SelectionKeys[MapTilesIndex], true),
                    BackupElevationData = Preferences.Get(SelectionKeys[ElevationDataIndex], true),
                    KeepNBackups = GetInt("KeepNBackups", Fragment_Preferences.KeepNBackups),
                    EnableBackupAtStartup = Preferences.Get("EnableBackupAtStartup", Fragment_Preferences.EnableBackupAtStartup),

                    //GPX Routes / Track Sorting Preferences
                    GPXSortingChoice = Preferences.Get(GpxData.SortingChoiceKey, Fragment_Preferences.GPXSortingChoice),
                    GPXSortingOrder = Preferences.Get(GpxData.SortingOrderKey, (int)Fragment_Preferences.GPXSortingOrder),
                };

                AppContext.SetSwitch("System.Reflection.NullabilityInfoContext.IsSupported", true);
                File.WriteAllText(Path.Combine(backupFolder, Fragment_Preferences.SavedSettings), JsonSerializer.Serialize(prefSettings));
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Failed to create backup of settings/preferences");
                return false;
            }

            Serilog.Log.Information("Done backing up Preferences");
            return true;
        }

        private static bool BackupRouteTrackData(string backupFolder)
        {
            return BackupDatabase("Route & Track Data", Fragment_Preferences.RouteDB, backupFolder);
        }

        private static bool BackupPOIData(string backupFolder)
        {
            return BackupDatabase("POI Data", Fragment_Preferences.POIDB, backupFolder);
        }

        private static bool BackupDatabase(string description, string databaseFileName, string backupFolder)
        {
            try
            {
                Serilog.Log.Information("Backing up {Description}", description);

                string source = Path.Combine(Fragment_Preferences.LiveData, databaseFileName);
                string destination = Path.Combine(backupFolder, databaseFileName);

                using var connection = new SQLiteConnection(source, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex, true);
                connection.Backup(destination);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Failed to create backup of {Description}", description);
                return false;
            }

            Serilog.Log.Information("Done backing up {Description}", description);
            return true;
        }

        private static bool BackupMapTiles(string backupFolder)
        {
            try
            {
                Serilog.Log.Information("Backing up Map Tiles");

                string sourceFolder = Fragment_Preferences.MapFolder;
                string destinationFolder = Path.Combine(backupFolder, Path.GetFileName(sourceFolder));
                Directory.CreateDirectory(destinationFolder);

                //The app context is always available, the current activity is not
                string tileBrowseSource = Preferences.Get(Platform.AppContext.GetString(Resource.String.OSM_Browse_Source), Fragment_Preferences.TileBrowseSource);

                //Copy each file, except the active mbtiles file (its open, sharing violation, or inconsistent)
                if (Directory.Exists(sourceFolder))
                {
                    foreach (string file in Directory.GetFiles(sourceFolder))
                    {
                        if (!Path.GetFileName(file).Contains(tileBrowseSource))
                        {
                            File.Copy(file, Path.Combine(destinationFolder, Path.GetFileName(file)), true);
                        }
                    }
                }

                //Backup active mbtiles
                if (TileCache.MbTileCache.SqlConn == null)
                {
                    Serilog.Log.Warning("The active map tile database is not open, it is not part of the backup");
                }

                TileCache.MbTileCache.SqlConn?.Backup(Path.Combine(destinationFolder, tileBrowseSource + ".mbtiles"));

                Serilog.Log.Debug("{Count} files in the MapTiles backup folder", Directory.GetFiles(destinationFolder).Length);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Failed to create backup of CacheDB Databases");
                return false;
            }

            Serilog.Log.Information("Done backing up Map Tiles");
            return true;
        }

        private static bool BackupElevationData(string backupFolder)
        {
            try
            {
                Serilog.Log.Information("Backing up Elevation Data (GeoTiffFiles)");

                string sourceFolder = GetGeoTiffFolder();
                if (!Directory.Exists(sourceFolder))
                {
                    //Nothing has been downloaded, so there is nothing to back up
                    Serilog.Log.Information("There is no elevation data");
                    return true;
                }

                string destinationFolder = Path.Combine(backupFolder, Fragment_Preferences.GeoTiffFolder);
                Directory.CreateDirectory(destinationFolder);

                foreach (string file in Directory.GetFiles(sourceFolder))
                {
                    File.Copy(file, Path.Combine(destinationFolder, Path.GetFileName(file)), true);
                }

                Serilog.Log.Debug("{Count} files in the GeoTiff backup folder", Directory.GetFiles(destinationFolder).Length);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Failed to create backup of GeoTiff files");
                return false;
            }

            Serilog.Log.Information("Done Backing up GeoTiff Files");
            return true;
        }

        private static string? CreateBackupFolder()
        {
            Serilog.Log.Information("Create Backup Folder");

            string backupFolderName = Path.Combine(Fragment_Preferences.Backups, DateTime.Now.ToString(SafServices.BackupTimestampFormat, CultureInfo.InvariantCulture));

            try
            {
                if (Directory.Exists(backupFolderName))
                {
                    Serilog.Log.Error("Folder already exists: '{Folder}'", backupFolderName);
                    ShowToast("Could not create backup folder");
                    return null;
                }

                //Also creates the Backups folder if needed
                Directory.CreateDirectory(backupFolderName);
                Serilog.Log.Information("Done creating BackupFolder '{Folder}'", backupFolderName);
                return backupFolderName;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Failed to Create Backup Folder '{Folder}'", backupFolderName);
                return null;
            }
        }

        private static bool KeepOnlyNBackups()
        {
            try
            {
                Serilog.Log.Information("Remove old backup files");

                SafServices.PruneOldFiles(Platform.AppContext, ".zip", GetInt("KeepNBackups", Fragment_Preferences.KeepNBackups));

                List<DocumentFile>? baseFiles = SafServices.ListFilesInFolder(Platform.AppContext);
                if (baseFiles == null)
                {
                    Serilog.Log.Debug("No Backup files");
                }
                else
                {
                    foreach (DocumentFile file in baseFiles)
                    {
                        Serilog.Log.Debug("Backup files: {Name} / {Length} bytes / Modified: {Modified}", file.Name, file.Length(), file.LastModified());
                    }
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Failed to truncate number of backup copies");
                return false;
            }

            Serilog.Log.Information("Done removing old backup files");
            return true;
        }

        private static string GetGeoTiffFolder()
        {
            return Path.Combine(Fragment_Preferences.LiveData, Fragment_Preferences.GeoTiffFolder);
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
