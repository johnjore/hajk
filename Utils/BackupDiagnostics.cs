using Android.Content;
using Android.Database;
using Android.Provider;
using AndroidX.DocumentFile.Provider;
using AndroidX.Preference;
using System.Globalization;

namespace hajk
{
    /// <summary>
    /// Temporary diagnostics for the once-a-day backup at startup. Logs everything the check can see, in local time and in UTC,
    /// so that one log shows why a backup is made, or is not made. Every line starts with "BackupDiag". Remove it when the cause is fixed.
    /// The daily check runs first and as it always did: nothing here asks the folder provider anything before it, as that could change
    /// what the check sees (a first request to a provider that fails would be taken by the diagnostics instead of the check).
    /// Every method catches its own exceptions: a diagnostic must never change what the backup does.
    /// Asks the folder provider (a network call for some providers), so not for the UI thread.
    /// </summary>
    internal static class BackupDiagnostics
    {
        private const string TimeFormat = "yyyy-MM-dd HH:mm:ss.fff";

        //How many times the daily check ran in this process. More than 1 means the startup steps ran again without a new start of the app
        private static int _dailyCheckCount;

        //What the listing of the daily check returned, until LogDailyCheck logs it
        private sealed record ListingRecord(string? FolderProblem, int? EntryCount, long Milliseconds, DateTime LocalTime, DateTime UtcTime);

        private static ListingRecord? _lastListing;

        /// <summary>
        /// Keeps what a listing of the backup folder returned: why there is no folder, or the number of entries it returned.
        /// Only keeps values: it asks the folder provider nothing, so the check sees the folder as it always did.
        /// </summary>
        public static void RecordListing(string? folderProblem, DocumentFile[]? entries, long milliseconds)
        {
            _lastListing = new ListingRecord(folderProblem, entries?.Length, milliseconds, DateTime.Now, DateTime.UtcNow);
        }

        /// <summary>
        /// Logs the same as after the daily check, so the two can be compared: the new file, its name, and the files that are left.
        /// </summary>
        public static void LogAfterBackup()
        {
            LogSnapshot("after the backup");
        }

        /// <summary>
        /// Logs what the daily check decided and why, from the values the check itself had. Then logs the time, the process,
        /// the backup folder and every file in it, the way the folder looks right after the check.
        /// </summary>
        /// <param name="counted">The files the check counted (the result of <see cref="SafServices.ListFilesInFolder"/>), or <c>null</c> if it could not list the folder</param>
        /// <param name="newestBackup">The time in the name of the newest counted file</param>
        /// <param name="takenToday">What the check decided</param>
        public static void LogDailyCheck(List<DocumentFile>? counted, DateTime? newestBackup, bool takenToday)
        {
            int checkNumber = Interlocked.Increment(ref _dailyCheckCount);

            Run("daily check", () =>
            {
                Write($"===== daily check number {checkNumber} in this process: it has run, nothing was asked of the folder provider before it =====");

                ListingRecord? listing = _lastListing;
                string? folderProblem = listing?.FolderProblem;
                int? entryCount = listing?.EntryCount;

                if (listing == null)
                {
                    Write($"Daily check: no listing was recorded");
                }
                else
                {
                    string returned = entryCount == null ? "null" : $"{entryCount} entries";
                    Write($"Daily check: the listing of the check, at local {Stamp(listing.LocalTime)} / UTC {Stamp(listing.UtcTime)}: folder problem '{folderProblem ?? "none"}', ListFiles() returned {returned}, in {listing.Milliseconds} ms");
                }

                string counting = counted == null
                    ? "null (no folder is selected, or it can not be listed)"
                    : $"{counted.Count} backup file(s)";
                Write($"Daily check: ListFilesInFolder returned {counting}");

                if (counted != null)
                {
                    foreach (DocumentFile file in counted)
                    {
                        Write($"Daily check: counted '{file.Name}', name time {FromName(SafServices.ParseBackupTimestamp(file.Name))}");
                    }
                }

                DateTime todayLocal = DateTime.Today;
                DateTime todayUtc = DateTime.UtcNow.Date;

                Write($"Daily check: newest name time {FromName(newestBackup)}");
                Write($"Daily check: the logic: newest.Date >= DateTime.Today (local date): {Stamp(newestBackup?.Date)} >= {Stamp(todayLocal)} is {takenToday}");

                bool takenTodayIfUtc = newestBackup?.Date >= todayUtc;
                Write($"Daily check: for comparison, if the names were UTC: newest.Date >= UTC date today: {Stamp(newestBackup?.Date)} >= {Stamp(todayUtc)} is {takenTodayIfUtc}");

                string reason;
                if (takenToday)
                {
                    reason = "the newest backup is from today";
                }
                else if (listing == null)
                {
                    reason = "unknown, the listing was not recorded";
                }
                else if (folderProblem != null)
                {
                    reason = $"the backup folder could not be used: {folderProblem}";
                }
                else if (entryCount == null)
                {
                    reason = "ListFiles() returned null";
                }
                else if (entryCount == 0)
                {
                    reason = "ListFiles() returned no entries: the folder is empty, or the folder provider failed (ListFiles() does not say)";
                }
                else if (counted == null || counted.Count == 0)
                {
                    reason = $"ListFiles() returned {entryCount} entries, but none of them is a backup file";
                }
                else
                {
                    reason = $"the newest backup, {Stamp(newestBackup)}, is not from today";
                }

                string result = takenToday
                    ? "a backup counts as taken today: no backup is made"
                    : "NO backup counts as taken today: a backup is made";
                Write($"Daily check: RESULT {result}. Reason: {reason}");
            });

            LogSnapshot("right after the daily check");
        }

        /// <summary>
        /// Logs the name the folder provider gave to the new backup file. A provider may change the name that was asked for.
        /// </summary>
        public static void LogCreatedFile(string requestedName, DocumentFile created)
        {
            Run("created file", () =>
            {
                bool sameName = string.Equals(requestedName, created.Name, StringComparison.Ordinal);
                Write($"Created file: asked for '{requestedName}', the provider named it '{created.Name}' (same name: {sameName}), mime '{created.Type}', uri '{created.Uri}'");
                Write($"Created file: name time {FromName(SafServices.ParseBackupTimestamp(created.Name))}");
            });
        }

        private static void LogSnapshot(string stage)
        {
            Run("snapshot", () =>
            {
                Write($"===== {stage} =====");
                Run("time", LogTime);
                Run("process", LogProcess);
                Run("backup folder", () => LogBackupFolder(Platform.AppContext));
                Run("working folder", LogWorkingFolder);
                Write($"===== end of {stage} =====");
            });
        }

        private static void LogTime()
        {
            DateTime now = DateTime.Now;
            DateTime utcNow = DateTime.UtcNow;
            TimeZoneInfo zone = TimeZoneInfo.Local;

            Write($"Time: local now {Stamp(now)} (offset {DateTimeOffset.Now:zzz}), UTC now {Stamp(utcNow)}");
            Write($"Time: DateTime.Today (the local date the check uses) {Stamp(DateTime.Today)}, the UTC date {Stamp(utcNow.Date)}");
            Write($"Time: time zone '{zone.Id}' ('{zone.StandardName}'), offset now {zone.GetUtcOffset(now):c}, daylight saving now {zone.IsDaylightSavingTime(now)}");
        }

        private static void LogProcess()
        {
            Write($"App: package '{AppInfo.Current.PackageName}', version {AppInfo.Current.VersionString}, build {AppInfo.Current.BuildString}");
            Write($"Process: daily checks so far in this process {_dailyCheckCount}, thread {System.Environment.CurrentManagedThreadId}, main thread {MainThread.IsMainThread}");

            Run("process start time", () =>
            {
                using System.Diagnostics.Process process = System.Diagnostics.Process.GetCurrentProcess();
                DateTime started = process.StartTime;
                double runningSeconds = (DateTime.Now - started).TotalSeconds;
                Write($"Process: id {System.Environment.ProcessId}, started local {Stamp(started)} / UTC {Stamp(started.ToUniversalTime())}, running for {runningSeconds:F0} s");
            });
        }

        private static void LogBackupFolder(Context context)
        {
            string? selectedUri = PreferenceManager.GetDefaultSharedPreferences(context)?.GetString(SafServices.PrefKeySafFolderUri, null);
            Write($"Folder: the selected backup folder (this is what the daily check lists) is '{selectedUri}'");
            if (string.IsNullOrEmpty(selectedUri))
            {
                return;
            }

            Run("persisted permissions", () => LogPersistedPermissions(context, selectedUri));

            Android.Net.Uri? treeUri = Android.Net.Uri.Parse(selectedUri);
            DocumentFile? rawFolder = treeUri == null ? null : DocumentFile.FromTreeUri(context, treeUri);
            Write($"Folder: DocumentFile.FromTreeUri gives {Describe(rawFolder)}");

            DocumentFile? baseFolder = SafServices.GetBaseFolder(context);
            Write($"Folder: SafServices.GetBaseFolder gives {(baseFolder == null ? "null, so the check lists nothing" : "the folder")}");

            Run("listing", () => LogListing(baseFolder));

            if (treeUri != null)
            {
                Run("provider query", () => LogProviderQuery(context, treeUri));
            }
        }

        private static void LogPersistedPermissions(Context context, string selectedUri)
        {
            IList<UriPermission>? permissions = context.ContentResolver?.PersistedUriPermissions;
            Write($"Permissions: the app holds {permissions?.Count ?? 0} persisted folder permission(s)");
            if (permissions == null)
            {
                return;
            }

            foreach (UriPermission permission in permissions)
            {
                string? uri = permission.Uri?.ToString();
                bool isSelected = string.Equals(uri, selectedUri, StringComparison.Ordinal);
                Write($"Permissions: '{uri}' read {permission.IsReadPermission}, write {permission.IsWritePermission}, granted {FromEpoch(permission.PersistedTime)}, is the selected folder {isSelected}");
            }
        }

        /// <summary>
        /// Lists the folder the way the daily check does, but logs every entry, and why the check counts it or not.
        /// </summary>
        private static void LogListing(DocumentFile? folder)
        {
            if (folder == null)
            {
                Write($"Listing: there is no folder to list");
                return;
            }

            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            DocumentFile[]? entries = folder.ListFiles();
            watch.Stop();

            if (entries == null)
            {
                Write($"Listing: ListFiles() returned null, after {watch.ElapsedMilliseconds} ms");
                return;
            }

            Write($"Listing: ListFiles() returned {entries.Length} entries, in {watch.ElapsedMilliseconds} ms. The check counts a file when its name is in the format {SafServices.BackupTimestampFormat}");

            DateTime todayLocal = DateTime.Today;
            DateTime todayUtc = DateTime.UtcNow.Date;
            int counted = 0;
            int namedTodayLocal = 0;
            int namedTodayUtc = 0;
            int modifiedToday = 0;
            DateTime? newestByName = null;
            long newestModified = 0;

            for (int i = 0; i < entries.Length; i++)
            {
                DocumentFile entry = entries[i];
                string? name = entry.Name;
                DateTime? nameTime = SafServices.ParseBackupTimestamp(name);
                bool isFile = entry.IsFile;
                bool isCounted = isFile && nameTime != null;
                long modified = entry.LastModified();
                DateTime? modifiedLocalDate = ModifiedLocal(modified)?.Date;

                bool nameIsTodayLocal = nameTime?.Date >= todayLocal;
                bool nameIsTodayUtc = nameTime?.Date >= todayUtc;
                bool modifiedIsToday = modifiedLocalDate >= todayLocal;

                Write($"Listing: [{i + 1}/{entries.Length}] name '{name}' ({name?.Length ?? 0} chars), file {isFile}, directory {entry.IsDirectory}, mime '{entry.Type}', size {entry.Length()}");
                Write($"Listing: [{i + 1}/{entries.Length}] modified {FromEpoch(modified)}, name time {FromName(nameTime)}");
                Write($"Listing: [{i + 1}/{entries.Length}] counted by the check {isCounted}, name is today (as local) {nameIsTodayLocal}, name is today (as UTC) {nameIsTodayUtc}, modified is today (local) {modifiedIsToday}, uri '{entry.Uri}'");

                if (isCounted)
                {
                    counted++;
                }

                if (nameIsTodayLocal)
                {
                    namedTodayLocal++;
                }

                if (nameIsTodayUtc)
                {
                    namedTodayUtc++;
                }

                if (modifiedIsToday)
                {
                    modifiedToday++;
                }

                if (nameTime != null && (newestByName == null || nameTime > newestByName))
                {
                    newestByName = nameTime;
                }

                newestModified = Math.Max(newestModified, modified);
            }

            Write($"Listing: summary: {entries.Length} entries, {counted} counted by the check, {namedTodayLocal} named today (as local), {namedTodayUtc} named today (as UTC), {modifiedToday} modified today (local)");
            Write($"Listing: newest by name {FromName(newestByName)}");
            Write($"Listing: newest by modified date {FromEpoch(newestModified)}");
        }

        /// <summary>
        /// Asks the folder provider for the files directly. DocumentFile.ListFiles() swallows an error of the provider and returns
        /// an empty list, this shows the error, and how many rows the provider has.
        /// </summary>
        private static void LogProviderQuery(Context context, Android.Net.Uri treeUri)
        {
            string? treeDocumentId = DocumentsContract.GetTreeDocumentId(treeUri);
            if (treeDocumentId == null)
            {
                Write($"Provider query: the folder uri has no tree document id");
                return;
            }

            Android.Net.Uri? childrenUri = DocumentsContract.BuildChildDocumentsUriUsingTree(treeUri, treeDocumentId);
            Write($"Provider query: tree document id '{treeDocumentId}', children uri '{childrenUri}'");
            if (childrenUri == null)
            {
                return;
            }

            string[] projection =
            [
                DocumentsContract.Document.ColumnDocumentId,
                DocumentsContract.Document.ColumnDisplayName,
                DocumentsContract.Document.ColumnMimeType,
                DocumentsContract.Document.ColumnLastModified,
                DocumentsContract.Document.ColumnSize,
            ];

            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                using ICursor? cursor = context.ContentResolver?.Query(childrenUri, projection, null, null, null);
                watch.Stop();

                if (cursor == null)
                {
                    Write($"Provider query: the provider returned no cursor, after {watch.ElapsedMilliseconds} ms");
                    return;
                }

                Write($"Provider query: the provider returned {cursor.Count} rows, in {watch.ElapsedMilliseconds} ms");

                int idColumn = cursor.GetColumnIndex(DocumentsContract.Document.ColumnDocumentId);
                int nameColumn = cursor.GetColumnIndex(DocumentsContract.Document.ColumnDisplayName);
                int mimeColumn = cursor.GetColumnIndex(DocumentsContract.Document.ColumnMimeType);
                int modifiedColumn = cursor.GetColumnIndex(DocumentsContract.Document.ColumnLastModified);
                int sizeColumn = cursor.GetColumnIndex(DocumentsContract.Document.ColumnSize);

                int row = 0;
                while (cursor.MoveToNext())
                {
                    row++;
                    string? name = ReadString(cursor, nameColumn);
                    long modified = ReadLong(cursor, modifiedColumn);

                    Write($"Provider query: row {row} id '{ReadString(cursor, idColumn)}', name '{name}', mime '{ReadString(cursor, mimeColumn)}', size {ReadLong(cursor, sizeColumn)}, modified {FromEpoch(modified)}, name time {FromName(SafServices.ParseBackupTimestamp(name))}");
                }
            }
            catch (Exception ex)
            {
                watch.Stop();
                Serilog.Log.Warning(ex, "BackupDiag - Provider query: the provider failed after {Milliseconds} ms. ListFiles() would have returned an empty list", watch.ElapsedMilliseconds);
            }
        }

        /// <summary>
        /// The folder the backup is collected in before it is zipped. The daily check does not look at it.
        /// </summary>
        private static void LogWorkingFolder()
        {
            string folder = Fragment_Preferences.Backups;
            bool exists = Directory.Exists(folder);
            Write($"Working folder: '{folder}' exists {exists}. This is the temporary folder the backup is collected in, the daily check does not look at it");
            if (!exists)
            {
                return;
            }

            foreach (string entry in Directory.GetFileSystemEntries(folder))
            {
                bool isDirectory = Directory.Exists(entry);
                DateTime writtenUtc = isDirectory ? Directory.GetLastWriteTimeUtc(entry) : File.GetLastWriteTimeUtc(entry);
                string content = isDirectory
                    ? $"folder with {Directory.GetFiles(entry, "*", SearchOption.AllDirectories).Length} file(s)"
                    : $"file of {new FileInfo(entry).Length} bytes";

                Write($"Working folder: '{Path.GetFileName(entry)}' is a {content}, written UTC {Stamp(writtenUtc)} / local {Stamp(writtenUtc.ToLocalTime())}");
            }
        }

        private static string Describe(DocumentFile? folder)
        {
            return folder == null
                ? "null"
                : $"name '{folder.Name}', directory {folder.IsDirectory}, exists {folder.Exists()}, can read {folder.CanRead()}, can write {folder.CanWrite()}, uri '{folder.Uri}'";
        }

        private static string? ReadString(ICursor cursor, int column)
        {
            return column < 0 || cursor.IsNull(column) ? null : cursor.GetString(column);
        }

        private static long ReadLong(ICursor cursor, int column)
        {
            return column < 0 || cursor.IsNull(column) ? 0 : cursor.GetLong(column);
        }

        /// <summary>
        /// A time without a time zone, as in the name of a backup file. Shows what it would be in UTC if it is a local time,
        /// and what it would be in local time if it is a UTC time.
        /// </summary>
        private static string FromName(DateTime? name)
        {
            if (name is not { } time)
            {
                return "(not a backup file name)";
            }

            string ifLocal;
            string ifUtc;

            try
            {
                ifLocal = Stamp(TimeZoneInfo.ConvertTimeToUtc(time, TimeZoneInfo.Local));
                ifUtc = Stamp(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(time, DateTimeKind.Utc), TimeZoneInfo.Local));
            }
            catch (ArgumentException)
            {
                ifLocal = ifUtc = "(not a valid time in this time zone)";
            }

            return $"{Stamp(time)} [as local time: UTC {ifLocal}] [as UTC: local {ifUtc}]";
        }

        /// <summary>
        /// A time in milliseconds since 1970-01-01 UTC, as a file provider gives the modified date. 0 means the provider does not know.
        /// </summary>
        private static string FromEpoch(long milliseconds)
        {
            DateTime? local = ModifiedLocal(milliseconds);
            return local == null
                ? $"{milliseconds} (unknown)"
                : $"UTC {Stamp(local.Value.ToUniversalTime())} / local {Stamp(local.Value)} ({milliseconds})";
        }

        private static DateTime? ModifiedLocal(long milliseconds)
        {
            if (milliseconds <= 0)
            {
                return null;
            }

            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).LocalDateTime;
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        private static string Stamp(DateTime? time)
        {
            return time?.ToString(TimeFormat, CultureInfo.InvariantCulture) ?? "null";
        }

        private static void Write(FormattableString message)
        {
            Serilog.Log.Information("BackupDiag - {Message}", message.ToString(CultureInfo.InvariantCulture));
        }

        private static void Run(string description, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "BackupDiag - Could not log the {Description}", description);
            }
        }
    }
}
