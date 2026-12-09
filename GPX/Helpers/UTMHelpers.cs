//AI-OVERHAULED (Claude, 2026-12-05): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using CoordinateSharp;
using hajk.Data;
using hajk.Models;
using Serilog;
using System.Globalization;

namespace hajk.GPX
{
    /// <summary>
    /// Conversions between UTM and Lat/Lng positions.
    /// </summary>
    public static class UTMHelpers
    {
        //Name, description and symbol of a rogaining POI
        private const string RogainingPoi = "Rogaining";

        /// <summary>
        /// Converts a UTM position to Lat/Lng, saves it as a rogaining POI and adds it to the map.
        /// Await it, never block on it: the UI thread must stay free for the database call to complete.
        /// </summary>
        /// <param name="zoneNumber">UTM zone number, 1 to 60</param>
        /// <param name="latitudeBand">UTM latitude band, a single letter</param>
        /// <param name="easting_m">Meters east, as used in a UTM position (500000 is the center of the zone)</param>
        /// <param name="northing_m">Meters north</param>
        /// <returns>The ID of the saved POI. 0 or less if it was not saved</returns>
        /// <exception cref="ArgumentException">If the position can not exist in UTM</exception>
        public static async Task<int> AddRogainingPOIAsync(int zoneNumber, string latitudeBand, double easting_m, double northing_m)
        {
            UniversalTransverseMercator utm = new(latitudeBand, zoneNumber, easting_m, northing_m);
            Coordinate coordinate = UniversalTransverseMercator.ConvertUTMtoLatLong(utm);
            coordinate.FormatOptions.Format = CoordinateFormatType.Decimal;
            coordinate.FormatOptions.Round = 6;

            Log.Verbose("UTMHelpers - UTM {Utm} is {Latitude}, {Longitude}", utm, coordinate.Latitude, coordinate.Longitude);

            GPXDataPOI poi = new()
            {
                Name = RogainingPoi,
                Description = RogainingPoi,
                Symbol = RogainingPoi,
                Lat = (decimal)coordinate.Latitude.ToDouble(),
                Lon = (decimal)coordinate.Longitude.ToDouble(),
            };

            int id = await POIDatabase.SavePOIAsync(poi);
            if (id > 0)
            {
                await DisplayMapItems.AddPOIToMapAsync();
            }

            return id;
        }

        /// <summary>
        /// Formats a position for a dialog: the GPS position on the first line and the UTM position on the second one.
        /// The UTM line is left out if the position can not be converted. The numbers are always written with a decimal point.
        /// </summary>
        public static string FormatPosition(double latitude, double longitude)
        {
            string text = string.Create(CultureInfo.InvariantCulture, $"GPS: {latitude:0.000000}, {longitude:0.000000}");

            UniversalTransverseMercator? utm = LatLonToUTM(latitude, longitude);
            if (utm != null)
            {
                text += string.Create(CultureInfo.InvariantCulture, $"\nUTM: {utm.LongZone}{utm.LatZone} {utm.Easting:0} E {utm.Northing:0} N");
            }

            return text;
        }

        /// <summary>
        /// Converts a Lat/Lng position to UTM. Returns <c>null</c> if the position can not be converted.
        /// </summary>
        public static UniversalTransverseMercator? LatLonToUTM(double latitude, double longitude)
        {
            try
            {
                Coordinate coordinate = new(latitude, longitude);
                return coordinate.UTM;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "UTMHelpers - Failed to convert {Latitude}, {Longitude} to UTM", latitude, longitude);
                return null;
            }
        }
    }
}
