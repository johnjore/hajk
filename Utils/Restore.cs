//AI-OVERHAULED (Claude, 2026-12-05): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using Android.Content;
using Android.Provider;
using AndroidX.Fragment.App;
using hajk.Fragments;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace hajk
{
    /// <summary>
    /// First half of a restore: the user picks a backup file, it is unpacked to <see cref="TempFolder"/>, and the restore options
    /// dialog (<see cref="Fragment_restore"/>) is shown. The dialog does the actual restore from the unpacked files.
    /// </summary>
    internal static class Restore
    {
        private const string MimeType = "application/zip";

        /// <summary>
        /// The folder a backup is unpacked to. It is emptied before a backup is unpacked, and when the restore is done or cancelled.
        /// </summary>
        internal static readonly string TempFolder = Path.Combine(Fragment_Preferences.rootPath, "Temp");

        /// <summary>
        /// Lets the user pick a backup file, unpacks it and shows the restore options.
        /// </summary>
        public static void ShowRestoreDialog()
        {
            Android.App.Activity? activity = Platform.CurrentActivity;
            if (activity == null)
            {
                Serilog.Log.Error("Restore - There is no current activity to show the file picker on");
                return;
            }

            SafServices.OnFileSelected = uri =>
            {
                //The callback is for this request only
                SafServices.OnFileSelected = null;
                _ = Task.Run(() => UnpackAndShowOptionsAsync(uri));
            };

            SafServices.LaunchFilePicker(activity, MimeType);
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
                    Serilog.Log.Warning("Restore - There is no activity to show the message '{Title}' on", title);
                    return;
                }

                MessageDialog dialog = new(Platform.CurrentActivity);
                _ = dialog.ShowAsync(title, message, iconAttribute, false);
            });
        }

        private static async Task UnpackAndShowOptionsAsync(Android.Net.Uri uri)
        {
            try
            {
                Progressbar.UpdateProgressBar.Progress = 0.0;
                Progressbar.UpdateProgressBar.MessageBody = string.Empty;
                _ = Progressbar.UpdateProgressBar.CreateGUIAsync("Unpacking archive");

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
                    Utils.Misc.EmptyFolder(TempFolder);
                    ShowMessage("Restore failed", "The backup file could not be unpacked. See the log for details.", Android.Resource.Attribute.AlertDialogIcon);
                    return;
                }

                if (!Fragment_restore.HasRestorableData())
                {
                    Utils.Misc.EmptyFolder(TempFolder);
                    ShowMessage("Nothing to restore", "The file does not contain any backup data.", Android.Resource.Attribute.AlertDialogIcon);
                    return;
                }

                await MainThread.InvokeOnMainThreadAsync(() => ShowOptionsDialog());
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Restore - Failed to show the restore options");
                Utils.Misc.EmptyFolder(TempFolder);
            }
        }

        private static void ShowOptionsDialog()
        {
            if (Platform.CurrentActivity is not FragmentActivity activity || activity.IsFinishing)
            {
                Serilog.Log.Error("Restore - There is no activity to show the restore options on");
                Utils.Misc.EmptyFolder(TempFolder);
                return;
            }

            FragmentManager fragmentManager = activity.SupportFragmentManager;
            FragmentTransaction transaction = fragmentManager.BeginTransaction();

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
                (string? name, long size) = QueryFile(context, uri);
                Serilog.Log.Information("Restore - Unpacking '{FileName}', {Size} bytes", name, size);

                //Files of an earlier restore must not end up in this one
                Utils.Misc.EmptyFolder(TempFolder);
                Directory.CreateDirectory(TempFolder);

                using Stream? input = context.ContentResolver?.OpenInputStream(uri);
                if (input == null)
                {
                    Serilog.Log.Error("Restore - Unable to open '{Uri}'", uri);
                    return false;
                }

                //The file can be huge (map tiles), so read it once, and use the bytes read as the progress
                using var counter = new CountingStream(input);
                using IReader reader = ReaderFactory.OpenReader(counter);

                //WriteEntryToDirectory refuses entries that would end up outside of the folder
                var options = new ExtractionOptions
                {
                    ExtractFullPath = true,
                    Overwrite = true,
                };

                while (reader.MoveToNextEntry())
                {
                    if (reader.Entry.IsDirectory || reader.Entry.Key == null)
                    {
                        continue;
                    }

                    Progressbar.UpdateProgressBar.MessageBody = Path.GetFileName(reader.Entry.Key);
                    reader.WriteEntryToDirectory(TempFolder, options);

                    //100 closes the progress bar: that is done when everything is unpacked
                    if (size > 0)
                    {
                        Progressbar.UpdateProgressBar.Progress = Math.Min(99.0, 100.0 * counter.BytesRead / size);
                    }
                }

                SortFlatFiles();

                foreach (string file in Directory.GetFiles(TempFolder, "*", SearchOption.AllDirectories))
                {
                    Serilog.Log.Debug("Restore - Unpacked '{File}'", file);
                }

                return true;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Restore - Failed to unpack the archive");
                return false;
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

        /// <returns>The name and the size in bytes of the file. The name is <c>null</c> and the size -1 if the provider does not know them.</returns>
        private static (string? Name, long Size) QueryFile(Context context, Android.Net.Uri uri)
        {
            using var cursor = context.ContentResolver?.Query(uri, null, null, null, null);
            if (cursor == null || !cursor.MoveToFirst())
            {
                return (null, -1);
            }

            string? name = null;
            long size = -1;

            int nameIndex = cursor.GetColumnIndex(OpenableColumns.DisplayName);
            if (nameIndex >= 0 && !cursor.IsNull(nameIndex))
            {
                name = cursor.GetString(nameIndex);
            }

            int sizeIndex = cursor.GetColumnIndex(OpenableColumns.Size);
            if (sizeIndex >= 0 && !cursor.IsNull(sizeIndex))
            {
                size = cursor.GetLong(sizeIndex);
            }

            return (name, size);
        }

        /// <summary>
        /// Read-only pass-through stream that counts the bytes read. The inner stream is not disposed with it.
        /// </summary>
        private sealed class CountingStream(Stream inner) : Stream
        {
            public long BytesRead { get; private set; }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int read = inner.Read(buffer, offset, count);
                BytesRead += read;
                return read;
            }

            public override int Read(Span<byte> buffer)
            {
                int read = inner.Read(buffer);
                BytesRead += read;
                return read;
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
