//AI-REVIEWED 2026-12-28 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using Android.App;
using Android.Graphics;
using Android.Util;
using hajk;
using Mapsui.Layers;
using System.Globalization;

namespace Utils
{
    public static class Misc
    {
        /// <summary>Converts density independent pixels (dp) to screen pixels.</summary>
        public static int DpToPixels(this Android.Content.Context context, int dp)
        {
            return (int)TypedValue.ApplyDimension(ComplexUnitType.Dip, dp, context.Resources!.DisplayMetrics);
        }

        /// <returns>The name and the size in bytes of the file. The name is <c>null</c> and the size -1 if the provider does not know them.</returns>
        public static (string? Name, long Size) QueryFile(Android.Content.Context context, Android.Net.Uri uri)
        {
            using var cursor = context.ContentResolver?.Query(uri, null, null, null, null);
            if (cursor == null || !cursor.MoveToFirst())
            {
                return (null, -1);
            }

            string? name = null;
            long size = -1;

            int nameIndex = cursor.GetColumnIndex(Android.Provider.IOpenableColumns.DisplayName);
            if (nameIndex >= 0 && !cursor.IsNull(nameIndex))
            {
                name = cursor.GetString(nameIndex);
            }

            int sizeIndex = cursor.GetColumnIndex(Android.Provider.IOpenableColumns.Size);
            if (sizeIndex >= 0 && !cursor.IsNull(sizeIndex))
            {
                size = cursor.GetLong(sizeIndex);
            }

            return (name, size);
        }

        private const string InitialMapFile = "OpenStreetMap.mbtiles";

        /// <summary>
        /// Deletes a folder and everything in it, no confirmation
        /// </summary>
        public static void DeleteFolder(string? directoryName)
        {
            if (string.IsNullOrEmpty(directoryName))
            {
                Serilog.Log.Warning("No directory name provided: '{DirectoryName}'", directoryName);
                return;
            }

            try
            {
                if (Directory.Exists(directoryName))
                {
                    Directory.Delete(directoryName, recursive: true);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Failed to delete folder '{DirectoryName}'", directoryName);
            }
        }

        /// <summary>
        /// Calculate the size of a folder, including its sub folders
        /// </summary>
        /// <returns>The size in bytes. 0 if the folder does not exist or can't be read</returns>
        public static long DirectorySizeBytes(DirectoryInfo? directory)
        {
            if (directory == null || !directory.Exists)
            {
                return 0;
            }

            try
            {
                return directory.EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                //A file can disappear while the folder is enumerated (a tile cache that is being written to), and this is only used to show a size
                Serilog.Log.Information(ex, "Utils - Could not calculate the size of '{Directory}'", directory.FullName);
                return 0;
            }
        }

        /// <summary>
        /// Copies the world map included in the app to <paramref name="mapFolder"/>, unless it is already there
        /// </summary>
        public static void ExtractInitialMap(Activity? activity, string mapFolder)
        {
            try
            {
                string dbFile = System.IO.Path.Combine(mapFolder, InitialMapFile);
                Serilog.Log.Debug("Checking if '{DbFile}' exists", dbFile);

                if (File.Exists(dbFile))
                {
                    Serilog.Log.Debug("Embedded world map already exists");
                    return;
                }

                if (activity?.Assets == null)
                {
                    Serilog.Log.Error("No activity (or assets) to extract the embedded world map from");
                    return;
                }

                Serilog.Log.Debug("Extracting embedded world map");

                //Ensure the destination exists. Startup creates LiveData and GeoTiff, but not MapTiles.
                Directory.CreateDirectory(mapFolder);

                //A file is only visible under its final name when it is complete. An interrupted copy would otherwise be used as the map
                string temporaryFile = dbFile + ".tmp";
                using (Stream asset = activity.Assets.Open(InitialMapFile))
                using (var writeStream = new FileStream(temporaryFile, FileMode.Create, FileAccess.Write))
                {
                    asset.CopyTo(writeStream);
                }

                File.Move(temporaryFile, dbFile, overwrite: true);
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Utils - ExtractInitialMap()");
            }
        }

        public static Bitmap? ConvertStringToBitmap(string? base64)
        {
            if (string.IsNullOrEmpty(base64))
            {
                return null;
            }

            try
            {
                byte[]? decoded = Base64.Decode(base64, Base64Flags.Default);

                return decoded == null ? null : BitmapFactory.DecodeByteArray(decoded, 0, decoded.Length);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Utils - ConvertStringToBitmap()");
            }

            return null;
        }

        /// <summary>
        /// The point a quarter of the way from point 1 to point 2
        /// </summary>
        public static Mapsui.MPoint CalculateQuarter(double y1, double x1, double y2, double x2)
        {
            return new Mapsui.MPoint()
            {
                X = x1 + ((x2 - x1) / 4),
                Y = y1 + ((y2 - y1) / 4),
            };
        }

        /// <summary>
        /// The position on the line from p1 to p2, <paramref name="interval"/> meters from p1
        /// </summary>
        /// <param name="distance">The distance from p1 to p2 in meters</param>
        public static (double Latitude, double Longitude) Interpolate(GPXUtils.Position p1, GPXUtils.Position p2, float distance, double interval)
        {
            //Two identical positions have no line between them
            double fraction = distance > 0 ? interval / distance : 0;

            return (p1.Latitude + (fraction * (p2.Latitude - p1.Latitude)),
                    p1.Longitude + (fraction * (p2.Longitude - p1.Longitude)));
        }

        public static bool ClearTrackRoutesFromMap()
        {
            try
            {
                //Take a copy first, as layers can't be removed while the collection is enumerated
                List<ILayer> layers = hajk.Fragments.Fragment_map.Map.Layers
                    .Where(layer => (layer.Tag as string) is AppSettings.LayerRoute or AppSettings.LayerTrack)
                    .ToList();

                foreach (ILayer layer in layers)
                {
                    hajk.Fragments.Fragment_map.Map.Layers.Remove(layer);
                }

                return true;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Utils - ClearTrackRoutesFromMap()");
                return false;
            }
        }

        public static void PromptToConfirmExit()
        {
            Activity? activity = Platform.CurrentActivity;
            if (activity?.Resources == null)
            {
                Serilog.Log.Information("Utils - PromptToConfirmExit(): there is no activity to show the prompt on");
                return;
            }

            using var alert = new AlertDialog.Builder(activity);
            alert.SetTitle(activity.Resources.GetString(hajk.Resource.String.ExitTitle));
            alert.SetMessage(activity.Resources.GetString(hajk.Resource.String.ExitPrompt));
            alert.SetPositiveButton(hajk.Resource.String.Yes, (sender, args) => _ = ExitAsync());
            alert.SetNegativeButton(hajk.Resource.String.No, (sender, args) => { });
            alert.Create()?.Show();
        }

        private static async Task ExitAsync()
        {
            try
            {
                //Also when the recording is paused
                if (RecordTrack.IsSessionActive)
                {
                    await RecordTrack.StopRecordingAsync();
                }
            }
            catch (Exception ex)
            {
                //Nothing is waiting for this task. Exit anyway
                Serilog.Log.Write(ex.LogLevel(), ex, "Utils - Failed to end the track recording on exit");
            }

            MainThread.BeginInvokeOnMainThread(() => Platform.CurrentActivity?.FinishAffinity());
        }

        /// <summary>
        /// Shows a message for a few seconds. Can be called from any thread.
        /// </summary>
        public static void ShowToast(string message, Android.Widget.ToastLength length = Android.Widget.ToastLength.Long)
        {
            MainThread.BeginInvokeOnMainThread(() => Android.Widget.Toast.MakeText(Platform.AppContext, message, length)?.Show());
        }

        /// <summary>
        /// Reads a whole number that is stored as text in the preferences. The default is used when it is empty,
        /// not a number, or below the minimum.
        /// </summary>
        public static int GetIntPreference(string key, int defaultValue, int minimum)
        {
            string text = Preferences.Get(key, defaultValue.ToString(CultureInfo.InvariantCulture));
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value >= minimum ? value : defaultValue;
        }

        /// <summary>
        /// Formats a distance: kilometers with 2 decimals from 1 km, otherwise whole meters
        /// </summary>
        /// <param name="value">The distance in meters</param>
        public static string KMvsM(double value)
        {
            //999.5 m and up is rounded to 1,000 m, so it is shown in kilometers
            if (value >= 999.5)
            {
                value /= 1000;
                return value.ToString("N2") + "km";
            }

            return value.ToString("N0") + "m";
        }
    }
}
