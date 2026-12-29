using FFI.NVector;
using SharpGPX;
using SharpGPX.GPX1_1;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

//The distance and bearing formulas are from https://danielsaidi.com/blog/2011/02/04/calculate-distance-and-bearing-between-two-positions

namespace GPXUtils
{
    /// <summary>
    /// Map tiles that cover GPX data, and the climb and distance along waypoints.
    /// </summary>
    public static class GPXUtils
    {
        /// <summary>
        /// The tiles at a zoom level that cover the bounds of a GPX.
        /// </summary>
        /// <returns>The tiles, or <c>null</c> if they can't be determined</returns>
        public static AwesomeTiles.TileRange? GetTileRange(int zoom, GpxClass gpx)
        {
            try
            {
                return GetTileRange(zoom, gpx.GetBounds());
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "GPXUtils - GetTileRange() for a GPX");
                return null;
            }
        }

        /// <summary>
        /// The tiles at a zoom level that cover the bounds.
        /// </summary>
        /// <returns>The tiles, or <c>null</c> if they can't be determined</returns>
        public static AwesomeTiles.TileRange? GetTileRange(int zoom, boundsType bounds)
        {
            try
            {
                return CreateTileRange(zoom, (double)bounds.minlat, (double)bounds.minlon, (double)bounds.maxlat, (double)bounds.maxlon);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "GPXUtils - GetTileRange() for bounds");
                return null;
            }
        }

        /// <summary>
        /// The tile at a zoom level that has the position, as a range of one tile.
        /// </summary>
        /// <returns>The tiles, or <c>null</c> if they can't be determined</returns>
        public static AwesomeTiles.TileRange? GetTileRange(int zoom, Position position)
        {
            return CreateTileRange(zoom, position.Latitude, position.Longitude, position.Latitude, position.Longitude);
        }

        private static AwesomeTiles.TileRange? CreateTileRange(int zoom, double minLatitude, double minLongitude, double maxLatitude, double maxLongitude)
        {
            try
            {
                var leftBottom = AwesomeTiles.Tile.CreateAroundLocation(minLatitude, minLongitude, zoom);
                var topRight = AwesomeTiles.Tile.CreateAroundLocation(maxLatitude, maxLongitude, zoom);

                if (leftBottom == null || topRight == null)
                {
                    return null;
                }

                //The y of a tile counts down from the top, so the bottom left tile can have the higher y
                return new AwesomeTiles.TileRange(
                    Math.Min(leftBottom.X, topRight.X),
                    Math.Min(leftBottom.Y, topRight.Y),
                    Math.Max(leftBottom.X, topRight.X),
                    Math.Max(leftBottom.Y, topRight.Y),
                    zoom);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "GPXUtils - GetTileRange() for zoom level {Zoom}", zoom);
                return null;
            }
        }

        /// <summary>
        /// The ascent, descent and distance along the waypoints from one index to another, both included. The indexes can be in any order.
        /// Waypoints without elevation are not used for the ascent and descent, but their distance counts.
        /// The elevations are used as they are: nothing is smoothed.
        /// </summary>
        /// <returns>Ascent and descent in meters, and the distance in meters. All 0 if it can't be calculated</returns>
        public static (int Ascent, int Descent, int Distance) CalculateElevationDistanceData(wptTypeCollection waypoints, int startIndex, int endIndex)
        {
            try
            {
                if (waypoints.Count == 0)
                {
                    return (0, 0, 0);
                }

                if (startIndex > endIndex)
                {
                    (startIndex, endIndex) = (endIndex, startIndex);
                }

                startIndex = Math.Max(startIndex, 0);
                endIndex = Math.Min(endIndex, waypoints.Count - 1);

                decimal ascent = 0;
                decimal descent = 0;
                double distance = 0;
                decimal? previousElevation = null;
                wptType? previous = null;
                var positionHandler = new PositionHandler();

                for (int i = startIndex; i <= endIndex; i++)
                {
                    wptType current = waypoints[i];

                    if (previous != null)
                    {
                        distance += positionHandler.CalculateDistance(ToPosition(previous), ToPosition(current), DistanceType.Meters);
                    }

                    previous = current;

                    if (!current.eleSpecified)
                    {
                        continue;
                    }

                    if (previousElevation != null)
                    {
                        decimal change = current.ele - previousElevation.Value;
                        if (change > 0)
                        {
                            ascent += change;
                        }
                        else
                        {
                            descent -= change;
                        }
                    }

                    previousElevation = current.ele;
                }

                return ((int)ascent, (int)descent, (int)distance);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "GPXUtils - CalculateElevationDistanceData()");
                return (0, 0, 0);
            }
        }

        /// <summary>
        /// The first point of the first route, or if there are no routes, of the first track.
        /// </summary>
        /// <returns>The point, or <c>null</c> if there are no points</returns>
        public static wptType? GetStartPoint(GpxClass gpx)
        {
            return gpx.Routes.SelectMany(route => route.rtept).FirstOrDefault()
                ?? gpx.Tracks.SelectMany(track => track.trkseg).SelectMany(segment => segment.trkpt).FirstOrDefault();
        }

        internal static Position ToPosition(wptType waypoint)
        {
            return new Position((double)waypoint.lat, (double)waypoint.lon, 0, false, null);
        }
    }

    public static class DistanceConverter
    {
        private const double MilesPerKilometer = 0.621371192;
        private const double FeetPerMeter = 3.280839895;

        public static double ConvertKilometersToMiles(double kilometers)
        {
            return kilometers * MilesPerKilometer;
        }

        public static double ConvertMetersToFeet(double meters)
        {
            return meters * FeetPerMeter;
        }
    }

    public enum DistanceType
    {
        Miles = 0,
        Kilometers = 1,
        Meters = 2,
    }

    /// <summary>
    /// A position on the earth, with the elevation if it is known.
    /// </summary>
    public class Position
    {
        public Position(double latitude, double longitude, double elevation, bool eleSpecified, string? geotifffilename)
        {
            Latitude = latitude;
            Longitude = longitude;
            Elevation = elevation;
            ElevationSpecified = eleSpecified;
            GeoTiffFileName = geotifffilename;
        }

        public double Latitude { get; set; }
        public double Longitude { get; set; }
        public double Elevation { get; set; }
        public bool ElevationSpecified { get; set; }
        public string? GeoTiffFileName { get; set; }
    }

    public class PositionHandler
    {
        private const double EarthRadiusInMeters = 6371008.7714;
        private const double MetersPerKilometer = 1000.0;
        private const double MetersPerMile = 1609.344;

        /// <summary>
        /// A location as it is stored: "latitude,longitude", invariant culture.
        /// </summary>
        public static string FormatLatLon(double latitude, double longitude)
        {
            return $"{latitude.ToString(CultureInfo.InvariantCulture)},{longitude.ToString(CultureInfo.InvariantCulture)}";
        }

        /// <summary>
        /// The bearing in degrees clockwise from north, from a point to another one on a flat map (x is east, y is north).
        /// </summary>
        public double CalculateProjectedBearing(double x1, double y1, double x2, double y2)
        {
            double dx = x2 - x1;
            double dy = y2 - y1;

            double angle = double.RadiansToDegrees(Math.Atan2(dx, dy));

            return (angle + 360) % 360;
        }

        /// <summary>
        /// The great-circle distance between two positions, not rounded.
        /// </summary>
        public double CalculateDistance(Position position1, Position position2, DistanceType distanceType)
        {
            double lat1 = double.DegreesToRadians(position1.Latitude);
            double lat2 = double.DegreesToRadians(position2.Latitude);
            double dLat = lat2 - lat1;
            double dLon = double.DegreesToRadians(position2.Longitude) - double.DegreesToRadians(position1.Longitude);

            double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(lat1) * Math.Cos(lat2) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);

            //A rounding error can take it just past 1, and then there is no square root of 1 - a
            a = Math.Min(a, 1.0);

            double meters = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a)) * EarthRadiusInMeters;

            return distanceType switch
            {
                DistanceType.Meters => meters,
                DistanceType.Kilometers => meters / MetersPerKilometer,
                DistanceType.Miles => meters / MetersPerMile,
                _ => throw new ArgumentOutOfRangeException(nameof(distanceType), distanceType, null),
            };
        }

        /// <summary>
        /// The distance from a position written as "latitude,longitude" (with a dot as the decimal separator) to a location.
        /// </summary>
        /// <returns>The distance, or <see cref="double.MaxValue"/> if the text is not a position, so that it sorts last</returns>
        public double CalculateDistance(string? latLon, Android.Locations.Location location, DistanceType distanceType)
        {
            if (!TryParseLatLon(latLon, out Position? position))
            {
                Serilog.Log.Warning("PositionHandler - Failed to calculate the distance, as '{LatLon}' is not a position", latLon);
                return double.MaxValue;
            }

            return CalculateDistance(position, new Position(location.Latitude, location.Longitude, 0, false, null), distanceType);
        }

        private static bool TryParseLatLon(string? latLon, [NotNullWhen(true)] out Position? position)
        {
            position = null;

            string[]? parts = latLon?.Split(',');
            if (parts == null || parts.Length != 2 ||
                !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double latitude) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double longitude))
            {
                return false;
            }

            position = new Position(latitude, longitude, 0, false, null);
            return true;
        }
    }

    //This is from https://www.ffi.no/en/research/n-vector
    public static class CrossTrackCalculations
    {
        private const double MeanEarthRadiusInMeters = 6371e3;

        /// <summary>
        /// The distance from a position to the great circle through two waypoints.
        /// </summary>
        /// <returns>The unit normal to the great circle, and the distance in meters. The distance is not a number if the waypoints are the same point</returns>
        public static Tuple<double[], double> CalculateCrossTrackDistance(wptType a1, wptType a2, Position c)
        {
            NVMath nv = new();

            double[] n_EA1_E = ToNVector(nv, a1);
            double[] n_EA2_E = ToNVector(nv, a2);
            double[] n_EB_E = ToNVector(nv, c);

            //The unit normal to the great circle between n_EA1_E and n_EA2_E
            double[] c_E = nv.unit(Utilities.Cross(n_EA1_E, n_EA2_E));

            //The great circle cross track distance
            double s_xt = (Math.Acos(Utilities.Dot(c_E, n_EB_E)) - Math.PI / 2) * MeanEarthRadiusInMeters;

            return Tuple.Create(c_E, Math.Abs(s_xt));
        }

        /// <summary>
        /// The position where the great circle through two waypoints is closest to a position (the intersection of a1-a2 and c-c_E).
        /// </summary>
        /// <param name="c_E">The unit normal that <see cref="CalculateCrossTrackDistance"/> returned</param>
        public static Position CalculateCrossTrackPosition(wptType a1, wptType a2, Position c, double[] c_E)
        {
            NVMath nv = new();

            double[] n_EA1_E = ToNVector(nv, a1);
            double[] n_EA2_E = ToNVector(nv, a2);
            double[] n_EB1_E = ToNVector(nv, c);
            double[] n_EB2_E = c_E;

            //The intersection of the two paths
            double[] n_EC_E_tmp = nv.unit(Utilities.Cross(Utilities.Cross(n_EA1_E, n_EA2_E), Utilities.Cross(n_EB1_E, n_EB2_E)));

            //n_EC_E_tmp is one of two solutions, the other is -n_EC_E_tmp. The one closest to n_EA1_E has the sign of the dot product of the two
            double[] n_EC_E = Utilities.VecMul(Math.Sign(Utilities.Dot(n_EC_E_tmp, n_EA1_E)), n_EC_E_tmp);

            return new Position(nv.deg(nv.n_E2lat(n_EC_E)), nv.deg(nv.n_E2long(n_EC_E)), 0, false, null);
        }

        /// <summary>
        /// The great-circle distance in meters between a waypoint and a position.
        /// </summary>
        public static double CalculateDistance(wptType a1, Position c_E)
        {
            NVMath nv = new();

            double[] n_EA_E = ToNVector(nv, a1);
            double[] n_EB_E = ToNVector(nv, c_E);

            //Equation (16) in Gade (2010)
            double s_AB = Math.Atan2(Utilities.Norm(Utilities.Cross(n_EA_E, n_EB_E)), Utilities.Dot(n_EA_E, n_EB_E)) * MeanEarthRadiusInMeters;

            return Math.Abs(s_AB);
        }

        /// <summary>
        /// The great-circle distance in meters between two waypoints.
        /// </summary>
        public static double CalculateDistance(wptType a1, wptType a2)
        {
            return CalculateDistance(a1, new Position((double)a2.lat, (double)a2.lon, 0, false, null));
        }

        private static double[] ToNVector(NVMath nv, wptType waypoint)
        {
            return nv.lat_long2n_E(nv.rad((double)waypoint.lat), nv.rad((double)waypoint.lon));
        }

        private static double[] ToNVector(NVMath nv, Position position)
        {
            return nv.lat_long2n_E(nv.rad(position.Latitude), nv.rad(position.Longitude));
        }
    }

    public static class MapInformation
    {
        /// <summary>
        /// Finds the waypoint of a route that is closest to a position.
        /// </summary>
        /// <returns>The waypoint and its index, or <c>(null, -1)</c> if the route has no waypoints</returns>
        public static (Position?, int) FindClosestWayPoint(rteType? route, Position? position)
        {
            try
            {
                if (route == null || position == null || route.rtept.Count == 0)
                {
                    return (null, -1);
                }

                int closestIndex = 0;
                double closestDistance = double.MaxValue;

                for (int i = 0; i < route.rtept.Count; i++)
                {
                    double distance = CrossTrackCalculations.CalculateDistance(route.rtept[i], position);

                    //Not <=, as a waypoint can be exactly on the position
                    if (distance < closestDistance)
                    {
                        closestDistance = distance;
                        closestIndex = i;
                    }
                }

                Serilog.Log.Debug("MapInformation - The closest waypoint is {Index}, {Distance:N2}m away", closestIndex, closestDistance);

                wptType closest = route.rtept[closestIndex];
                return (new Position((double)closest.lat, (double)closest.lon, 0, false, null), closestIndex);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "MapInformation - FindClosestWayPoint()");
                return (null, -1);
            }
        }
    }
}
