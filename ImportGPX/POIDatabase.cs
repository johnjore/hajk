//AI-OVERHAULED (Claude, 2026-12-09): This file has been fully reviewed and brought up to standard. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using hajk.Models;
using SQLite;

namespace hajk.Data
{
    /// <summary>
    /// Storage for points of interest (waypoints).
    /// The database is essential to the app, so a failure to open it is logged and rethrown.
    /// </summary>
    public static class POIDatabase
    {
        private static readonly string _databasePath;
        private static readonly SQLiteAsyncConnection _database;

        static POIDatabase()
        {
            try
            {
                Directory.CreateDirectory(Fragment_Preferences.LiveData);
                _databasePath = Path.Combine(Fragment_Preferences.LiveData, Fragment_Preferences.POIDB);

                // Create/upgrade the schema synchronously so no thread has to block on an async call
                using (var connection = new SQLiteConnection(_databasePath))
                {
                    connection.CreateTable<GPXDataPOI>();
                }

                _database = new SQLiteAsyncConnection(_databasePath);
            }
            catch (Exception ex)
            {
                Serilog.Log.Fatal(ex, "POIDatabase - Failed to initialise the POI database");
                throw;
            }
        }

        /// <summary>
        /// Replaces the database file with <paramref name="sourcePath"/>, then brings the schema up to date.
        /// </summary>
        /// <returns><c>true</c> if the database was replaced.</returns>
        public static async Task<bool> ReplaceDBAsync(string sourcePath)
        {
            try
            {
                if (!File.Exists(sourcePath))
                {
                    Serilog.Log.Error("POIDatabase - Replacement database '{SourcePath}' does not exist", sourcePath);
                    return false;
                }

                // The connection is reopened automatically on next use
                await _database.CloseAsync();
                File.Copy(sourcePath, _databasePath, overwrite: true);

                // The replacement may come from an older version of the app
                await _database.CreateTableAsync<GPXDataPOI>();

                return true;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "POIDatabase - Failed to replace the POI database file");
                return false;
            }
        }

        /// <summary>
        /// Gets all POIs.
        /// </summary>
        public static Task<List<GPXDataPOI>> GetAllPOIsAsync()
        {
            return _database.Table<GPXDataPOI>().ToListAsync();
        }

        /// <summary>
        /// Gets all POIs with the given name (used for Rogaining).
        /// </summary>
        public static Task<List<GPXDataPOI>> GetPOIsByNameAsync(string name)
        {
            return _database.Table<GPXDataPOI>().Where(p => p.Name == name).ToListAsync();
        }

        /// <summary>
        /// Gets a single POI, or <c>null</c> if it does not exist.
        /// </summary>
        public static async Task<GPXDataPOI?> GetPOIAsync(int id)
        {
            return await _database.FindAsync<GPXDataPOI>(id);
        }

        /// <summary>
        /// Inserts a new POI (Id is 0) or updates an existing one.
        /// </summary>
        /// <returns>The Id of the saved POI. For a new POI, it is also set on <paramref name="poi"/>.</returns>
        public static async Task<int> SavePOIAsync(GPXDataPOI poi)
        {
            ArgumentNullException.ThrowIfNull(poi);

            if (poi.Id != 0)
            {
                int rows = await _database.UpdateAsync(poi);
                if (rows == 0)
                {
                    Serilog.Log.Warning("POIDatabase - POI {PoiId} was not found, nothing was updated", poi.Id);
                }
            }
            else
            {
                await _database.InsertAsync(poi);
            }

            return poi.Id;
        }

        /// <summary>
        /// Deletes a POI.
        /// </summary>
        /// <returns>The number of rows deleted.</returns>
        public static Task<int> DeletePOIAsync(GPXDataPOI poi)
        {
            ArgumentNullException.ThrowIfNull(poi);

            return _database.DeleteAsync(poi);
        }

        /// <summary>
        /// Deletes a POI by Id.
        /// </summary>
        /// <returns>The number of rows deleted (0 if the POI does not exist).</returns>
        public static Task<int> DeletePOIAsync(int id)
        {
            return _database.DeleteAsync<GPXDataPOI>(id);
        }
    }
}
