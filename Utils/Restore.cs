using Android.Content;
using AndroidX.Fragment.App;
using hajk.Fragments;
using Microsoft.Win32.SafeHandles;
using System.IO.Compression;

namespace hajk
{
    /// <summary>
    /// First half of a restore: the user picks a backup file, it is unpacked to <see cref="TempFolder"/>, and the restore options
    /// dialog (<see cref="Fragment_restore"/>) is shown. The dialog does the actual restore from the unpacked files.
    /// </summary>
    internal static class Restore
    {
        private const string MimeType = "application/zip";
        private const int BufferSize = 81920;

        /// <summary>
        /// The folder a backup is unpacked to. It is emptied before a backup is unpacked, and when the restore is done or cancelled.
        /// </summary>
        internal static readonly string TempFolder = Path.Combine(Fragment_Preferences.rootPath, "Temp");

        //The progress dialog can be closed while unpacking goes on: a second file must not be unpacked into the same folder
        private static int _unpacking;

        /// <summary>
        /// Lets the user pick a backup file, unpacks it and shows the restore options.
        /// </summary>
        public static void ShowRestoreDialog()
        {
            Android.App.Activity? activity = Platform.CurrentActivity;
            if (activity == null)
            {
                Serilog.Log.Information("Restore - There is no current activity to show the file picker on");
                return;
            }

            SafServices.LaunchFilePicker(activity, MimeType, uri => { _ = Task.Run(() => UnpackAndShowOptionsAsync(uri)); });
        }

        /// <summary>
        /// Shows a message dialog. Can be called from any thread, and does not wait for the user to close it.
        /// </summary>
        internal static void ShowMessage(string title, string message, int iconAttribute)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (Platform.CurrentActivity == null)
                {
                    Serilog.Log.Information("Restore - There is no activity to show the message '{Title}' on", title);
                    return;
                }

                MessageDialog dialog = new(Platform.CurrentActivity);
                _ = dialog.ShowAsync(title, message, iconAttribute, false);
            });
        }

        private static async Task UnpackAndShowOptionsAsync(Android.Net.Uri uri)
        {
            if (Interlocked.Exchange(ref _unpacking, 1) != 0)
            {
                Serilog.Log.Information("Restore - A backup is already being unpacked");
                return;
            }

            try
            {
                Progressbar.UpdateProgressBar.Progress = 0.0;
                Progressbar.UpdateProgressBar.MessageBody = string.Empty;
                _ = Progressbar.UpdateProgressBar.CreateGUIAsync(Platform.AppContext.GetString(Resource.String.unpacking_archive));

                bool unpacked;
                try
                {
                    unpacked = UnpackArchive(Platform.AppContext, uri);
                }
                finally
                {
                    Progressbar.UpdateProgressBar.Dismiss();
                }

                if (!unpacked)
                {
                    Utils.Misc.DeleteFolder(TempFolder);
                    ShowMessage(Platform.AppContext.GetString(Resource.String.restore_failed), Platform.AppContext.GetString(Resource.String.backup_file_unpack_failed), Android.Resource.Attribute.AlertDialogIcon);
                    return;
                }

                if (!Fragment_restore.HasRestorableData())
                {
                    Utils.Misc.DeleteFolder(TempFolder);
                    ShowMessage(Platform.AppContext.GetString(Resource.String.nothing_to_restore), Platform.AppContext.GetString(Resource.String.backup_file_no_data), Android.Resource.Attribute.AlertDialogIcon);
                    return;
                }

                await MainThread.InvokeOnMainThreadAsync(() => ShowOptionsDialog());
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Restore - Failed to show the restore options");
                Utils.Misc.DeleteFolder(TempFolder);
            }
            finally
            {
                Interlocked.Exchange(ref _unpacking, 0);
            }
        }

        private static void ShowOptionsDialog()
        {
            if (Platform.CurrentActivity is not FragmentActivity activity || activity.IsFinishing)
            {
                Serilog.Log.Information("Restore - There is no activity to show the restore options on");
                Utils.Misc.DeleteFolder(TempFolder);
                return;
            }

            FragmentManager? fragmentManager = activity.SupportFragmentManager;

            //A dialog can't be shown once the app is in the background: tell the user, instead of doing nothing
            if (fragmentManager?.IsStateSaved == true)
            {
                Serilog.Log.Information("Restore - The app is in the background, the restore options can't be shown");
                Utils.Misc.DeleteFolder(TempFolder);
                ShowMessage(Platform.AppContext.GetString(Resource.String.restore_failed), Platform.AppContext.GetString(Resource.String.restore_interrupted), Android.Resource.Attribute.AlertDialogIcon);
                return;
            }

            FragmentTransaction? transaction = fragmentManager?.BeginTransaction();
            if (fragmentManager == null || transaction == null)
            {
                Serilog.Log.Error("Restore - There is no fragment manager to show the restore options with");
                Utils.Misc.DeleteFolder(TempFolder);
                return;
            }

            Fragment? previous = fragmentManager.FindFragmentByTag(Fragment_Preferences.Fragment_Dialog);
            if (previous != null)
            {
                transaction.Remove(previous);
            }

            Fragment_restore.NewInstance().Show(transaction, Fragment_Preferences.Fragment_Dialog);
        }

        /// <summary>
        /// Unpacks the backup file to <see cref="TempFolder"/>, replacing whatever is in there.
        /// </summary>
        /// <returns><c>true</c> if the whole file was unpacked.</returns>
        private static bool UnpackArchive(Context context, Android.Net.Uri uri)
        {
            try
            {
                (string? name, long size) = Utils.Misc.QueryFile(context, uri);
                Serilog.Log.Information("Restore - Unpacking '{FileName}', the provider says {Size} bytes", name, size);

                //Files of an earlier restore must not end up in this one
                Utils.Misc.DeleteFolder(TempFolder);
                Directory.CreateDirectory(TempFolder);

                //The entries are stored, with their size after the data, as the backup is written to a stream that can't seek. Such an archive
                //can only be read from its directory at the end of the file, which needs a stream that can seek
                using Stream? archiveStream = OpenSeekableStream(context, uri, size);
                if (archiveStream == null)
                {
                    Serilog.Log.Error("Restore - Unable to open '{Uri}'", uri);
                    return false;
                }

                ExtractArchive(archiveStream, TempFolder);
                SortFlatFiles();

                foreach (string file in Directory.GetFiles(TempFolder, "*", SearchOption.AllDirectories))
                {
                    Serilog.Log.Debug("Restore - Unpacked '{File}'", file);
                }

                return true;
            }
            catch (Exception ex)
            {
                //A file that is not a backup, or is cut short, is not a problem in the code
                Serilog.Log.Write(ex is InvalidDataException or EndOfStreamException ? Serilog.Events.LogEventLevel.Information : ex.LogLevel(), ex, "Restore - Failed to unpack the archive");
                return false;
            }
        }

        /// <summary>
        /// Opens the file for reading, as a stream that can seek.
        /// </summary>
        /// <param name="size">The size the provider says the file has. Not always known, it can be 0 or less.</param>
        private static Stream? OpenSeekableStream(Context context, Android.Net.Uri uri, long size)
        {
            //Most providers give access to the file itself, which can seek
            try
            {
                using Android.OS.ParcelFileDescriptor? descriptor = context.ContentResolver?.OpenFileDescriptor(uri, "r");
                if (descriptor != null)
                {
                    //The stream owns the file descriptor from now on
                    var stream = new FileStream(new SafeFileHandle(new IntPtr(descriptor.DetachFd()), true), FileAccess.Read);
                    if (stream.CanSeek)
                    {
                        Serilog.Log.Information("Restore - Reading the file in place, {Size} bytes", stream.Length);
                        return stream;
                    }

                    stream.Dispose();
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Information(ex, "Restore - The file can't be read in place");
            }

            //Others only give a stream of bytes (cloud storage): keep a copy of the file, which is removed when it is closed
            using Stream? input = context.ContentResolver?.OpenInputStream(uri);
            if (input == null)
            {
                return null;
            }

            Serilog.Log.Information("Restore - Copying the file before unpacking it");
            Progressbar.UpdateProgressBar.MessageBody = Platform.AppContext.GetString(Resource.String.copying_backup_file);

            //Removed when closed, so a copy that fails halfway is not left behind
            var copy = new FileStream(TempFolder + ".zip", FileMode.Create, FileAccess.ReadWrite, FileShare.None, BufferSize, FileOptions.DeleteOnClose);
            try
            {
                CopyWithProgress(input, copy, size);
                copy.Position = 0;
                return copy;
            }
            catch
            {
                copy.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Extracts all files of the zip archive to the folder.
        /// </summary>
        /// <exception cref="InvalidDataException">An entry would end up outside of the folder.</exception>
        private static void ExtractArchive(Stream archiveStream, string destinationFolder)
        {
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read);

            long totalBytes = archive.Entries.Sum(entry => entry.Length);
            long extractedBytes = 0;

            string root = Path.GetFullPath(destinationFolder) + Path.DirectorySeparatorChar;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                //A folder has no name
                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                //Never write outside of the folder, whatever the entry is called
                string destination = Path.GetFullPath(Path.Combine(destinationFolder, entry.FullName));
                if (!destination.StartsWith(root, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"The entry '{entry.FullName}' is outside of the folder");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                Progressbar.UpdateProgressBar.MessageBody = entry.Name;

                using Stream input = entry.Open();
                using FileStream output = File.Create(destination);

                //Report while a big file (map tiles) is written. 100 closes the progress bar, which is done when everything is unpacked
                var buffer = new byte[BufferSize];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    output.Write(buffer, 0, read);
                    extractedBytes += read;
                    if (totalBytes > 0)
                    {
                        Progressbar.UpdateProgressBar.Progress = Math.Min(99.0, 100.0 * extractedBytes / totalBytes);
                    }
                }
            }
        }

        private static void CopyWithProgress(Stream input, Stream output, long size)
        {
            var buffer = new byte[BufferSize];
            long copiedBytes = 0;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                copiedBytes += read;
                if (size > 0)
                {
                    Progressbar.UpdateProgressBar.Progress = Math.Min(99.0, 100.0 * copiedBytes / size);
                }
            }
        }

        /// <summary>
        /// Backups store every file in the root of the archive. Put the map tiles and the elevation files in the folders the restore expects.
        /// Archives that already have these folders are not changed.
        /// </summary>
        private static void SortFlatFiles()
        {
            string mapFolder = Path.Combine(TempFolder, Path.GetFileName(Fragment_Preferences.MapFolder));
            string elevationFolder = Path.Combine(TempFolder, Fragment_Preferences.GeoTiffFolder);

            foreach (string file in Directory.GetFiles(TempFolder))
            {
                string? destinationFolder = Path.GetExtension(file).ToLowerInvariant() switch
                {
                    TileCache.MbTilesFileExtension => mapFolder,
                    ".tif" or ".tiff" => elevationFolder,
                    _ => null,
                };

                if (destinationFolder == null)
                {
                    continue;
                }

                Directory.CreateDirectory(destinationFolder);
                File.Move(file, Path.Combine(destinationFolder, Path.GetFileName(file)), overwrite: true);
            }
        }
    }
}
