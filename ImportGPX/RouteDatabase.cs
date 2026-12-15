using hajk.Models;
using SQLite;

namespace hajk.Data
{
    /// <summary>
    /// Storage for routes and tracks.
    /// The database is essential to the app, so a failure to open it is logged and rethrown.
    /// </summary>
    public static class RouteDatabase
    {
        private const string GpxTypeIndexName = "GPXType_index";

        // Every column except the large GPX and ImageBase64String ones (loading those takes too long for list views)
        private const string SummaryQuery =
            $"SELECT {nameof(GPXDataRouteTrack.Id)}, {nameof(GPXDataRouteTrack.GPXType)}, {nameof(GPXDataRouteTrack.Name)}, " +
            $"{nameof(GPXDataRouteTrack.Distance)}, {nameof(GPXDataRouteTrack.Ascent)}, {nameof(GPXDataRouteTrack.Descent)}, " +
            $"{nameof(GPXDataRouteTrack.Description)}, {nameof(GPXDataRouteTrack.NaismithTravelTime)}, " +
            $"{nameof(GPXDataRouteTrack.ShenandoahsScale)}, {nameof(GPXDataRouteTrack.GPXStartLocation)}, {nameof(GPXDataRouteTrack.LineColor)} " +
            $"FROM {nameof(GPXDataRouteTrack)} WHERE {nameof(GPXDataRouteTrack.GPXType)} = ?";

        private static readonly string _databasePath;
        private static readonly SQLiteAsyncConnection _database;

        static RouteDatabase()
        {
            try
            {
                Directory.CreateDirectory(Fragment_Preferences.LiveData);
                _databasePath = Path.Combine(Fragment_Preferences.LiveData, Fragment_Preferences.RouteDB);

                // Create/upgrade the schema synchronously so no thread has to block on an async call
                using (var connection = new SQLiteConnection(_databasePath))
                {
                    connection.CreateTable<GPXDataRouteTrack>();
                    EnsureLineColorColumn(connection);
                    connection.CreateIndex(GpxTypeIndexName, nameof(GPXDataRouteTrack), nameof(GPXDataRouteTrack.GPXType));
                }

                _database = new SQLiteAsyncConnection(_databasePath);
            }
            catch (Exception ex)
            {
                Serilog.Log.Fatal(ex, "RouteDatabase - Failed to initialise the route and track database");
                throw;
            }
        }

        /// <summary>
        /// Replaces the database file with <paramref name="sourcePath"/>, then brings the schema and index up to date.
        /// </summary>
        /// <returns><c>true</c> if the database was replaced.</returns>
        public static async Task<bool> ReplaceDBAsync(string sourcePath)
        {
            try
            {
                if (!File.Exists(sourcePath))
                {
                    Serilog.Log.Error("RouteDatabase - Replacement database '{SourcePath}' does not exist", sourcePath);
                    return false;
                }

                // The connection is reopened automatically on next use
                await _database.CloseAsync();
                File.Copy(sourcePath, _databasePath, overwrite: true);

                // The replacement may come from an older version of the app
                await _database.CreateTableAsync<GPXDataRouteTrack>();
                await EnsureLineColorColumnAsync();
                await _database.CreateIndexAsync(GpxTypeIndexName, nameof(GPXDataRouteTrack), nameof(GPXDataRouteTrack.GPXType));

                return true;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "RouteDatabase - Failed to replace the route and track database file");
                return false;
            }
        }

        // SQLite-net CreateTable does not add columns to an existing table.
        private static void EnsureLineColorColumn(SQLiteConnection connection)
        {
            try
            {
                connection.Execute($"ALTER TABLE {nameof(GPXDataRouteTrack)} ADD COLUMN {nameof(GPXDataRouteTrack.LineColor)} TEXT");
            }
            catch (SQLiteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))
            {
                // Already upgraded.
            }
        }

        private static async Task EnsureLineColorColumnAsync()
        {
            try
            {
                await _database.ExecuteAsync($"ALTER TABLE {nameof(GPXDataRouteTrack)} ADD COLUMN {nameof(GPXDataRouteTrack.LineColor)} TEXT");
            }
            catch (SQLiteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))
            {
                // Already upgraded.
            }
        }

        /// <summary>
        /// Gets all routes, including the GPX and thumbnail columns.
        /// </summary>
        public static Task<List<GPXDataRouteTrack>> GetRoutesAsync()
        {
            return _database.Table<GPXDataRouteTrack>().Where(r => r.GPXType == GPXType.Route).ToListAsync();
        }

        /// <summary>
        /// Gets all tracks, including the GPX and thumbnail columns.
        /// </summary>
        public static Task<List<GPXDataRouteTrack>> GetTracksAsync()
        {
            return _database.Table<GPXDataRouteTrack>().Where(r => r.GPXType == GPXType.Track).ToListAsync();
        }

        /// <summary>
        /// Gets all routes or all tracks without the GPX and thumbnail columns (both are <c>null</c> in the result).
        /// Do not pass these partial records to <see cref="SaveRouteTrackAsync"/>, as it would overwrite the missing columns.
        /// </summary>
        public static Task<List<GPXDataRouteTrack>> GetSummariesAsync(GPXType gpxType)
        {
            return _database.QueryAsync<GPXDataRouteTrack>(SummaryQuery, (int)gpxType);
        }

        /// <summary>
        /// Gets a single route or track, or <c>null</c> if it does not exist.
        /// </summary>
        public static async Task<GPXDataRouteTrack?> GetRouteTrackAsync(int id)
        {
            return await _database.FindAsync<GPXDataRouteTrack>(id);
        }

        /// <summary>
        /// Gets only the thumbnail of a route or track. The GPX column is much larger, and is not read.
        /// </summary>
        /// <returns>The base64 encoded image, or <c>null</c> if there is none or the route or track does not exist.</returns>
        public static Task<string?> GetThumbnailAsync(int id)
        {
            return _database.ExecuteScalarAsync<string?>(
                $"SELECT {nameof(GPXDataRouteTrack.ImageBase64String)} FROM {nameof(GPXDataRouteTrack)} WHERE {nameof(GPXDataRouteTrack.Id)} = ?", id);
        }

        /// <summary>
        /// Gets only the GPX of a route or track. The thumbnail column is not read.
        /// </summary>
        /// <returns>The GPX XML, or <c>null</c> if there is none or the route or track does not exist.</returns>
        public static Task<string?> GetGpxAsync(int id)
        {
            return _database.ExecuteScalarAsync<string?>(
                $"SELECT {nameof(GPXDataRouteTrack.GPX)} FROM {nameof(GPXDataRouteTrack)} WHERE {nameof(GPXDataRouteTrack.Id)} = ?", id);
        }

        /// <summary>
        /// Inserts a new route or track (Id is 0) or updates an existing one.
        /// </summary>
        /// <returns>The Id of the saved record. For a new record, it is also set on <paramref name="routeTrack"/>.</returns>
        public static async Task<int> SaveRouteTrackAsync(GPXDataRouteTrack routeTrack)
        {
            ArgumentNullException.ThrowIfNull(routeTrack);

            if (routeTrack.Id != 0)
            {
                int rows = await _database.UpdateAsync(routeTrack);
                if (rows == 0)
                {
                    Serilog.Log.Warning("RouteDatabase - Route or track {RouteTrackId} was not found, nothing was updated", routeTrack.Id);
                }
            }
            else
            {
                await _database.InsertAsync(routeTrack);
            }

            return routeTrack.Id;
        }

        /// <summary>
        /// Deletes a route or track.
        /// </summary>
        /// <returns>The number of rows deleted.</returns>
        public static Task<int> DeleteRouteTrackAsync(GPXDataRouteTrack routeTrack)
        {
            ArgumentNullException.ThrowIfNull(routeTrack);

            return _database.DeleteAsync(routeTrack);
        }

        /// <summary>
        /// Deletes a route or track by Id.
        /// </summary>
        /// <returns>The number of rows deleted (0 if it does not exist).</returns>
        public static Task<int> DeleteRouteTrackAsync(int id)
        {
            return _database.DeleteAsync<GPXDataRouteTrack>(id);
        }
    }
}
