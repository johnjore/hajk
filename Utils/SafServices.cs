using Android.App;
using Android.Content;
using Android.Webkit;
using AndroidX.DocumentFile.Provider;
using AndroidX.Preference;
using SharpCompress.Common;
using SharpCompress.Writers;
using System.Globalization;

namespace hajk
{
    /// <summary>
    /// Reads and writes files in the folder the user selected with the Storage Access Framework (SAF), used for backups and exports.
    /// </summary>
    public static class SafServices
    {
        private const int RequestCodeOpenFolder = 1001;
        public const int RequestCodeOpenFile = 1002;
        public const string PrefKeySafFolderUri = "saf_backup_uri";

        /// <summary>Backup files are named after the time they were made</summary>
        public const string BackupTimestampFormat = "yyMMdd-HHmmss";
        private const string ZipMimeType = "application/zip";
        private const string DefaultMimeType = "application/octet-stream";

        public static Action<Android.Net.Uri>? OnFileSelected;

        public static void RequestFolderSelection(Activity activity)
        {
            Intent intent = new(Intent.ActionOpenDocumentTree);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission |
                            ActivityFlags.GrantWriteUriPermission |
                            ActivityFlags.GrantPersistableUriPermission);
            activity.StartActivityForResult(intent, RequestCodeOpenFolder);
        }

        public static void HandleFolderSelection(Activity activity, int requestCode, Result resultCode, Intent? data)
        {
            if (requestCode != RequestCodeOpenFolder || resultCode != Result.Ok || data?.Data == null)
            {
                return;
            }

            Android.Net.Uri folderUri = data.Data;

            activity.ContentResolver?.TakePersistableUriPermission(
                folderUri,
                data.Flags & (ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission));

            PreferenceManager.GetDefaultSharedPreferences(activity)?.Edit()?.PutString(PrefKeySafFolderUri, folderUri.ToString())?.Apply();

            if (folderUri.Authority?.Contains("nextcloud", StringComparison.OrdinalIgnoreCase) == true)
            {
                using var alert = new AndroidX.AppCompat.App.AlertDialog.Builder(activity);
                alert.SetTitle("Warning");
                alert.SetMessage("Nextcloud client is known to not implement SAF correctly");
                alert.SetNeutralButton(Resource.String.Ok, (sender, args) => { });
                alert.Create()?.Show();
            }
        }

        public static void LaunchFilePicker(Activity activity, string mimeType)
        {
            Intent intent = new(Intent.ActionOpenDocument);
            intent.AddCategory(Intent.CategoryOpenable);
            intent.SetType(mimeType);
            activity.StartActivityForResult(intent, RequestCodeOpenFile);
        }

        /// <param name="context">Not used</param>
        public static void HandleFileSelection(Context context, int requestCode, Result resultCode, Intent? data)
        {
            if (requestCode != RequestCodeOpenFile || resultCode != Result.Ok || data?.Data == null)
            {
                return;
            }

            OnFileSelected?.Invoke(data.Data);
        }

        // Returns true if SAF backup folder is set
        public static bool IsFolderSelected(Context context)
        {
            ISharedPreferences? prefs = PreferenceManager.GetDefaultSharedPreferences(context);
            return !string.IsNullOrEmpty(prefs?.GetString(PrefKeySafFolderUri, null));
        }

        /// <summary>
        /// Lists the backup files in the selected folder (or in a sub folder of it): the files named after the time they were made (yyMMdd-HHmmss).
        /// </summary>
        /// <returns>The files, or <c>null</c> if no folder is selected, or it (or the sub folder) is not available.</returns>
        public static List<DocumentFile>? ListFilesInFolder(Context context, string? relativeFolderPath = null)
        {
            DocumentFile? targetFolder = GetBaseFolder(context);
            if (targetFolder == null)
            {
                return null;
            }

            if (!string.IsNullOrEmpty(relativeFolderPath))
            {
                foreach (string part in relativeFolderPath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    DocumentFile? next = targetFolder.FindFile(part);
                    if (next == null || !next.IsDirectory)
                    {
                        return null; // Subfolder not found
                    }

                    targetFolder = next;
                }
            }

            return targetFolder
                .ListFiles()
                .Where(file => file.IsFile && ParseBackupTimestamp(file.Name) != null)
                .ToList();
        }

        /// <summary>
        /// Deletes the oldest backup files with the extension, so that <paramref name="maxToKeep"/> files are left.
        /// The age is taken from the name of the file, as the modified date is not reliable on every SAF provider.
        /// </summary>
        public static void PruneOldFiles(Context context, string fileExtension, int maxToKeep)
        {
            List<DocumentFile>? files = ListFilesInFolder(context);
            if (files == null || files.Count == 0)
            {
                return;
            }

            List<DocumentFile> matchingFiles = files
                .Where(file => file.Name != null && file.Name.EndsWith(fileExtension, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => ParseBackupTimestamp(file.Name)) // Most recent first
                .ToList();

            foreach (DocumentFile file in matchingFiles.Skip(maxToKeep))
            {
                if (!file.Delete())
                {
                    Serilog.Log.Warning("SAF - Could not delete old backup '{FileName}'", file.Name);
                }
            }
        }

        /// <summary>
        /// Gets the time a backup file was made from its name.
        /// </summary>
        /// <returns>The time, or <c>null</c> if the name is not in the format yyMMdd-HHmmss (the extension is ignored).</returns>
        public static DateTime? ParseBackupTimestamp(string? fileName)
        {
            if (string.IsNullOrEmpty(fileName))
            {
                return null;
            }

            bool parsed = DateTime.TryParseExact(
                Path.GetFileNameWithoutExtension(fileName),
                BackupTimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out DateTime timestamp);

            return parsed ? timestamp : null;
        }

        /// <summary>
        /// Zips the files in the folder (without compression) to a file in the selected folder, named after the folder. The folder is removed afterwards.
        /// </summary>
        /// <returns><c>true</c> if the zip file was created.</returns>
        public static bool CreateBackupFile(Context context, string backupFolder)
        {
            Serilog.Log.Information("Create single (non-compressed zip) file");

            DocumentFile? baseFolder = GetBaseFolder(context);
            if (baseFolder == null)
            {
                Serilog.Log.Error("SAF - No backup folder is selected, or it is not a folder");
                return false;
            }

            //Make sure target is writeable
            if (!baseFolder.CanWrite())
            {
                Serilog.Log.Error("SAF - Target folder is not writable: {Uri}", baseFolder.Uri);
                return false;
            }

            DocumentFile? targetFile = null;

            try
            {
                // Delete any existing file
                string targetFilename = Path.GetFileName(backupFolder + ".zip");
                baseFolder.FindFile(targetFilename)?.Delete();

                //Can we create the zip file?
                targetFile = baseFolder.CreateFile(ZipMimeType, targetFilename);
                if (targetFile == null)
                {
                    return false;
                }

                using Stream? zip = context.ContentResolver?.OpenOutputStream(targetFile.Uri, "w");
                if (zip == null)
                {
                    Serilog.Log.Error("SAF - Could not open '{Uri}' for writing", targetFile.Uri);
                    targetFile.Delete();
                    return false;
                }

                using (var zipWriter = WriterFactory.OpenWriter(zip, ArchiveType.Zip, new WriterOptions(CompressionType.None)))
                {
                    foreach (string file in Directory.GetFiles(backupFolder, "*", SearchOption.AllDirectories))
                    {
                        if (Path.GetFileName(file) is ".nomedia" or ".noimage")
                        {
                            continue;
                        }

                        //Strip off the full Android pathname, but keep the folders (MapTiles, GeoTiff): the restore needs them. Zip entries use /
                        string entryName = Path.GetRelativePath(backupFolder, file).Replace(Path.DirectorySeparatorChar, '/');

                        using var inputStream = new FileStream(file, FileMode.Open, FileAccess.Read);
                        zipWriter.Write(entryName, inputStream);
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "SAF - Failed to create the backup file");
                DeleteQuietly(targetFile);
                return false;
            }
            finally
            {
                //Remove Temp Folder, also when the backup failed
                Utils.Misc.EmptyFolder(backupFolder);
            }
        }

        /// <summary>
        /// Copies a file to the selected folder. A file with the same name is replaced.
        /// </summary>
        /// <returns><c>true</c> if the file was copied.</returns>
        public static async Task<bool> CopyFileToSafAsync(Context context, string sourceFilePath)
        {
            if (!File.Exists(sourceFilePath))
            {
                return false;
            }

            DocumentFile? targetFolder = GetBaseFolder(context);
            if (targetFolder == null || !targetFolder.CanWrite())
            {
                return false;
            }

            string mimeType = GetMimeType(sourceFilePath) ?? DefaultMimeType;
            string fileName = Path.GetFileName(sourceFilePath);

            // Delete existing file if already exists
            targetFolder.FindFile(fileName)?.Delete();

            // Create target file
            DocumentFile? targetFile = targetFolder.CreateFile(mimeType, fileName);
            if (targetFile == null)
            {
                return false;
            }

            try
            {
                using FileStream input = File.OpenRead(sourceFilePath);
                using Stream? output = context.ContentResolver?.OpenOutputStream(targetFile.Uri);
                if (output == null)
                {
                    Serilog.Log.Error("SAF - Could not open '{Uri}' for writing", targetFile.Uri);
                    DeleteQuietly(targetFile);
                    return false;
                }

                await input.CopyToAsync(output);
                return true;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "SAF - Error copying '{FileName}'", fileName);

                //The streams are closed by now. Don't leave an empty or partial file behind
                DeleteQuietly(targetFile);
                return false;
            }
        }

        /// <summary>
        /// Gets the selected folder, if there is one and it is a folder.
        /// </summary>
        private static DocumentFile? GetBaseFolder(Context context)
        {
            string? uriString = PreferenceManager.GetDefaultSharedPreferences(context)?.GetString(PrefKeySafFolderUri, null);
            if (string.IsNullOrEmpty(uriString))
            {
                return null;
            }

            Android.Net.Uri? uri = Android.Net.Uri.Parse(uriString);
            DocumentFile? folder = uri == null ? null : DocumentFile.FromTreeUri(context, uri);

            return folder is { IsDirectory: true } ? folder : null;
        }

        private static void DeleteQuietly(DocumentFile? file)
        {
            try
            {
                file?.Delete();
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "SAF - Could not delete '{Uri}'", file?.Uri);
            }
        }

        private static string? GetMimeType(string filePath)
        {
            string extension = Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant();
            return MimeTypeMap.Singleton?.GetMimeTypeFromExtension(extension);
        }
    }
}
