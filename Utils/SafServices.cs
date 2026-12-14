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
    /// Most of the methods ask the folder provider (a network call for some providers) and must not be called on the UI thread.
    /// </summary>
    public static class SafServices
    {
        private const int RequestCodeOpenFolder = 1001;
        private const int RequestCodeOpenFile = 1002;
        public const string PrefKeySafFolderUri = "saf_backup_uri";

        /// <summary>Backup files are named after the time they were made</summary>
        public const string BackupTimestampFormat = "yyMMdd-HHmmss";
        public const string BackupFileExtension = ".zip";
        private const string ZipMimeType = "application/zip";
        private const string DefaultMimeType = "application/octet-stream";

        //The callback of the file picker that is open. Only one picker is open at a time
        private static Action<Android.Net.Uri>? _onFileSelected;

        public static void RequestFolderSelection(Activity activity)
        {
            Intent intent = new(Intent.ActionOpenDocumentTree);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission |
                            ActivityFlags.GrantWriteUriPermission |
                            ActivityFlags.GrantPersistableUriPermission);
            activity.StartActivityForResult(intent, RequestCodeOpenFolder);
        }

        /// <summary>
        /// Call from <c>OnActivityResult</c>. Keeps the folder the user selected, and the permission to use it.
        /// </summary>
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

        /// <summary>
        /// Lets the user pick a file. <paramref name="onSelected"/> is called once, with the file, when the user picked one.
        /// </summary>
        /// <param name="mimeType">The type of the files the user can pick</param>
        public static void LaunchFilePicker(Activity activity, string mimeType, Action<Android.Net.Uri> onSelected)
        {
            Intent intent = new(Intent.ActionOpenDocument);
            intent.AddCategory(Intent.CategoryOpenable);
            intent.SetType(mimeType);

            _onFileSelected = onSelected;
            activity.StartActivityForResult(intent, RequestCodeOpenFile);
        }

        /// <summary>
        /// Call from <c>OnActivityResult</c>. Gives the file the user picked to the callback of <see cref="LaunchFilePicker"/>.
        /// </summary>
        public static void HandleFileSelection(int requestCode, Result resultCode, Intent? data)
        {
            if (requestCode != RequestCodeOpenFile)
            {
                return;
            }

            //The callback is for this request only, also when the user did not pick a file
            Action<Android.Net.Uri>? onSelected = _onFileSelected;
            _onFileSelected = null;

            if (resultCode != Result.Ok || data?.Data == null)
            {
                return;
            }

            onSelected?.Invoke(data.Data);
        }

        /// <summary>
        /// Returns true if a backup folder has been selected. It does not check that the folder can be used, see <see cref="IsFolderWritable"/>.
        /// </summary>
        public static bool IsFolderSelected(Context context)
        {
            ISharedPreferences? prefs = PreferenceManager.GetDefaultSharedPreferences(context);
            return !string.IsNullOrEmpty(prefs?.GetString(PrefKeySafFolderUri, null));
        }

        /// <summary>
        /// Returns true if a backup folder has been selected, it still is a folder, and the app is allowed to write to it.
        /// </summary>
        public static bool IsFolderWritable(Context context)
        {
            DocumentFile? folder = GetBaseFolder(context);
            return folder != null && folder.CanWrite();
        }

        /// <summary>
        /// Lists the backup files in the selected folder: the files named after the time they were made (yyMMdd-HHmmss).
        /// </summary>
        /// <returns>The files, or <c>null</c> if no folder is selected, or it is not available.</returns>
        public static List<DocumentFile>? ListFilesInFolder(Context context)
        {
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            DocumentFile? folder = GetBaseFolder(context, out string? folderProblem);

            //ListFiles() returns null if the folder can not be listed
            DocumentFile[]? files = folder?.ListFiles();
            BackupDiagnostics.RecordListing(folderProblem, files, watch.ElapsedMilliseconds);

            return files?
                .Where(file => file.IsFile && ParseBackupTimestamp(file.Name) != null)
                .ToList();
        }

        /// <summary>
        /// Deletes the oldest backup files with the extension, so that <paramref name="maxToKeep"/> files are left.
        /// The age is taken from the name of the file, as the modified date is not reliable on every SAF provider.
        /// The newest file is always kept, whatever <paramref name="maxToKeep"/> is.
        /// </summary>
        /// <returns>The number of files that were deleted.</returns>
        public static int PruneOldFiles(Context context, string fileExtension, int maxToKeep)
        {
            List<DocumentFile>? files = ListFilesInFolder(context);
            if (files == null || files.Count == 0)
            {
                return 0;
            }

            List<DocumentFile> matchingFiles = files
                .Where(file => file.Name != null && file.Name.EndsWith(fileExtension, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => ParseBackupTimestamp(file.Name)) // Most recent first
                .ToList();

            int removed = 0;

            foreach (DocumentFile file in matchingFiles.Skip(Math.Max(1, maxToKeep)))
            {
                if (file.Delete())
                {
                    removed++;
                }
                else
                {
                    Serilog.Log.Warning("SAF - Could not delete old backup '{FileName}'", file.Name);
                }
            }

            return removed;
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
        /// Zips the files in the folder (without compression) to a file in the selected folder, named after the folder.
        /// The folder is not changed or removed, that is up to the caller.
        /// </summary>
        /// <returns><c>true</c> if the zip file was created.</returns>
        public static bool CreateBackupFile(Context context, string backupFolder)
        {
            Serilog.Log.Information("SAF - Create a single (non-compressed zip) file from '{Folder}'", backupFolder);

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
                string targetFilename = new DirectoryInfo(backupFolder).Name + BackupFileExtension;
                baseFolder.FindFile(targetFilename)?.Delete();

                //Can we create the zip file?
                targetFile = baseFolder.CreateFile(ZipMimeType, targetFilename);
                if (targetFile == null)
                {
                    Serilog.Log.Error("SAF - Could not create '{FileName}' in the backup folder", targetFilename);
                    return false;
                }

                BackupDiagnostics.LogCreatedFile(targetFilename, targetFile);

                using Stream? zip = targetFile.Uri == null ? null : context.ContentResolver?.OpenOutputStream(targetFile.Uri, "w");
                if (zip == null)
                {
                    Serilog.Log.Error("SAF - Could not open '{Uri}' for writing", targetFile.Uri);
                    DeleteQuietly(targetFile);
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
                //The streams are closed by now. Don't leave an empty or partial backup behind
                Serilog.Log.Error(ex, "SAF - Failed to create the backup file");
                DeleteQuietly(targetFile);
                return false;
            }
        }

        /// <summary>
        /// Copies a file to the selected folder. A file with the same name is replaced.
        /// The work is done on a background thread.
        /// </summary>
        /// <returns><c>true</c> if the file was copied.</returns>
        public static Task<bool> CopyFileToSafAsync(Context context, string sourceFilePath)
        {
            //Every call to the folder provider blocks, and a call can be a network call: never on the thread of the caller
            return Task.Run(() => CopyFileToSaf(context, sourceFilePath));
        }

        private static bool CopyFileToSaf(Context context, string sourceFilePath)
        {
            if (!File.Exists(sourceFilePath))
            {
                Serilog.Log.Warning("SAF - There is no file '{FilePath}' to copy", sourceFilePath);
                return false;
            }

            DocumentFile? targetFolder = GetBaseFolder(context);
            if (targetFolder == null || !targetFolder.CanWrite())
            {
                Serilog.Log.Error("SAF - The backup folder is not selected, or it can not be written to");
                return false;
            }

            string fileName = Path.GetFileName(sourceFilePath);
            DocumentFile? targetFile = null;

            try
            {
                // Delete existing file if already exists
                targetFolder.FindFile(fileName)?.Delete();

                targetFile = targetFolder.CreateFile(GetMimeType(sourceFilePath) ?? DefaultMimeType, fileName);
                if (targetFile == null)
                {
                    Serilog.Log.Error("SAF - Could not create '{FileName}' in the backup folder", fileName);
                    return false;
                }

                using FileStream input = File.OpenRead(sourceFilePath);
                using Stream? output = targetFile.Uri == null ? null : context.ContentResolver?.OpenOutputStream(targetFile.Uri);
                if (output == null)
                {
                    Serilog.Log.Error("SAF - Could not open '{Uri}' for writing", targetFile.Uri);
                    DeleteQuietly(targetFile);
                    return false;
                }

                input.CopyTo(output);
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
        internal static DocumentFile? GetBaseFolder(Context context) => GetBaseFolder(context, out _);

        /// <param name="problem">Why there is no folder, or <c>null</c> if there is one</param>
        private static DocumentFile? GetBaseFolder(Context context, out string? problem)
        {
            problem = null;

            string? uriString = PreferenceManager.GetDefaultSharedPreferences(context)?.GetString(PrefKeySafFolderUri, null);
            if (string.IsNullOrEmpty(uriString))
            {
                problem = "no backup folder is selected";
                return null;
            }

            Android.Net.Uri? uri = Android.Net.Uri.Parse(uriString);
            DocumentFile? folder = uri == null ? null : DocumentFile.FromTreeUri(context, uri);
            if (folder == null)
            {
                problem = "DocumentFile.FromTreeUri returned null";
                return null;
            }

            if (!folder.IsDirectory)
            {
                problem = "IsDirectory is false (the selection is not a folder, or the provider did not answer)";
                return null;
            }

            return folder;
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
