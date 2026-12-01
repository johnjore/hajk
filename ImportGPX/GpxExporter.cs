using Android.Widget;
using hajk.Data;
using hajk.Models;
using Serilog;
using SharpGPX;
using SharpGPX.GPX1_1;
using System.Globalization;
using System.Text;

namespace hajk
{
    /// <summary>
    /// Exports data to GPX files in the backup folder selected by the user (Storage Access Framework).
    /// </summary>
    public static class GpxExporter
    {
        private const string GpxAuthor = "walkabout";

        /// <summary>
        /// Exports all POIs with the given name (used for Rogaining) to a GPX file in the backup folder.
        /// The user is told about the outcome with a toast.
        /// </summary>
        /// <returns><c>true</c> if the file was written to the backup folder.</returns>
        public static async Task<bool> ExportPOIAsync(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);

            string? tempFile = null;

            try
            {
                if (!SafServices.IsFolderSelected(Platform.AppContext))
                {
                    Log.Warning("GpxExporter - Cannot export POIs, no backup folder has been selected");
                    ShowToast("Select a backup folder in the settings before exporting");
                    return false;
                }

                List<GPXDataPOI> pois = await POIDatabase.GetPOIsByNameAsync(name);
                if (pois.Count == 0)
                {
                    Log.Warning("GpxExporter - No POIs named '{PoiName}' to export", name);
                    ShowToast($"No POIs named '{name}' to export");
                    return false;
                }

                var gpx = new GpxClass()
                {
                    Metadata = new metadataType()
                    {
                        author = new personType(GpxAuthor),
                        name = name,
                    },
                };

                foreach (GPXDataPOI poi in pois)
                {
                    gpx.AddWaypoint(new wptType()
                    {
                        lat = poi.Lat,
                        lon = poi.Lon,
                        name = poi.Name,
                        desc = poi.Description,
                        sym = poi.Symbol,
                    });
                }

                // The file is written to the app's working folder first, then copied to the backup folder.
                // Keep the "POI-" prefix: files named exactly yyMMdd-HHmmss are treated as backups by SafServices.
                string timestamp = DateTime.Now.ToString("yyMMdd-HHmmss", CultureInfo.InvariantCulture);
                string fileName = $"POI-{FileNameSanitizer.Sanitize(name)}-{timestamp}.gpx";

                Directory.CreateDirectory(Fragment_Preferences.ShareFolder);
                tempFile = Path.Combine(Fragment_Preferences.ShareFolder, fileName);

                GpxClass.XmlWriterSettings.Encoding = Encoding.UTF8;
                gpx.ToFile(tempFile);

                if (!await SafServices.CopyFileToSafAsync(Platform.AppContext, tempFile))
                {
                    Log.Error("GpxExporter - Failed to copy '{FileName}' to the backup folder", fileName);
                    ShowToast("Failed to export POIs to the backup folder");
                    return false;
                }

                Log.Information("GpxExporter - Exported {Count} POIs named '{PoiName}' to '{FileName}'", pois.Count, name, fileName);
                ShowToast($"Exported '{fileName}' to the backup folder");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "GpxExporter - Failed to export POIs named '{PoiName}'", name);
                ShowToast("Failed to export POIs");
                return false;
            }
            finally
            {
                DeleteTempFile(tempFile);
            }
        }

        private static void DeleteTempFile(string? path)
        {
            if (path == null)
            {
                return;
            }

            try
            {
                File.Delete(path);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "GpxExporter - Could not delete temporary file '{Path}'", path);
            }
        }

        private static void ShowToast(string message)
        {
            MainThread.BeginInvokeOnMainThread(() => Toast.MakeText(Platform.AppContext, message, ToastLength.Long)?.Show());
        }
    }
}
