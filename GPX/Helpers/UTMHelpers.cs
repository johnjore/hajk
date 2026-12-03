using CoordinateSharp;
using hajk.Data;
using hajk.Models;


namespace hajk.GPX
{
    public class UTMHelpers
    {
        /// <summary>
        /// Saves a POI at the UTM position. Await it, never block on it: the UI thread must stay free for the database call to complete.
        /// </summary>
        /// <returns>The Id of the saved POI, or 0 if it could not be saved.</returns>
        public static async Task<int> UTMtoLatLonAsync(string? a, int b, long UTMX, long UTMY)
        {
            UniversalTransverseMercator utm = new UniversalTransverseMercator(a, b, UTMX, UTMY);
            Coordinate c = UniversalTransverseMercator.ConvertUTMtoLatLong(utm);
            c.FormatOptions.Format = CoordinateFormatType.Decimal;
            c.FormatOptions.Round = 6;
            Serilog.Log.Verbose($"{c.Latitude}, {c.Longitude}");

            GPXDataPOI p = new()
            {
                Name = "Rogaining",
                Description = "Rogaining",
                Symbol = "Rogaining",
                Lat = (decimal)c.Latitude.ToDouble(),
                Lon = (decimal)c.Longitude.ToDouble()
            };

            int result = await POIDatabase.SavePOIAsync(p);
            _ = DisplayMapItems.AddPOIToMapAsync();

            return result;
        }

        public static UniversalTransverseMercator? LatLontoUTM(double latitude, double longitude)
        {
            try
            {
                Coordinate c = new(latitude, longitude);
                UniversalTransverseMercator utm = c.UTM;
                return utm;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, $"Failed to convert lat: '{latitude}', lon: '{longitude}' to UTM format");
            }

            return null;
        }

    }
}