//AI-OVERHAULED (Claude, 2026-12-07): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using SharpGPX;
using SharpGPX.GPX1_1;
using SimplifyCSharp;

namespace hajk.GPX
{
    /// <summary>
    /// Takes points out of the routes and tracks that do not change the line that is drawn on the map.
    /// </summary>
    public static class GPXOptimize
    {
        //In degrees. A smaller number keeps more points
        private const double Tolerance = 0.00008;

        /// <summary>
        /// Optimizes a copy of the GPX. The GPX that is passed in is not changed.
        /// </summary>
        public static GpxClass Optimize(GpxClass gpx)
        {
            GpxClass copy = GpxClass.FromXml(gpx.ToXml());
            OptimizeInPlace(copy);

            return copy;
        }

        /// <summary>
        /// Optimizes the GPX itself. Use it for a GPX that nothing else uses, as it saves making a copy.
        /// </summary>
        public static void OptimizeInPlace(GpxClass gpx)
        {
            foreach (trkType track in gpx.Tracks)
            {
                foreach (trksegType segment in track.trkseg)
                {
                    if (OptimizePoints(segment.trkpt) is { } optimized)
                    {
                        segment.trkpt = optimized;
                    }
                }
            }

            foreach (rteType route in gpx.Routes)
            {
                if (OptimizePoints(route.rtept) is { } optimized)
                {
                    route.rtept = optimized;
                }
            }
        }

        private static wptTypeCollection? OptimizePoints(wptTypeCollection? points)
        {
            if (points == null)
            {
                return null;
            }

            //There is nothing to take out of a line with a start and an end
            if (points.Count <= 2)
            {
                return points;
            }

            //https://github.com/rohaanhamid/simplify-csharp
            const bool highQuality = true;
            IList<wptType> reducedPoints = SimplificationHelpers.Simplify<wptType>(
                points,
                (p1, p2) => p1 == p2,
                point => (double)point.lat,
                point => (double)point.lon,
                Tolerance,
                highQuality);

            Serilog.Log.Debug("GPXOptimize - From {From} to {To} points", points.Count, reducedPoints.Count);

            return new wptTypeCollection(reducedPoints);
        }
    }
}
