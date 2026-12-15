using GPXUtils;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using SharpGPX;
using SharpGPX.GPX1_1;

namespace hajk.GPX
{
    internal static partial class Helpers
    {
        private static readonly OxyColor ElevationLineColor = OxyColor.FromArgb(255, 21, 101, 192);
        private static readonly OxyColor ElevationFillColor = OxyColor.FromArgb(128, 144, 202, 249);

        //Room above and below the lowest and highest point, in meters, so that a flat route still has a range to plot
        private const double MinimumElevationMargin_m = 1.0;
        private const double ElevationMarginFraction = 0.1;

        /// <summary>
        /// Creates the elevation profile of a route or track: the elevation against the distance from the start.
        /// All the points of the GPX are in one profile, with the segments of a track one after the other.
        /// Points without elevation are left out of the line, but their distance still counts.
        /// </summary>
        /// <returns>The plot, or <c>null</c> if fewer than two points have an elevation</returns>
        internal readonly record struct ElevationProfilePoint(double DistanceKm, double Latitude, double Longitude, double? ElevationMeters);

        /// <summary>
        /// Creates an elevation profile and retains every GPX point's distance and position for synchronized map selection.
        /// Points without elevation remain in the position data so distance and map selection stay aligned.
        /// </summary>
        public static PlotModel? CreatePlotModel(GpxClass? gpx, out IReadOnlyList<ElevationProfilePoint> profilePoints)
        {
            var positions = new List<ElevationProfilePoint>();
            profilePoints = positions;
            if (gpx == null)
            {
                return null;
            }

            var series = new AreaSeries
            {
                MarkerType = MarkerType.None,
                Color = ElevationLineColor,
                Fill = ElevationFillColor,
            };

            double distance_m = 0;
            double lowest_m = double.MaxValue;
            double highest_m = double.MinValue;
            wptType? previous = null;
            var positionHandler = new PositionHandler();

            foreach (wptType point in GetPoints(gpx))
            {
                double step_m = previous == null ? 0 : positionHandler.CalculateDistance(ToPosition(previous), ToPosition(point), DistanceType.Meters);
                distance_m += step_m;
                previous = point;

                double? elevation_m = point.eleSpecified ? (double)point.ele : null;
                positions.Add(new ElevationProfilePoint(distance_m / 1000.0, (double)point.lat, (double)point.lon, elevation_m));

                //Points without elevation and duplicate positions are retained above, but are not useful in the plotted line.
                if (!elevation_m.HasValue || (series.Points.Count > 0 && step_m <= 0))
                {
                    continue;
                }

                series.Points.Add(new DataPoint(distance_m / 1000.0, elevation_m.Value));
                lowest_m = Math.Min(lowest_m, elevation_m.Value);
                highest_m = Math.Max(highest_m, elevation_m.Value);
            }

            if (series.Points.Count < 2)
            {
                return null;
            }

            double margin_m = Math.Max((highest_m - lowest_m) * ElevationMarginFraction, MinimumElevationMargin_m);
            var plotModel = new PlotModel();
            plotModel.Axes.Add(new LinearAxis { Position = AxisPosition.Bottom, FormatAsFractions = false, Unit = "km" });
            plotModel.Axes.Add(new LinearAxis { Position = AxisPosition.Left, Minimum = lowest_m - margin_m, Maximum = highest_m + margin_m, Unit = "m" });
            plotModel.Series.Add(series);
            return plotModel;
        }

        public static PlotModel? CreatePlotModel(GpxClass? gpx)
        {
            return CreatePlotModel(gpx, out _);
        }

        private static IEnumerable<wptType> GetPoints(GpxClass gpx)
        {
            IEnumerable<wptType> routePoints = gpx.Routes?.SelectMany(route => route.rtept ?? Enumerable.Empty<wptType>()) ?? Enumerable.Empty<wptType>();
            IEnumerable<wptType> trackPoints = gpx.Tracks?.SelectMany(track => track.trkseg).SelectMany(segment => segment.trkpt ?? Enumerable.Empty<wptType>()) ?? Enumerable.Empty<wptType>();

            return routePoints.Concat(trackPoints);
        }

        private static GPXUtils.Position ToPosition(wptType point)
        {
            return new GPXUtils.Position((double)point.lat, (double)point.lon, 0, false, null);
        }
    }
}
