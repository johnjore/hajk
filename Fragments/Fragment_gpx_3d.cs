using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using GeoTiffCOG;
using hajk.Data;
using hajk.Models;
using Mapsui.Projections;
using SharpGPX;
using SharpGPX.GPX1_1;
using System.Text.Json;
using SQLite;

namespace hajk.Fragments
{
    /// <summary>Displays a saved route or track on locally cached elevation data in an interactive 3D view.</summary>
    public sealed class Fragment_gpx_3d : AndroidX.Fragment.App.Fragment
    {
        private const string RouteIdArgument = "route_id";
        private const double FineTerrainSpacing = 30;
        private const double CoarseTerrainSpacing = 1_000;
        private const double FineTerrainPadding = 500;
        private const double TerrainPaddingMeters = 3_500;
        private const int MaxFineTerrainIntervals = 48;
        private const int MaxCoarseTerrainIntervals = 12;
        private Android.Webkit.WebView? _webView;

        public static Fragment_gpx_3d Create(int routeId)
        {
            var fragment = new Fragment_gpx_3d();
            var arguments = new Bundle();
            arguments.PutInt(RouteIdArgument, routeId);
            fragment.Arguments = arguments;
            return fragment;
        }

        public override Android.Views.View? OnCreateView(LayoutInflater? inflater, ViewGroup? container, Bundle? savedInstanceState)
        {
            Android.Views.View? view = inflater?.Inflate(Resource.Layout.fragment_gpx_3d, container, false);
            if (view == null)
            {
                return null;
            }

            _webView = view.FindViewById<Android.Webkit.WebView>(Resource.Id.gpx3dWebView);
            Android.Widget.ProgressBar? progress = view.FindViewById<Android.Widget.ProgressBar>(Resource.Id.gpx3dProgress);
            if (_webView != null)
            {
                _webView.SetWebViewClient(new WebViewClientWithProgress(() =>
                {
                    if (progress != null) progress.Visibility = ViewStates.Gone;
                }));
            }
            view.FindViewById<Android.Widget.Button>(Resource.Id.buttonExitGpx3d)!.Click += (_, _) => ParentFragmentManager?.PopBackStack();
            _ = LoadRouteAsync(view);
            return view;
        }

        private async Task LoadRouteAsync(Android.Views.View view)
        {
            try
            {
                int routeId = Arguments?.GetInt(RouteIdArgument) ?? 0;
                GPXDataRouteTrack? record = await RouteDatabase.GetRouteTrackAsync(routeId);
                if (record?.GPX == null)
                {
                    ShowError(view, "The route or track could not be loaded");
                    return;
                }

                // Parse and extract every continuous segment off the UI thread. Large GPX files
                // can contain hundreds of thousands of points.
                var parsedGpx = await Task.Run(() =>
                {
                    GpxClass imported = GpxClass.FromXml(record.GPX);
                    var segments = GetRouteSegments(imported);
                    var allPoints = segments.SelectMany(segment => segment).ToList();
                    var bounds = allPoints.Count > 0 ? GetBounds(allPoints) : (0d, 0d, 0d, 0d);
                    return (Gpx: imported, Segments: segments, Points: allPoints, Bounds: bounds);
                });
                GpxClass gpx = parsedGpx.Gpx;
                var routeSegments = parsedGpx.Segments;
                var points = parsedGpx.Points;
                if (points.Count < 2)
                {
                    ShowError(view, "The route or track has no usable points");
                    return;
                }

                var (routeMinX, routeMinY, routeMaxX, routeMaxY) = parsedGpx.Bounds;
                const double padding = TerrainPaddingMeters;
                double minX = routeMinX - padding;
                double minY = routeMinY - padding;
                double maxX = routeMaxX + padding;
                double maxY = routeMaxY + padding;

                double[] xCoordinates = BuildTerrainAxis(minX, maxX, routeMinX, routeMaxX);
                double[] zCoordinates = BuildTerrainAxis(minY, maxY, routeMinY, routeMaxY);
                Array.Reverse(zCoordinates);

                var elevationFiles = new Dictionary<string, GeoTiff>(StringComparer.Ordinal);
                try
                {
                    var heights = await Task.Run(() => SampleTerrain(xCoordinates, zCoordinates, elevationFiles));
                    float[] validTerrainHeights = heights.Where(float.IsFinite).OrderBy(height => height).ToArray();
                    if (validTerrainHeights.Length == 0)
                    {
                        ShowError(view, "No downloaded elevation tiles cover this route. Download its offline elevation data first.");
                        return;
                    }

                    double fallbackElevation = validTerrainHeights[validTerrainHeights.Length / 2];
                    double originX = (minX + maxX) / 2;
                    double originY = (minY + maxY) / 2;
                    double[] localXCoordinates = xCoordinates.Select(x => x - originX).ToArray();
                    double[] localZCoordinates = zCoordinates.Select(y => y - originY).ToArray();

                    var routeGeometry = await Task.Run(() =>
                    {
                        var renderedSegments = new List<object>();
                        int renderedPoints = 0;
                        int terrainElevations = 0;
                        int interpolatedElevations = 0;
                        int terrainSurfaceCorrections = 0;

                        foreach (var sourceSegment in routeSegments)
                        {
                            var segment = new List<(double X, double Z, double? H)>(sourceSegment.Count);
                            foreach (var point in sourceSegment)
                            {
                                var (x, y) = SphericalMercator.FromLonLat(point.Longitude, point.Latitude);
                                double? elevation = point.Elevation;
                                if (record.GPXType == GPXType.Route || !elevation.HasValue)
                                {
                                    // Routes use the local elevation model, as they do during import.
                                    // Recorded tracks retain their GPX elevation and only use terrain as a fallback.
                                    double? terrainElevation = ReadLocalElevation(point.Latitude, point.Longitude, elevationFiles);
                                    if (terrainElevation.HasValue)
                                    {
                                        elevation = terrainElevation;
                                        terrainElevations++;
                                    }
                                }

                                segment.Add((x - originX, y - originY, elevation));
                            }

                            interpolatedElevations += FillMissingRouteElevations(segment, fallbackElevation);
                            if (segment.Count >= 2)
                            {
                                // Conform the line to the same piecewise-linear triangles used by the
                                // terrain renderer. Preserve higher GPX elevations; lift only points
                                // that would otherwise be buried in the displayed terrain.
                                var drapedSegment = ConformSegmentToTerrainMesh(
                                    segment, localXCoordinates, localZCoordinates, heights,
                                    out int segmentSurfaceCorrections);
                                terrainSurfaceCorrections += segmentSurfaceCorrections;

                                // Serialize compact numeric triples instead of one JSON object per point.
                                // This substantially reduces JSON size and WebView object allocation for large files.
                                var coordinates = new float[drapedSegment.Count * 3];
                                for (int i = 0; i < drapedSegment.Count; i++)
                                {
                                    coordinates[i * 3] = (float)drapedSegment[i].X;
                                    coordinates[i * 3 + 1] = (float)drapedSegment[i].H!.Value;
                                    coordinates[i * 3 + 2] = (float)drapedSegment[i].Z;
                                }

                                renderedSegments.Add(new { coordinates });
                                renderedPoints += drapedSegment.Count;
                            }
                        }

                        return (
                            Segments: renderedSegments,
                            PointCount: renderedPoints,
                            TerrainElevationCount: terrainElevations,
                            InterpolatedElevationCount: interpolatedElevations,
                            TerrainSurfaceCorrectionCount: terrainSurfaceCorrections,
                            GpxElevationCount: points.Count(point => point.Elevation.HasValue));
                    });
                    var renderedRouteSegments = routeGeometry.Segments;
                    int renderedRoutePoints = routeGeometry.PointCount;
                    Serilog.Log.Information(
                        "Fragment_gpx_3d - Prepared {SegmentCount} GPX segments and {PointCount} points; {GpxElevationCount} GPX elevations, {TerrainElevationCount} terrain fallbacks, {InterpolatedElevationCount} interpolated elevations, {TerrainSurfaceCorrectionCount} terrain-surface corrections",
                        renderedRouteSegments.Count, renderedRoutePoints,
                        routeGeometry.GpxElevationCount,
                        routeGeometry.TerrainElevationCount, routeGeometry.InterpolatedElevationCount,
                        routeGeometry.TerrainSurfaceCorrectionCount);

                    var pois = Preferences.Get("DrawPOIOnGui", Fragment_Preferences.DrawPOIonGui_b)
                        ? await POIDatabase.GetAllPOIsAsync()
                        : new List<GPXDataPOI>();
                    var poiPoints = await Task.Run(() =>
                    {
                        var result = new List<object>();
                        foreach (GPXDataPOI poi in pois)
                        {
                            var (poiX, poiY) = SphericalMercator.FromLonLat((double)poi.Lon, (double)poi.Lat);
                            if (poiX < minX || poiX > maxX || poiY < minY || poiY > maxY) continue;
                            double? poiElevation = ReadLocalElevation((double)poi.Lat, (double)poi.Lon, elevationFiles);
                            if (poiElevation.HasValue)
                            {
                                result.Add(new
                                {
                                    x = poiX - (minX + maxX) / 2,
                                    z = poiY - (minY + maxY) / 2,
                                    h = poiElevation.Value,
                                    name = poi.Name ?? string.Empty
                                });
                            }
                        }

                        return result;
                    });

                    var mapTiles = await Task.Run(() => LoadMapTiles(minX, minY, maxX, maxY));
                    var detailMapTiles = await Task.Run(() => LoadHighResolutionMapTiles(routeSegments));
                    var data = new
                    {
                        gridWidth = xCoordinates.Length,
                        gridHeight = zCoordinates.Length,
                        xCoordinates = xCoordinates.Select(x => x - (minX + maxX) / 2).ToArray(),
                        zCoordinates = zCoordinates.Select(y => y - (minY + maxY) / 2).ToArray(),
                        originX = (minX + maxX) / 2,
                        originY = (minY + maxY) / 2,
                        minX = minX - (minX + maxX) / 2,
                        minY = minY - (minY + maxY) / 2,
                        maxX = maxX - (minX + maxX) / 2,
                        maxY = maxY - (minY + maxY) / 2,
                        heights = heights.Select(height => float.IsFinite(height) ? (float?)height : null).ToArray(),
                        baseElevation = fallbackElevation,
                        routeSegments = renderedRouteSegments,
                        routePointCount = renderedRoutePoints,
                        pois = poiPoints,
                        map = mapTiles,
                        detailMap = detailMapTiles,
                        color = record.LineColor ?? (record.GPXType == GPXType.Route ? "Blue" : "Red"),
                        name = record.Name ?? string.Empty
                    };

                    string json = await Task.Run(() => JsonSerializer.Serialize(data));
                    string html = ViewerHtml.Replace("__GPX_DATA__", json, StringComparison.Ordinal);
                    if (_webView == null || !IsAdded)
                    {
                        return;
                    }

                    _webView.Settings.JavaScriptEnabled = true;
                    _webView.Settings.DomStorageEnabled = false;
                    _webView.SetBackgroundColor(Android.Graphics.Color.Rgb(225, 235, 242));
                    _webView.LoadDataWithBaseURL("https://appassets.androidplatform.net/", html, "text/html", "UTF-8", null);
                }
                finally
                {
                    foreach (GeoTiff tile in elevationFiles.Values)
                    {
                        tile.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Fragment_gpx_3d - Failed to create 3D view");
                ShowError(view, "Unable to create the 3D view");
            }
        }

        private static List<List<(double Latitude, double Longitude, double? Elevation)>> GetRouteSegments(GpxClass gpx)
        {
            var result = new List<List<(double Latitude, double Longitude, double? Elevation)>>();

            static void AddSegment(IEnumerable<wptType> source, List<List<(double Latitude, double Longitude, double? Elevation)>> destination)
            {
                var current = new List<(double Latitude, double Longitude, double? Elevation)>();
                foreach (wptType point in source)
                {
                    double latitude = (double)point.lat;
                    double longitude = (double)point.lon;
                    if (!double.IsFinite(latitude) || !double.IsFinite(longitude) ||
                        latitude < -90 || latitude > 90 || longitude < -180 || longitude > 180)
                    {
                        if (current.Count >= 2) destination.Add(current);
                        current = new List<(double Latitude, double Longitude, double? Elevation)>();
                        continue;
                    }

                    double? elevation = point.eleSpecified && double.IsFinite((double)point.ele)
                        ? (double)point.ele
                        : null;
                    current.Add((latitude, longitude, elevation));
                }

                if (current.Count >= 2) destination.Add(current);
            }

            if (gpx.Routes != null)
            {
                foreach (rteType route in gpx.Routes)
                {
                    if (route.rtept != null) AddSegment(route.rtept, result);
                }
            }

            if (gpx.Tracks != null)
            {
                foreach (trkType track in gpx.Tracks)
                {
                    if (track.trkseg == null) continue;
                    foreach (trksegType segment in track.trkseg)
                    {
                        if (segment.trkpt != null) AddSegment(segment.trkpt, result);
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Fills missing line elevations without joining separate GPX segments.
        /// Local terrain is sampled first; remaining gaps are interpolated by distance.
        /// </summary>
        private static int FillMissingRouteElevations(List<(double X, double Z, double? H)> points, double fallbackElevation)
        {
            int missingCount = points.Count(point => !point.H.HasValue || !double.IsFinite(point.H.Value));
            if (missingCount == 0) return 0;

            int firstKnown = -1;
            for (int i = 0; i < points.Count; i++)
            {
                if (points[i].H.HasValue && double.IsFinite(points[i].H.Value))
                {
                    firstKnown = i;
                    break;
                }
            }

            if (firstKnown < 0)
            {
                for (int i = 0; i < points.Count; i++)
                    points[i] = (points[i].X, points[i].Z, fallbackElevation);
                return missingCount;
            }

            double firstElevation = points[firstKnown].H!.Value;
            for (int i = 0; i < firstKnown; i++)
                points[i] = (points[i].X, points[i].Z, firstElevation);

            int previousKnown = firstKnown;
            for (int i = firstKnown + 1; i < points.Count; i++)
            {
                if (!points[i].H.HasValue || !double.IsFinite(points[i].H.Value)) continue;
                if (i - previousKnown > 1)
                {
                    double totalDistance = 0;
                    for (int j = previousKnown + 1; j <= i; j++)
                    {
                        totalDistance += Math.Sqrt(
                            Math.Pow(points[j].X - points[j - 1].X, 2) +
                            Math.Pow(points[j].Z - points[j - 1].Z, 2));
                    }

                    double startElevation = points[previousKnown].H!.Value;
                    double elevationDelta = points[i].H!.Value - startElevation;
                    double traversedDistance = 0;
                    for (int j = previousKnown + 1; j < i; j++)
                    {
                        traversedDistance += Math.Sqrt(
                            Math.Pow(points[j].X - points[j - 1].X, 2) +
                            Math.Pow(points[j].Z - points[j - 1].Z, 2));
                        double fraction = totalDistance > 0
                            ? traversedDistance / totalDistance
                            : (double)(j - previousKnown) / (i - previousKnown);
                        points[j] = (points[j].X, points[j].Z, startElevation + elevationDelta * fraction);
                    }
                }

                previousKnown = i;
            }

            double lastElevation = points[previousKnown].H!.Value;
            for (int i = previousKnown + 1; i < points.Count; i++)
                points[i] = (points[i].X, points[i].Z, lastElevation);

            return missingCount;
        }

        /// <summary>
        /// Splits route edges at terrain-grid and terrain-triangle boundaries, then raises
        /// only geometry that falls below the exact terrain surface rendered by WebGL.
        /// This keeps the line on the visible surface without disabling depth occlusion.
        /// </summary>
        private static List<(double X, double Z, double? H)> ConformSegmentToTerrainMesh(
            List<(double X, double Z, double? H)> source,
            double[] xCoordinates,
            double[] zCoordinates,
            float[] terrainHeights,
            out int adjustedPointCount)
        {
            adjustedPointCount = 0;
            if (source.Count < 2)
                return new List<(double X, double Z, double? H)>(source);

            var result = new List<(double X, double Z, double? H)>(source.Count);
            var parameters = new List<double>(8);
            var diagonalCrossings = new List<double>(4);
            for (int edge = 0; edge < source.Count - 1; edge++)
            {
                parameters.Clear();
                diagonalCrossings.Clear();
                var start = source[edge];
                var end = source[edge + 1];
                double dx = end.X - start.X;
                double dz = end.Z - start.Z;
                double startElevation = start.H ?? 0;
                double elevationDelta = (end.H ?? startElevation) - startElevation;

                parameters.Add(0);
                parameters.Add(1);
                AddTerrainAxisCrossings(parameters, start.X, end.X, xCoordinates);
                AddTerrainAxisCrossings(parameters, start.Z, end.Z, zCoordinates);
                parameters.Sort();

                // The terrain cell is split into two triangles along tx + tz = 1.
                // Insert those crossings too, since the interpolated surface slope changes there.
                for (int i = 0; i < parameters.Count - 1; i++)
                {
                    double t0 = parameters[i];
                    double t1 = parameters[i + 1];
                    if (t1 - t0 < 1e-10) continue;

                    double middle = (t0 + t1) * 0.5;
                    if (!TryGetTerrainCell(start.X + dx * middle, start.Z + dz * middle,
                        xCoordinates, zCoordinates, out int column, out int row))
                    {
                        continue;
                    }

                    double q0 = TerrainTriangleSide(
                        start.X + dx * t0, start.Z + dz * t0,
                        column, row, xCoordinates, zCoordinates);
                    double q1 = TerrainTriangleSide(
                        start.X + dx * t1, start.Z + dz * t1,
                        column, row, xCoordinates, zCoordinates);

                    if ((q0 < -1e-9 && q1 > 1e-9) || (q0 > 1e-9 && q1 < -1e-9))
                    {
                        double crossing = t0 + (t1 - t0) * (-q0) / (q1 - q0);
                        if (crossing > t0 + 1e-9 && crossing < t1 - 1e-9)
                            diagonalCrossings.Add(crossing);
                    }
                }

                parameters.AddRange(diagonalCrossings);
                parameters.Sort();

                double previousT = double.NaN;
                foreach (double t in parameters)
                {
                    // Consecutive source edges share an endpoint.
                    if (edge > 0 && t <= 1e-9) continue;
                    if (!double.IsNaN(previousT) && Math.Abs(t - previousT) <= 1e-9) continue;
                    previousT = t;

                    double x = start.X + dx * t;
                    double z = start.Z + dz * t;
                    double elevation = startElevation + elevationDelta * t;
                    if (TrySampleTerrainMeshElevation(x, z, xCoordinates, zCoordinates,
                        terrainHeights, out double meshElevation) && elevation < meshElevation)
                    {
                        elevation = meshElevation;
                        adjustedPointCount++;
                    }

                    result.Add((x, z, elevation));
                }
            }

            return result;
        }

        private static void AddTerrainAxisCrossings(
            List<double> parameters, double start, double end, double[] coordinates)
        {
            double delta = end - start;
            if (Math.Abs(delta) < 1e-9) return;

            double minimum = Math.Min(start, end);
            double maximum = Math.Max(start, end);
            foreach (double coordinate in coordinates)
            {
                if (coordinate <= minimum + 1e-8 || coordinate >= maximum - 1e-8) continue;
                double t = (coordinate - start) / delta;
                if (t > 1e-9 && t < 1 - 1e-9) parameters.Add(t);
            }
        }

        private static bool TryGetTerrainCell(
            double x, double z, double[] xCoordinates, double[] zCoordinates,
            out int column, out int row)
        {
            column = FindTerrainInterval(xCoordinates, x, ascending: true);
            row = FindTerrainInterval(zCoordinates, z, ascending: false);
            return column >= 0 && row >= 0;
        }

        private static int FindTerrainInterval(double[] coordinates, double value, bool ascending)
        {
            if (coordinates.Length < 2) return -1;
            if (ascending
                ? value < coordinates[0] || value > coordinates[^1]
                : value > coordinates[0] || value < coordinates[^1])
            {
                return -1;
            }

            int low = 0;
            int high = coordinates.Length - 1;
            while (high - low > 1)
            {
                int middle = low + (high - low) / 2;
                bool afterMiddle = ascending
                    ? value >= coordinates[middle]
                    : value <= coordinates[middle];
                if (afterMiddle) low = middle;
                else high = middle;
            }

            return low;
        }

        private static double TerrainTriangleSide(
            double x, double z, int column, int row,
            double[] xCoordinates, double[] zCoordinates)
        {
            double tx = (x - xCoordinates[column]) /
                (xCoordinates[column + 1] - xCoordinates[column]);
            double tz = (z - zCoordinates[row]) /
                (zCoordinates[row + 1] - zCoordinates[row]);
            return tx + tz - 1;
        }

        private static bool TrySampleTerrainMeshElevation(
            double x, double z, double[] xCoordinates, double[] zCoordinates,
            float[] terrainHeights, out double elevation)
        {
            elevation = 0;
            if (!TryGetTerrainCell(x, z, xCoordinates, zCoordinates, out int column, out int row))
                return false;

            int width = xCoordinates.Length;
            int a = row * width + column;
            int b = a + 1;
            int e = (row + 1) * width + column;
            int d = e + 1;

            double tx = (x - xCoordinates[column]) /
                (xCoordinates[column + 1] - xCoordinates[column]);
            double tz = (z - zCoordinates[row]) /
                (zCoordinates[row + 1] - zCoordinates[row]);

            if (tx + tz <= 1)
            {
                if (!float.IsFinite(terrainHeights[a]) ||
                    !float.IsFinite(terrainHeights[e]) ||
                    !float.IsFinite(terrainHeights[b]))
                {
                    return false;
                }

                elevation =
                    terrainHeights[a] * (1 - tx - tz) +
                    terrainHeights[e] * tz +
                    terrainHeights[b] * tx;
                return true;
            }

            if (!float.IsFinite(terrainHeights[b]) ||
                !float.IsFinite(terrainHeights[e]) ||
                !float.IsFinite(terrainHeights[d]))
            {
                return false;
            }

            elevation =
                terrainHeights[b] * (1 - tz) +
                terrainHeights[e] * (1 - tx) +
                terrainHeights[d] * (tx + tz - 1);
            return true;
        }

        private static (double MinX, double MinY, double MaxX, double MaxY) GetBounds(List<(double Latitude, double Longitude, double? Elevation)> points)
        {
            var projected = points.Select(point => SphericalMercator.FromLonLat(point.Longitude, point.Latitude)).ToList();
            return (projected.Min(point => point.Item1), projected.Min(point => point.Item2),
                projected.Max(point => point.Item1), projected.Max(point => point.Item2));
        }

        private static double[] BuildTerrainAxis(double min, double max, double focusMin, double focusMax)
        {
            focusMin = Math.Max(min, focusMin - FineTerrainPadding);
            focusMax = Math.Min(max, focusMax + FineTerrainPadding);

            double fineSpacing = Math.Max(FineTerrainSpacing, (focusMax - focusMin) / MaxFineTerrainIntervals);
            var coordinates = new List<double>();

            AddTerrainAxisSegment(coordinates, min, focusMin, CoarseTerrainSpacing, MaxCoarseTerrainIntervals);
            AddTerrainAxisSegment(coordinates, focusMin, focusMax, fineSpacing, MaxFineTerrainIntervals);
            AddTerrainAxisSegment(coordinates, focusMax, max, CoarseTerrainSpacing, MaxCoarseTerrainIntervals);
            return coordinates.ToArray();
        }

        private static void AddTerrainAxisSegment(List<double> coordinates, double start, double end, double spacing, int maxIntervals)
        {
            if (end <= start)
            {
                if (coordinates.Count == 0 || coordinates[^1] < end)
                {
                    coordinates.Add(end);
                }
                return;
            }

            int intervals = Math.Clamp((int)Math.Ceiling((end - start) / spacing), 1, maxIntervals);
            for (int i = 0; i <= intervals; i++)
            {
                double value = start + (end - start) * i / intervals;
                if (coordinates.Count == 0 || value - coordinates[^1] > 0.001)
                {
                    coordinates.Add(value);
                }
            }
        }

        private static float[] SampleTerrain(double[] xCoordinates, double[] zCoordinates, Dictionary<string, GeoTiff> openTiles)
        {
            var heights = new float[xCoordinates.Length * zCoordinates.Length];
            for (int row = 0; row < zCoordinates.Length; row++)
            {
                for (int column = 0; column < xCoordinates.Length; column++)
                {
                    var (longitude, latitude) = SphericalMercator.ToLonLat(xCoordinates[column], zCoordinates[row]);
                    heights[row * xCoordinates.Length + column] = (float)(ReadLocalElevation(latitude, longitude, openTiles) ?? float.NaN);
                }
            }

            return heights;
        }

        /// <summary>Reads an already-downloaded GeoTIFF only. This method never starts a network request.</summary>
        private static double? ReadLocalElevation(double latitude, double longitude, Dictionary<string, GeoTiff> openTiles)
        {
            var position = new GPXUtils.Position(latitude, longitude, 0, false, null);
            var tile = GPXUtils.GPXUtils.GetTileRange(Fragment_Preferences.Elevation_Tile_Zoom, position)?.FirstOrDefault();
            if (tile == null)
            {
                return null;
            }

            string file = System.IO.Path.Combine(Fragment_Preferences.LiveData, Fragment_Preferences.GeoTiffFolder,
                $"{tile.Zoom}-{tile.X}-{tile.Y}.tif");
            if (!File.Exists(file))
            {
                return null;
            }

            if (!openTiles.TryGetValue(file, out GeoTiff? geoTiff))
            {
                geoTiff = new GeoTiff(file);
                openTiles.Add(file, geoTiff);
            }

            try
            {
                var (easting, northing) = SphericalMercator.FromLonLat(longitude, latitude);
                float elevation = geoTiff.GetElevationAtLatLon(northing, easting);
                return float.IsFinite(elevation) && elevation > -1000 && elevation < 10000 ? elevation : null;
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "Fragment_gpx_3d - No elevation sample at {Latitude}, {Longitude}", latitude, longitude);
                return null;
            }
        }


        private const int DetailMapZoom = 16;
        private const int OuterDetailMapZoom = 15;
        private const int DetailAtlasColumns = 4;
        private const int DetailTilesPerAtlas = DetailAtlasColumns * DetailAtlasColumns;
        private const double DetailMapCorridorRadiusMeters = 1000;
        private const double OuterDetailMapCorridorRadiusMeters = 2000;

        /// <summary>
        /// Loads cached zoom-16 tiles within 1 km and zoom-15 tiles within 2 km of every
        /// GPX segment. The renderer clips the zoom-15 surface wherever zoom-16 tiles exist,
        /// so the two detail levels occupy one non-overlapping terrain surface.
        /// </summary>
        private static object? LoadHighResolutionMapTiles(
            IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> routeSegments)
        {
            string databasePath = System.IO.Path.Combine(Fragment_Preferences.MapFolder,
                TileCache.GetBrowseSourceName() + TileCache.MbTilesFileExtension);
            if (!File.Exists(databasePath) || routeSegments.Count == 0)
            {
                return null;
            }

            SQLiteConnection? connection = null;
            try
            {
                connection = new SQLiteConnection(databasePath, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex, true);
                const double worldSize = 40075016.68557849;
                var availableTiles = new List<(int Zoom, int X, int Y, byte[] Data)>();
                const int QueryBatchSize = 350;

                // The fine level is restricted to the inner corridor. The coarser level
                // covers the wider corridor and is clipped against the fine level in WebGL.
                foreach (var level in new[]
                {
                    (Zoom: DetailMapZoom, RadiusMeters: DetailMapCorridorRadiusMeters),
                    (Zoom: OuterDetailMapZoom, RadiusMeters: OuterDetailMapCorridorRadiusMeters)
                })
                {
                    int tileCount = 1 << level.Zoom;
                    double tileSize = worldSize / tileCount;
                    double halfWorld = worldSize / 2;
                    var selectedTiles = new HashSet<(int X, int Y)>();

                    foreach (var segment in routeSegments)
                    {
                        for (int i = 1; i < segment.Count; i++)
                        {
                            var start = segment[i - 1];
                            var end = segment[i];
                            var (startX, startY) = SphericalMercator.FromLonLat(start.Longitude, start.Latitude);
                            var (endX, endY) = SphericalMercator.FromLonLat(end.Longitude, end.Latitude);

                            // Web Mercator distances are enlarged by sec(latitude). Use the
                            // more conservative endpoint latitude for this GPX segment.
                            double maximumLatitude = Math.Max(Math.Abs(start.Latitude), Math.Abs(end.Latitude));
                            double cosine = Math.Cos(maximumLatitude * Math.PI / 180);
                            if (!double.IsFinite(cosine) || cosine <= 0) continue;
                            double projectedRadius = level.RadiusMeters / cosine;

                            int minTileX = Math.Clamp((int)Math.Floor((Math.Min(startX, endX) - projectedRadius + halfWorld) / tileSize), 0, tileCount - 1);
                            int maxTileX = Math.Clamp((int)Math.Floor((Math.Max(startX, endX) + projectedRadius + halfWorld) / tileSize), 0, tileCount - 1);
                            int minTileY = Math.Clamp((int)Math.Floor((halfWorld - Math.Max(startY, endY) - projectedRadius) / tileSize), 0, tileCount - 1);
                            int maxTileY = Math.Clamp((int)Math.Floor((halfWorld - Math.Min(startY, endY) + projectedRadius) / tileSize), 0, tileCount - 1);

                            for (int tileY = minTileY; tileY <= maxTileY; tileY++)
                            {
                                double tileMaxY = halfWorld - tileY * tileSize;
                                double tileMinY = tileMaxY - tileSize;
                                for (int tileX = minTileX; tileX <= maxTileX; tileX++)
                                {
                                    var key = (X: tileX, Y: tileY);
                                    if (selectedTiles.Contains(key)) continue;

                                    double tileMinX = tileX * tileSize - halfWorld;
                                    double tileMaxX = tileMinX + tileSize;
                                    if (SegmentWithinDistanceOfRectangle(
                                        startX, startY, endX, endY,
                                        tileMinX, tileMinY, tileMaxX, tileMaxY,
                                        projectedRadius))
                                    {
                                        selectedTiles.Add(key);
                                    }
                                }
                            }
                        }
                    }

                    if (selectedTiles.Count == 0) continue;

                    // Bounded SQL batches stay below SQLite's variable limit, including
                    // long GPX files whose corridor crosses many tiles.
                    var candidates = selectedTiles.OrderBy(tile => tile.Y).ThenBy(tile => tile.X).ToList();
                    var rows = new List<MapTile>();
                    for (int offset = 0; offset < candidates.Count; offset += QueryBatchSize)
                    {
                        var batch = candidates.Skip(offset).Take(QueryBatchSize).ToList();
                        var conditions = string.Join(" OR ", batch.Select(_ => "(tile_column = ? AND tile_row = ?)"));
                        var arguments = new object[1 + batch.Count * 2];
                        arguments[0] = level.Zoom;
                        for (int i = 0; i < batch.Count; i++)
                        {
                            arguments[1 + i * 2] = batch[i].X;
                            arguments[2 + i * 2] = tileCount - batch[i].Y - 1; // MBTiles stores TMS rows.
                        }

                        string sql = "SELECT zoom_level, tile_column, tile_row, tile_data FROM tiles WHERE zoom_level = ? AND (" + conditions + ")";
                        lock (connection)
                        {
                            rows.AddRange(connection.Query<MapTile>(sql, arguments));
                        }
                    }

                    var levelTiles = rows
                        .Where(tile => tile.TileData is { Length: > 0 })
                        .GroupBy(tile => (X: tile.TileColumn, Y: tileCount - tile.TileRow - 1))
                        .Select(group => group.First())
                        .ToList();

                    availableTiles.AddRange(levelTiles.Select(tile =>
                        (Zoom: level.Zoom,
                         X: tile.TileColumn,
                         Y: tileCount - tile.TileRow - 1,
                         Data: tile.TileData!)));

                    Serilog.Log.Information(
                        "Fragment_gpx_3d - Selected {AvailableTileCount} cached zoom-{Zoom} tiles ({CandidateTileCount} candidates) within {Radius} m GPX corridor",
                        levelTiles.Count, level.Zoom, selectedTiles.Count, level.RadiusMeters);
                }

                if (availableTiles.Count == 0)
                {
                    return null;
                }

                // Atlas slots are assigned across both zoom levels. This keeps each atlas
                // bounded to 4x4 tiles without requiring separate atlas handling per zoom.
                var orderedTiles = availableTiles
                    .OrderByDescending(tile => tile.Zoom)
                    .ThenBy(tile => tile.Y)
                    .ThenBy(tile => tile.X)
                    .ToList();

                var tiles = orderedTiles.Select((tile, index) => new
                {
                    x = tile.X,
                    y = tile.Y,
                    zoom = tile.Zoom,
                    atlasIndex = index / DetailTilesPerAtlas,
                    atlasColumn = index % DetailAtlasColumns,
                    atlasRow = (index % DetailTilesPerAtlas) / DetailAtlasColumns,
                    src = "data:image/png;base64," + Convert.ToBase64String(tile.Data)
                }).ToList();

                Serilog.Log.Information(
                    "Fragment_gpx_3d - Prepared {Zoom16TileCount} zoom-16 and {Zoom15TileCount} zoom-15 corridor tiles across {AtlasCount} atlases",
                    orderedTiles.Count(tile => tile.Zoom == DetailMapZoom),
                    orderedTiles.Count(tile => tile.Zoom == OuterDetailMapZoom),
                    (tiles.Count + DetailTilesPerAtlas - 1) / DetailTilesPerAtlas);

                return new
                {
                    atlasColumns = DetailAtlasColumns,
                    tiles
                };
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Fragment_gpx_3d - Unable to read high-resolution GPX corridor tiles");
                return null;
            }
            finally
            {
                connection?.Dispose();
            }
        }

        private static bool SegmentWithinDistanceOfRectangle(
            double x0, double y0, double x1, double y1,
            double minX, double minY, double maxX, double maxY,
            double radius)
        {
            double dx = x1 - x0;
            double dy = y1 - y0;
            double tMin = 0;
            double tMax = 1;

            // Liang-Barsky line/rectangle intersection.
            bool Clip(double p, double q)
            {
                if (Math.Abs(p) < 1e-12) return q >= 0;
                double ratio = q / p;
                if (p < 0)
                {
                    if (ratio > tMax) return false;
                    if (ratio > tMin) tMin = ratio;
                }
                else
                {
                    if (ratio < tMin) return false;
                    if (ratio < tMax) tMax = ratio;
                }

                return true;
            }

            if (Clip(-dx, x0 - minX) &&
                Clip(dx, maxX - x0) &&
                Clip(-dy, y0 - minY) &&
                Clip(dy, maxY - y0))
            {
                return true;
            }

            double radiusSquared = radius * radius;
            if (PointRectangleDistanceSquared(x0, y0, minX, minY, maxX, maxY) <= radiusSquared ||
                PointRectangleDistanceSquared(x1, y1, minX, minY, maxX, maxY) <= radiusSquared)
            {
                return true;
            }

            return PointSegmentDistanceSquared(minX, minY, x0, y0, x1, y1) <= radiusSquared ||
                   PointSegmentDistanceSquared(minX, maxY, x0, y0, x1, y1) <= radiusSquared ||
                   PointSegmentDistanceSquared(maxX, minY, x0, y0, x1, y1) <= radiusSquared ||
                   PointSegmentDistanceSquared(maxX, maxY, x0, y0, x1, y1) <= radiusSquared;
        }

        private static double PointRectangleDistanceSquared(
            double x, double y, double minX, double minY, double maxX, double maxY)
        {
            double dx = x < minX ? minX - x : x > maxX ? x - maxX : 0;
            double dy = y < minY ? minY - y : y > maxY ? y - maxY : 0;
            return dx * dx + dy * dy;
        }

        private static double PointSegmentDistanceSquared(
            double x, double y, double x0, double y0, double x1, double y1)
        {
            double dx = x1 - x0;
            double dy = y1 - y0;
            double lengthSquared = dx * dx + dy * dy;
            double t = lengthSquared > 0
                ? Math.Clamp(((x - x0) * dx + (y - y0) * dy) / lengthSquared, 0, 1)
                : 0;
            double nearestX = x0 + t * dx;
            double nearestY = y0 + t * dy;
            double offsetX = x - nearestX;
            double offsetY = y - nearestY;
            return offsetX * offsetX + offsetY * offsetY;
        }

        /// <summary>Loads already-cached raster map tiles for the expanded terrain bounds. This method never downloads tiles.</summary>
        private static object? LoadMapTiles(double minX, double minY, double maxX, double maxY)
        {
            string databasePath = System.IO.Path.Combine(Fragment_Preferences.MapFolder,
                TileCache.GetBrowseSourceName() + TileCache.MbTilesFileExtension);
            if (!File.Exists(databasePath))
            {
                return null;
            }

            SQLiteConnection? connection = null;
            try
            {
                connection = new SQLiteConnection(databasePath, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex, true);
                const double worldSize = 40075016.68557849;
                int desiredZoom = Math.Max(0, Fragment_Preferences.MaxZoom - 3);
                const int MaxMapTilesInTextureAtlas = 64;
                const int MaxMapTilesPerAtlasSide = 16;

                List<MapTile> rows = new();
                int selectedZoom = -1;
                int minTileX = 0, maxTileX = 0, minTileY = 0, maxTileY = 0;
                for (int zoom = desiredZoom; zoom >= 0; zoom--)
                {
                    int count = 1 << zoom;
                    minTileX = Math.Clamp((int)Math.Floor((minX / worldSize + 0.5) * count), 0, count - 1);
                    maxTileX = Math.Clamp((int)Math.Floor((maxX / worldSize + 0.5) * count), 0, count - 1);
                    minTileY = Math.Clamp((int)Math.Floor((0.5 - maxY / worldSize) * count), 0, count - 1);
                    maxTileY = Math.Clamp((int)Math.Floor((0.5 - minY / worldSize) * count), 0, count - 1);
                    int minTmsRow = count - maxTileY - 1;
                    int maxTmsRow = count - minTileY - 1;

                    int tileWidth = maxTileX - minTileX + 1;
                    int tileHeight = maxTileY - minTileY + 1;
                    long tileCountInBounds = (long)tileWidth * tileHeight;
                    if (tileCountInBounds > MaxMapTilesInTextureAtlas ||
                        tileWidth > MaxMapTilesPerAtlasSide || tileHeight > MaxMapTilesPerAtlasSide)
                    {
                        continue;
                    }

                    lock (connection)
                    {
                        rows = connection.Query<MapTile>(
                            "SELECT zoom_level, tile_column, tile_row, tile_data FROM tiles WHERE zoom_level = ? AND tile_column BETWEEN ? AND ? AND tile_row BETWEEN ? AND ?",
                            zoom, minTileX, maxTileX, minTmsRow, maxTmsRow);
                    }

                    if (rows.Count > 0)
                    {
                        selectedZoom = zoom;
                        break;
                    }
                }

                if (selectedZoom < 0)
                {
                    return null;
                }

                int tileCount = 1 << selectedZoom;
                var tiles = rows
                    .Where(tile => tile.TileData is { Length: > 0 })
                    .Select(tile => new
                    {
                        x = tile.TileColumn,
                        y = tileCount - tile.TileRow - 1,
                        src = "data:image/png;base64," + Convert.ToBase64String(tile.TileData!)
                    })
                    .ToList();

                if (tiles.Count == 0)
                {
                    return null;
                }

                return new
                {
                    zoom = selectedZoom,
                    minTileX,
                    minTileY,
                    width = maxTileX - minTileX + 1,
                    height = maxTileY - minTileY + 1,
                    tiles
                };
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Fragment_gpx_3d - Unable to read cached MBTiles imagery");
                return null;
            }
            finally
            {
                connection?.Dispose();
            }
        }

        private sealed class WebViewClientWithProgress : WebViewClient
        {
            private readonly Action _onPageFinished;

            public WebViewClientWithProgress(Action onPageFinished)
            {
                _onPageFinished = onPageFinished;
            }

            public override void OnPageFinished(Android.Webkit.WebView? view, string? url)
            {
                base.OnPageFinished(view, url);
                _onPageFinished();
            }
        }

        private void ShowError(Android.Views.View view, string message)
        {
            if (!IsAdded)
            {
                return;
            }

            Toast.MakeText(view.Context, message, ToastLength.Long)?.Show();
            ParentFragmentManager?.PopBackStack();
        }

        public override void OnDestroyView()
        {
            if (_webView != null)
            {
                _webView.LoadUrl("about:blank");
                _webView.StopLoading();
                _webView.Destroy();
                _webView = null;
            }

            base.OnDestroyView();
        }

        private const string ViewerHtml = """
<!doctype html>
<html>
<head>
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:;">
<style>
html,body{margin:0;width:100%;height:100%;overflow:hidden;background:#dce8ef;font-family:sans-serif}
#scene{position:absolute;inset:0;width:100%;height:100%;display:block;touch-action:none}
#rendering{position:fixed;inset:0;display:flex;align-items:center;justify-content:center;background:#dce8efdd;z-index:5}
#rendering.hidden{display:none}
#rendering .spinner{width:42px;height:42px;border:4px solid #9aabb5;border-top-color:#1565c0;border-radius:50%;animation:spin .8s linear infinite}
@keyframes spin{to{transform:rotate(360deg)}}
#status{position:fixed;left:12px;right:12px;bottom:8px;text-align:center;color:#263238;font-size:11px;text-shadow:0 1px 2px #fff;pointer-events:none}
#fatal{display:none;position:fixed;inset:16px;align-items:center;justify-content:center;text-align:center;padding:18px;background:#fff;color:#263238;border:1px solid #90a4ae;border-radius:8px;z-index:10}
#fatal.visible{display:flex}
</style>
</head>
<body>
<canvas id="scene"></canvas>
<div id="rendering"><div class="spinner"></div></div>
<div id="status"></div>
<div id="fatal"></div>
<script>
'use strict';
const data=__GPX_DATA__;
const canvas=document.getElementById('scene');
const statusElement=document.getElementById('status');
const fatalElement=document.getElementById('fatal');
const loadingElement=document.getElementById('rendering');
const gl=canvas.getContext('webgl',{alpha:false,antialias:true,depth:true,stencil:false,preserveDrawingBuffer:false,powerPreference:'high-performance'})||
         canvas.getContext('experimental-webgl');
function showFatal(message){fatalElement.textContent=message;fatalElement.classList.add('visible');loadingElement.classList.add('hidden');}
if(!gl){
 showFatal('This Android WebView does not provide WebGL. The 3D renderer cannot start on this device.');
}else{
 try{initializeViewer();}catch(error){console.error(error);showFatal('Unable to initialise the 3D renderer: '+(error&&error.message?error.message:'unknown error'));}
}
function initializeViewer(){
 let yaw=-0.35,pitch=0.82,zoom=1,panX=0,panY=0;
 let pointers=new Map(),lastPinch=0,lastCenter=null,framePending=false;
 const worldSize=40075016.68557849;
 const gridWidth=data.gridWidth,gridHeight=data.gridHeight;
 const routeColorMap={
  Black:'#202124',DarkRed:'#8b0000',DarkGreen:'#006400',DarkYellow:'#9a8700',
  DarkBlue:'#00008b',DarkMagenta:'#8b008b',DarkCyan:'#008b8b',LightGray:'#d3d3d3',
  DarkGray:'#555555',Red:'#e53935',Green:'#2e7d32',Yellow:'#fdd835',Blue:'#1565c0',
  Magenta:'#d81b60',Cyan:'#00acc1',White:'#ffffff',Transparent:'#e53935'
 };
 const routeColor=routeColorMap[data.color]||'#e53935';
 const validHeights=data.heights.filter(Number.isFinite);
 const minHeight=validHeights.length?Math.min.apply(null,validHeights):0;
 const maxHeight=validHeights.length?Math.max.apply(null,validHeights):1;
 const baseHeight=Number.isFinite(data.baseElevation)?data.baseElevation:(minHeight+maxHeight)/2;
 const extent=Math.max(data.maxX-data.minX,data.maxY-data.minY,1);
 let viewScale=1,depthRange=Math.max(extent*2,Math.abs(maxHeight-minHeight)*3,1000);
 statusElement.textContent=(data.name?data.name+' · ':'')+data.routePointCount+' GPX points · '+data.routeSegments.length+' segments';

 function compileShader(type,source){
  const shader=gl.createShader(type);
  gl.shaderSource(shader,source);
  gl.compileShader(shader);
  if(!gl.getShaderParameter(shader,gl.COMPILE_STATUS)){
   const message=gl.getShaderInfoLog(shader)||'Unknown shader compilation error';
   gl.deleteShader(shader);
   throw new Error(message);
  }
  return shader;
 }
 function createProgram(vertexSource,fragmentSource,attributes,uniformNames){
  const program=gl.createProgram();
  const vertex=compileShader(gl.VERTEX_SHADER,vertexSource);
  const fragment=compileShader(gl.FRAGMENT_SHADER,fragmentSource);
  gl.attachShader(program,vertex);gl.attachShader(program,fragment);gl.linkProgram(program);
  gl.deleteShader(vertex);gl.deleteShader(fragment);
  if(!gl.getProgramParameter(program,gl.LINK_STATUS)){
   const message=gl.getProgramInfoLog(program)||'Unknown shader link error';
   gl.deleteProgram(program);
   throw new Error(message);
  }
  const result={program,attributes:{},uniforms:{}};
  for(const name of attributes)result.attributes[name]=gl.getAttribLocation(program,name);
  for(const name of uniformNames)result.uniforms[name]=gl.getUniformLocation(program,name);
  return result;
 }
 const cameraUniforms=['uViewport','uPan','uYaw','uPitch','uScale','uZoom','uBaseHeight','uVerticalScale','uDepthRange'];
 const projectionFunction=
  'vec4 projectPoint(vec3 p){'+
  'float c=cos(uYaw),s=sin(uYaw);'+
  'float xx=p.x*c-p.z*s;float zz=p.x*s+p.z*c;'+
  'float v=(p.y-uBaseHeight)*uVerticalScale;'+
  'float sy=v*cos(uPitch)+zz*sin(uPitch);'+
  'float depth=-zz*cos(uPitch)+v*sin(uPitch);'+
  'float xNdc=xx*uScale*uZoom*2.0/uViewport.x+uPan.x;'+
  'float yNdc=sy*uScale*uZoom*2.0/uViewport.y+uPan.y;'+
  'float zNdc=clamp(-depth/uDepthRange,-0.99,0.99);'+
  'return vec4(xNdc,yNdc,zNdc,1.0);}';
 const commonUniformDeclarations=
  'uniform vec2 uViewport;uniform vec2 uPan;uniform float uYaw;uniform float uPitch;'+
  'uniform float uScale;uniform float uZoom;uniform float uBaseHeight;'+
  'uniform float uVerticalScale;uniform float uDepthRange;';
 const terrainProgram=createProgram(
  'attribute vec3 aPosition;attribute vec2 aUv;attribute vec3 aNormal;'+commonUniformDeclarations+
  'varying vec2 vUv;varying float vElevation;varying float vLight;'+projectionFunction+
  'void main(){gl_Position=projectPoint(aPosition);vUv=aUv;vElevation=aPosition.y;'+
  'vec3 n=normalize(aNormal);vLight=0.72+0.28*max(dot(n,normalize(vec3(-0.35,0.85,0.4))),0.0);}',
  'precision mediump float;uniform sampler2D uMap;uniform float uMapReady;'+
  'uniform float uMinHeight;uniform float uMaxHeight;varying vec2 vUv;varying float vElevation;varying float vLight;'+
  'void main(){float t=clamp((vElevation-uMinHeight)/max(1.0,uMaxHeight-uMinHeight),0.0,1.0);'+
  'vec3 low=vec3(0.27,0.43,0.25);vec3 middle=vec3(0.54,0.62,0.35);vec3 high=vec3(0.69,0.66,0.55);'+
  'vec3 heightColor=t<0.58?mix(low,middle,t/0.58):mix(middle,high,(t-0.58)/0.42);'+
  'vec4 mapColor=texture2D(uMap,vUv);vec3 color=mix(heightColor,mapColor.rgb,uMapReady*mapColor.a*0.84);'+
  'gl_FragColor=vec4(color*vLight,1.0);}',
  ['aPosition','aUv','aNormal'],
  cameraUniforms.concat(['uMap','uMapReady','uMinHeight','uMaxHeight'])
 );
 const detailProgram=createProgram(
  'attribute vec3 aPosition;attribute vec2 aUv;attribute vec3 aNormal;'+commonUniformDeclarations+
  'varying vec2 vUv;varying float vLight;'+projectionFunction+
  'void main(){gl_Position=projectPoint(aPosition);vUv=aUv;'+
  'vec3 n=normalize(aNormal);vLight=0.72+0.28*max(dot(n,normalize(vec3(-0.35,0.85,0.4))),0.0);}',
  'precision mediump float;uniform sampler2D uDetailMap;varying vec2 vUv;varying float vLight;'+
  'void main(){vec4 mapColor=texture2D(uDetailMap,vUv);if(mapColor.a<0.5)discard;'+
  'gl_FragColor=vec4(mapColor.rgb*vLight,1.0);}',
  ['aPosition','aUv','aNormal'],
  cameraUniforms.concat(['uDetailMap'])
 );
 const routeProgram=createProgram(
  'attribute vec3 aPosition;attribute vec3 aPrevious;attribute vec3 aNext;attribute float aSide;'+
  commonUniformDeclarations+'uniform float uLineWidthPx;'+
  projectionFunction+
  'void main(){vec4 current=projectPoint(aPosition);vec2 p=current.xy/current.w;'+
  'vec2 before=projectPoint(aPrevious).xy;vec2 after=projectPoint(aNext).xy;'+
  'vec2 d1=p-before;vec2 d2=after-p;float l1=length(d1);float l2=length(d2);'+
  'if(l1<0.00001)d1=d2;else d1/=l1;if(l2<0.00001)d2=d1;else d2/=l2;'+
  'vec2 tangent=d1+d2;if(length(tangent)<0.00001)tangent=d2;else tangent=normalize(tangent);'+
  'vec2 normal=vec2(-tangent.y,tangent.x);float denominator=max(0.5,abs(dot(normal,vec2(-d1.y,d1.x))));'+
  'float miter=min(2.0,1.0/denominator);'+
  'vec2 offset=normal*aSide*miter*uLineWidthPx*vec2(2.0/uViewport.x,2.0/uViewport.y);'+
  'current.xy+=offset*current.w;gl_Position=current;}',
  'precision mediump float;uniform vec4 uColor;void main(){gl_FragColor=uColor;}',
  ['aPosition','aPrevious','aNext','aSide'],
  cameraUniforms.concat(['uLineWidthPx','uColor'])
 );
 const markerProgram=createProgram(
  'attribute vec3 aPosition;'+commonUniformDeclarations+'uniform float uPointSize;'+
  projectionFunction+'void main(){gl_Position=projectPoint(aPosition);gl_PointSize=uPointSize;}',
  'precision mediump float;uniform vec4 uFillColor;uniform vec4 uOutlineColor;'+
  'void main(){vec2 p=gl_PointCoord-vec2(0.5);float d=length(p);if(d>0.5)discard;'+
  'gl_FragColor=d>0.39?uOutlineColor:uFillColor;}',
  ['aPosition'],
  cameraUniforms.concat(['uPointSize','uFillColor','uOutlineColor'])
 );

 // POI labels use the same camera and terrain depth buffer as their markers.
 // Their quads are offset in screen pixels but retain the POI's world-space depth.
 const labelProgram=createProgram(
  'attribute vec3 aPosition;attribute vec2 aCorner;attribute vec2 aUv;'+
  commonUniformDeclarations+'varying vec2 vUv;'+projectionFunction+
  'void main(){vec4 p=projectPoint(aPosition);'+
  'p.xy+=aCorner*vec2(2.0/uViewport.x,2.0/uViewport.y)*p.w;'+
  'gl_Position=p;vUv=aUv;}',
  'precision mediump float;uniform sampler2D uLabelAtlas;varying vec2 vUv;'+
  'void main(){vec4 color=texture2D(uLabelAtlas,vUv);if(color.a<0.08)discard;gl_FragColor=color;}',
  ['aPosition','aCorner','aUv'],
  cameraUniforms.concat(['uLabelAtlas'])
 );

 function setCamera(programInfo){
  const u=programInfo.uniforms,w=canvas.width,h=canvas.height;
  gl.uniform2f(u.uViewport,w,h);
  gl.uniform2f(u.uPan,2*panX/w,-2*panY/h);
  gl.uniform1f(u.uYaw,yaw);gl.uniform1f(u.uPitch,pitch);
  gl.uniform1f(u.uScale,viewScale);gl.uniform1f(u.uZoom,zoom);
  gl.uniform1f(u.uBaseHeight,baseHeight);gl.uniform1f(u.uVerticalScale,1.5);
  gl.uniform1f(u.uDepthRange,depthRange);
 }
 function createArrayBuffer(values){
  const buffer=gl.createBuffer();
  gl.bindBuffer(gl.ARRAY_BUFFER,buffer);
  gl.bufferData(gl.ARRAY_BUFFER,values,gl.STATIC_DRAW);
  return buffer;
 }
 function bindAttribute(buffer,location,size,stride,offset){
  if(location<0)return;
  gl.bindBuffer(gl.ARRAY_BUFFER,buffer);
  gl.enableVertexAttribArray(location);
  gl.vertexAttribPointer(location,size,gl.FLOAT,false,stride,offset);
 }
 function buildTerrain(){
  const count=gridWidth*gridHeight;
  const positions=new Float32Array(count*3);
  const uvs=new Float32Array(count*2);
  const indices=[];
  const map=data.map;
  for(let row=0;row<gridHeight;row++){
   for(let column=0;column<gridWidth;column++){
    const index=row*gridWidth+column;
    const height=data.heights[index];
    positions[index*3]=data.xCoordinates[column];
    positions[index*3+1]=Number.isFinite(height)?height:baseHeight;
    positions[index*3+2]=data.zCoordinates[row];
    if(map){
     const absoluteX=data.xCoordinates[column]+data.originX;
     const absoluteY=data.zCoordinates[row]+data.originY;
     const tileCount=1<<map.zoom;
     const tileX=(absoluteX/worldSize+0.5)*tileCount-map.minTileX;
     const tileY=(0.5-absoluteY/worldSize)*tileCount-map.minTileY;
     uvs[index*2]=tileX/Math.max(1,map.width);
     uvs[index*2+1]=tileY/Math.max(1,map.height);
    }
   }
  }
  for(let row=0;row<gridHeight-1;row++){
   for(let column=0;column<gridWidth-1;column++){
    const a=row*gridWidth+column,b=a+1,d=(row+1)*gridWidth+column+1,e=d-1;
    if(Number.isFinite(data.heights[a])&&Number.isFinite(data.heights[e])&&Number.isFinite(data.heights[b]))indices.push(a,e,b);
    if(Number.isFinite(data.heights[b])&&Number.isFinite(data.heights[e])&&Number.isFinite(data.heights[d]))indices.push(b,e,d);
   }
  }
  const normals=new Float32Array(count*3);
  for(let i=0;i<indices.length;i+=3){
   const ia=indices[i],ib=indices[i+1],ic=indices[i+2];
   const ax=positions[ia*3],ay=positions[ia*3+1],az=positions[ia*3+2];
   const bx=positions[ib*3],by=positions[ib*3+1],bz=positions[ib*3+2];
   const cx=positions[ic*3],cy=positions[ic*3+1],cz=positions[ic*3+2];
   const ux=bx-ax,uy=by-ay,uz=bz-az,vx=cx-ax,vy=cy-ay,vz=cz-az;
   let nx=uy*vz-uz*vy,ny=uz*vx-ux*vz,nz=ux*vy-uy*vx;
   if(ny<0){nx=-nx;ny=-ny;nz=-nz;}
   for(const index of [ia,ib,ic]){normals[index*3]+=nx;normals[index*3+1]+=ny;normals[index*3+2]+=nz;}
  }
  for(let i=0;i<count;i++){
   const length=Math.hypot(normals[i*3],normals[i*3+1],normals[i*3+2]);
   if(length>0){normals[i*3]/=length;normals[i*3+1]/=length;normals[i*3+2]/=length;}
   else{normals[i*3]=0;normals[i*3+1]=1;normals[i*3+2]=0;}
  }
  const indexArray=new Uint16Array(indices);
  const indexBuffer=gl.createBuffer();
  gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER,indexBuffer);
  gl.bufferData(gl.ELEMENT_ARRAY_BUFFER,indexArray,gl.STATIC_DRAW);
  return {
   positionBuffer:createArrayBuffer(positions),
   uvBuffer:createArrayBuffer(uvs),
   normalBuffer:createArrayBuffer(normals),
   indexBuffer,
   indexCount:indexArray.length,
   positions,
   normals,
   indices:indexArray
  };
 }
 const terrain=buildTerrain();

 function interpolateTerrainVertex(a,b,t){
  return a.map((value,index)=>value+(b[index]-value)*t);
 }
 function clipTerrainPolygon(polygon,axis,bound,keepGreater){
  if(!polygon.length)return polygon;
  const result=[];
  let previous=polygon[polygon.length-1];
  let previousInside=keepGreater?previous[axis]>=bound-1e-8:previous[axis]<=bound+1e-8;
  for(const current of polygon){
   const currentInside=keepGreater?current[axis]>=bound-1e-8:current[axis]<=bound+1e-8;
   if(currentInside!==previousInside){
    const denominator=current[axis]-previous[axis];
    if(Math.abs(denominator)>1e-12){
     const t=(bound-previous[axis])/denominator;
     result.push(interpolateTerrainVertex(previous,current,t));
    }
   }
   if(currentInside)result.push(current);
   previous=current;
   previousInside=currentInside;
  }
  return result;
 }
 function splitTerrainPolygon(polygon,axis,bound,keepGreater){
  const inside=[],outside=[];
  if(!polygon.length)return {inside,outside};
  let previous=polygon[polygon.length-1];
  let previousInside=keepGreater?previous[axis]>=bound-1e-8:previous[axis]<=bound+1e-8;
  for(const current of polygon){
   const currentInside=keepGreater?current[axis]>=bound-1e-8:current[axis]<=bound+1e-8;
   if(currentInside!==previousInside){
    const denominator=current[axis]-previous[axis];
    if(Math.abs(denominator)>1e-12){
     const crossing=interpolateTerrainVertex(previous,current,(bound-previous[axis])/denominator);
     inside.push(crossing);
     outside.push(crossing);
    }
   }
   (currentInside?inside:outside).push(current);
   previous=current;
   previousInside=currentInside;
  }
  return {inside,outside};
 }
 function subtractTerrainRectangle(polygon,bounds){
  let remaining=polygon;
  const outside=[];
  for(const [axis,bound,keepGreater] of [
   [0,bounds.minX,true],[0,bounds.maxX,false],
   [2,bounds.minZ,true],[2,bounds.maxZ,false]
  ]){
   const split=splitTerrainPolygon(remaining,axis,bound,keepGreater);
   if(split.outside.length>=3)outside.push(split.outside);
   remaining=split.inside;
   if(remaining.length<3)break;
  }
  // The remaining polygon is inside the high-resolution tile and is deliberately
  // omitted from the background surface.
  return outside;
 }
 function terrainTileBounds(tile){
  const halfWorld=worldSize/2;
  const tileSize=worldSize/(1<<tile.zoom);
  const minX=tile.x*tileSize-halfWorld;
  const maxZ=halfWorld-tile.y*tileSize;
  return {
   minX:minX-data.originX,maxX:minX+tileSize-data.originX,
   minZ:maxZ-tileSize-data.originY,maxZ:maxZ-data.originY,
   size:tileSize
  };
 }
 function getDetailTileLevels(tiles){
  const levels=new Map();
  for(const tile of (tiles||[])){
   if(tile.failed)continue;
   let level=levels.get(tile.zoom);
   if(!level){
    const count=1<<tile.zoom;
    level={zoom:tile.zoom,count,tileSize:worldSize/count,lookup:new Map()};
    levels.set(tile.zoom,level);
   }
   level.lookup.set(tile.x+'/'+tile.y,tile);
  }
  return [...levels.values()].sort((a,b)=>a.zoom-b.zoom);
 }
 function getDetailTileRange(bounds,level){
  const halfWorld=worldSize/2;
  const minX=bounds.minX+data.originX,maxX=bounds.maxX+data.originX;
  const minY=bounds.minZ+data.originY,maxY=bounds.maxZ+data.originY;
  return {
   minX:Math.max(0,Math.min(level.count-1,Math.floor((minX+halfWorld)/level.tileSize))),
   maxX:Math.max(0,Math.min(level.count-1,Math.floor((maxX+halfWorld)/level.tileSize))),
   minY:Math.max(0,Math.min(level.count-1,Math.floor((halfWorld-maxY)/level.tileSize))),
   maxY:Math.max(0,Math.min(level.count-1,Math.floor((halfWorld-minY)/level.tileSize)))
  };
 }
 function getTerrainPolygonBounds(polygon){
  return {
   minX:Math.min(...polygon.map(vertex=>vertex[0])),
   maxX:Math.max(...polygon.map(vertex=>vertex[0])),
   minZ:Math.min(...polygon.map(vertex=>vertex[2])),
   maxZ:Math.max(...polygon.map(vertex=>vertex[2]))
  };
 }
 function subtractDetailCoverage(pieces,sourceBounds,levels){
  for(const level of levels){
   const range=getDetailTileRange(sourceBounds,level);
   for(let tileY=range.minY;tileY<=range.maxY&&pieces.length;tileY++){
    for(let tileX=range.minX;tileX<=range.maxX&&pieces.length;tileX++){
     const tile=level.lookup.get(tileX+'/'+tileY);
     if(!tile)continue;
     const bounds=terrainTileBounds(tile);
     const nextPieces=[];
     for(const polygon of pieces){
      const polygonBounds=getTerrainPolygonBounds(polygon);
      if(polygonBounds.maxX<=bounds.minX+1e-8||polygonBounds.minX>=bounds.maxX-1e-8||
         polygonBounds.maxZ<=bounds.minZ+1e-8||polygonBounds.minZ>=bounds.maxZ-1e-8){
       nextPieces.push(polygon);
      }else{
       nextPieces.push(...subtractTerrainRectangle(polygon,bounds));
      }
     }
     pieces=nextPieces;
    }
   }
  }
  return pieces;
 }
 function buildBaseTerrainMesh(){
  const positions=[],uvs=[],normals=[];
  const map=data.map;
  const detailTiles=data.detailMap&&data.detailMap.tiles?data.detailMap.tiles:[];
  const detailLevels=getDetailTileLevels(detailTiles);

  const sourcePositions=terrain.positions,sourceNormals=terrain.normals;
  const readVertex=index=>{
   const p=index*3;
   return [sourcePositions[p],sourcePositions[p+1],sourcePositions[p+2],
      sourceNormals[p],sourceNormals[p+1],sourceNormals[p+2]];
  };
  const addBaseVertex=vertex=>{
   positions.push(vertex[0],vertex[1],vertex[2]);
   if(map){
    const absoluteX=vertex[0]+data.originX;
    const absoluteY=vertex[2]+data.originY;
    const baseTileCount=1<<map.zoom;
    const tileX=(absoluteX/worldSize+0.5)*baseTileCount-map.minTileX;
    const tileY=(0.5-absoluteY/worldSize)*baseTileCount-map.minTileY;
    uvs.push(tileX/Math.max(1,map.width),tileY/Math.max(1,map.height));
   }else{
    uvs.push(0,0);
   }
   const normalLength=Math.hypot(vertex[3],vertex[4],vertex[5])||1;
   normals.push(vertex[3]/normalLength,vertex[4]/normalLength,vertex[5]/normalLength);
  };
  const appendPolygon=polygon=>{
   for(let i=1;i<polygon.length-1;i++){
    addBaseVertex(polygon[0]);
    addBaseVertex(polygon[i]);
    addBaseVertex(polygon[i+1]);
   }
  };

  for(let i=0;i<terrain.indices.length;i+=3){
   const a=readVertex(terrain.indices[i]);
   const b=readVertex(terrain.indices[i+1]);
   const c=readVertex(terrain.indices[i+2]);
   let pieces=[[a,b,c]];
   const triangleBounds={
    minX:Math.min(a[0],b[0],c[0]),maxX:Math.max(a[0],b[0],c[0]),
    minZ:Math.min(a[2],b[2],c[2]),maxZ:Math.max(a[2],b[2],c[2])
   };
   pieces=subtractDetailCoverage(pieces,triangleBounds,detailLevels);
   for(const polygon of pieces)appendPolygon(polygon);
  }

  return {
   positionBuffer:createArrayBuffer(new Float32Array(positions)),
   uvBuffer:createArrayBuffer(new Float32Array(uvs)),
   normalBuffer:createArrayBuffer(new Float32Array(normals)),
   vertexCount:positions.length/3
  };
 }
 function appendDetailTriangle(vertices,tileBounds,atlasSlot,a,b,c,higherZoomLevels){
  const positions=terrain.positions,normals=terrain.normals;
  const readVertex=index=>{
   const p=index*3;
   return [positions[p],positions[p+1],positions[p+2],normals[p],normals[p+1],normals[p+2]];
  };
  let polygon=[readVertex(a),readVertex(b),readVertex(c)];
  polygon=clipTerrainPolygon(polygon,0,tileBounds.minX,true);
  polygon=clipTerrainPolygon(polygon,0,tileBounds.maxX,false);
  polygon=clipTerrainPolygon(polygon,2,tileBounds.minZ,true);
  polygon=clipTerrainPolygon(polygon,2,tileBounds.maxZ,false);
  if(polygon.length<3)return;

  // Zoom-15 triangles are cut back wherever a zoom-16 tile exists. This gives
  // the fine level priority and prevents two textured surfaces occupying one area.
  let pieces=[polygon];
  if(higherZoomLevels.length){
   pieces=subtractDetailCoverage(pieces,getTerrainPolygonBounds(polygon),higherZoomLevels);
  }

  const tilePixels=256,atlasColumns=data.detailMap.atlasColumns||4;
  const atlasSize=tilePixels*atlasColumns,gutter=1.5,usablePixels=tilePixels-2*gutter;
  const addVertex=vertex=>{
   const u=(atlasSlot.atlasColumn*tilePixels+gutter+
      (vertex[0]-tileBounds.minX)/tileBounds.size*usablePixels)/atlasSize;
   const v=(atlasSlot.atlasRow*tilePixels+gutter+
      (tileBounds.maxZ-vertex[2])/tileBounds.size*usablePixels)/atlasSize;
   const normalLength=Math.hypot(vertex[3],vertex[4],vertex[5])||1;
   vertices.push(vertex[0],vertex[1],vertex[2],u,v,
      vertex[3]/normalLength,vertex[4]/normalLength,vertex[5]/normalLength);
  };
  for(const clippedPolygon of pieces){
   for(let i=1;i<clippedPolygon.length-1;i++){
    addVertex(clippedPolygon[0]);addVertex(clippedPolygon[i]);addVertex(clippedPolygon[i+1]);
   }
  }
 }
 function buildDetailTerrainMeshes(){
  if(!data.detailMap||!data.detailMap.tiles||!data.detailMap.tiles.length)return [];
  const atlasGroups=new Map();
  const detailLevels=getDetailTileLevels(data.detailMap.tiles);

  for(const tile of data.detailMap.tiles){
   if(!atlasGroups.has(tile.atlasIndex))atlasGroups.set(tile.atlasIndex,[]);
   atlasGroups.get(tile.atlasIndex).push(tile);
  }

  const batches=[];
  for(const [atlasIndex,tiles] of atlasGroups){
   const vertices=[];
   for(const tile of tiles){
    const bounds=terrainTileBounds(tile);
    const higherZoomLevels=detailLevels.filter(level=>level.zoom>tile.zoom);

    for(let row=0;row<gridHeight-1;row++){
     const z0=data.zCoordinates[row],z1=data.zCoordinates[row+1];
     if(Math.max(z0,z1)<bounds.minZ||Math.min(z0,z1)>bounds.maxZ)continue;
     for(let column=0;column<gridWidth-1;column++){
      const x0=data.xCoordinates[column],x1=data.xCoordinates[column+1];
      if(x1<bounds.minX||x0>bounds.maxX)continue;

      const a=row*gridWidth+column,b=a+1;
      const d=(row+1)*gridWidth+column+1,e=d-1;
      if(Number.isFinite(data.heights[a])&&Number.isFinite(data.heights[e])&&Number.isFinite(data.heights[b]))
       appendDetailTriangle(vertices,bounds,tile,a,e,b,higherZoomLevels);
      if(Number.isFinite(data.heights[b])&&Number.isFinite(data.heights[e])&&Number.isFinite(data.heights[d]))
       appendDetailTriangle(vertices,bounds,tile,b,e,d,higherZoomLevels);
     }
    }
   }

   if(!vertices.length)continue;
   const atlas=document.createElement('canvas');
   const atlasSize=256*(data.detailMap.atlasColumns||4);
   atlas.width=atlasSize;atlas.height=atlasSize;
   const context=atlas.getContext('2d');
   const texture=gl.createTexture();
   gl.bindTexture(gl.TEXTURE_2D,texture);
   gl.texImage2D(gl.TEXTURE_2D,0,gl.RGBA,1,1,0,gl.RGBA,gl.UNSIGNED_BYTE,new Uint8Array([0,0,0,0]));
   gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,gl.LINEAR);
   gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MAG_FILTER,gl.LINEAR);
   gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_S,gl.CLAMP_TO_EDGE);
   gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_T,gl.CLAMP_TO_EDGE);

   const batch={
    index:atlasIndex,texture,buffer:createArrayBuffer(new Float32Array(vertices)),
    vertexCount:vertices.length/8,ready:false
   };
   batches.push(batch);

   let pending=tiles.length;
   const complete=()=>{
    pending--;
    if(pending===0){
     gl.bindTexture(gl.TEXTURE_2D,texture);
     gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL,false);
     gl.texImage2D(gl.TEXTURE_2D,0,gl.RGBA,gl.RGBA,gl.UNSIGNED_BYTE,atlas);
     gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,gl.LINEAR);
     gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MAG_FILTER,gl.LINEAR);
     batch.ready=true;
     if(detailTerrainMeshes.every(item=>item.ready)){
      baseTerrainMesh=buildBaseTerrainMesh();
      detailMapReady=true;
     }
     scheduleDraw();
    }
   };
   for(const tile of tiles){
    const image=new Image();
    image.onload=()=>{
     context.drawImage(image,0,0,256,256,
      tile.atlasColumn*256+1,tile.atlasRow*256+1,254,254);
     complete();
    };
    image.onerror=()=>{tile.failed=true;complete();};
    image.src=tile.src;
   }
  }

  const tileCounts=new Map();
  for(const tile of data.detailMap.tiles)tileCounts.set(tile.zoom,(tileCounts.get(tile.zoom)||0)+1);
  statusElement.textContent+=' · '+[...tileCounts.entries()]
   .sort((a,b)=>b[0]-a[0]).map(([zoom,count])=>'zoom-'+zoom+': '+count).join(', ')+' tiles';
  return batches;
 }
 const detailTerrainMeshes=buildDetailTerrainMeshes();
 let baseTerrainMesh=detailTerrainMeshes.length===0?buildBaseTerrainMesh():null;
 let detailMapReady=detailTerrainMeshes.length===0;

 function buildRouteBuffers(){
  const totalPoints=data.routeSegments.reduce((total,segment)=>total+segment.coordinates.length/3,0);
  const values=new Float32Array(totalPoints*20);
  const markers=new Float32Array(data.routeSegments.length*6);
  const draws=[];
  let valueOffset=0,vertexOffset=0,markerOffset=0;

  for(const segment of data.routeSegments){
   const points=segment.coordinates;
   const pointCount=points.length/3;
   if(pointCount<2)continue;

   const first=vertexOffset;
   for(let i=0;i<pointCount;i++){
    const current=i*3,previous=Math.max(0,i-1)*3,next=Math.min(pointCount-1,i+1)*3;
    const x=points[current],h=points[current+1]+5,z=points[current+2];
    const px=points[previous],ph=points[previous+1]+5,pz=points[previous+2];
    const nx=points[next],nh=points[next+1]+5,nz=points[next+2];
    for(const side of [-1,1]){
     values[valueOffset++]=x;values[valueOffset++]=h;values[valueOffset++]=z;
     values[valueOffset++]=px;values[valueOffset++]=ph;values[valueOffset++]=pz;
     values[valueOffset++]=nx;values[valueOffset++]=nh;values[valueOffset++]=nz;
     values[valueOffset++]=side;
    }
   }

   draws.push({first,count:pointCount*2});
   vertexOffset+=pointCount*2;
   const firstPoint=0,lastPoint=(pointCount-1)*3;
   markers[markerOffset++]=points[firstPoint];
   markers[markerOffset++]=points[firstPoint+1]+5;
   markers[markerOffset++]=points[firstPoint+2];
   markers[markerOffset++]=points[lastPoint];
   markers[markerOffset++]=points[lastPoint+1]+5;
   markers[markerOffset++]=points[lastPoint+2];
  }

  return {
   lineBuffer:createArrayBuffer(values),
   draws,
   markerBuffer:createArrayBuffer(markers.subarray(0,markerOffset)),
   markerCount:markerOffset/3
  };
 }
 const route=buildRouteBuffers();

 const poiPositions=[];
 for(const poi of (data.pois||[]))poiPositions.push(poi.x,poi.h+5,poi.z);
 const poiBuffer=createArrayBuffer(new Float32Array(poiPositions));

 function buildPoiLabelPages(){
  const namedPois=(data.pois||[]).filter(poi=>poi.name);
  if(!namedPois.length)return [];

  const pixelRatio=Math.min(window.devicePixelRatio||1,2);
  const cellWidth=192*pixelRatio,cellHeight=28*pixelRatio;
  const maxTextureSize=gl.getParameter(gl.MAX_TEXTURE_SIZE);
  const columns=Math.max(1,Math.min(4,Math.floor(maxTextureSize/cellWidth)));
  const atlasWidth=cellWidth*columns;
  const maxRows=Math.max(1,Math.floor(maxTextureSize/cellHeight));
  const pageCapacity=maxRows*columns;
  const font=(12*pixelRatio)+'px sans-serif';
  const pages=[];

  for(let pageStart=0;pageStart<namedPois.length;pageStart+=pageCapacity){
   const pagePois=namedPois.slice(pageStart,pageStart+pageCapacity);
   const rows=Math.ceil(pagePois.length/columns);
   const atlas=document.createElement('canvas');
   atlas.width=atlasWidth;
   atlas.height=rows*cellHeight;
   const context=atlas.getContext('2d');
   context.font=font;
   context.textAlign='left';
   context.textBaseline='middle';
   context.lineJoin='round';

   const vertices=[];
   for(let i=0;i<pagePois.length;i++){
    const poi=pagePois[i];
    const column=i%columns,row=Math.floor(i/columns);
    const cellX=column*cellWidth,cellY=row*cellHeight;
    const padding=8*pixelRatio;
    const maxTextWidth=cellWidth-padding*2;
    const measuredWidth=context.measureText(poi.name).width;
    const labelWidth=Math.max(1,Math.min(measuredWidth+4*pixelRatio,maxTextWidth));

    context.lineWidth=3*pixelRatio;
    context.strokeStyle='rgba(255,255,255,.9)';
    context.fillStyle='#263238';
    context.strokeText(poi.name,cellX+padding,cellY+cellHeight/2,maxTextWidth);
    context.fillText(poi.name,cellX+padding,cellY+cellHeight/2,maxTextWidth);

    const u0=(cellX+padding)/atlasWidth,u1=(cellX+padding+labelWidth)/atlasWidth;
    const vTop=1-cellY/atlas.height,vBottom=1-(cellY+cellHeight)/atlas.height;
    const x0=padding,x1=padding+labelWidth;
    const y0=cellHeight/2,y1=-cellHeight/2;
    const px=poi.x,py=poi.h+5,pz=poi.z;
    const add=(cx,cy,u,v)=>vertices.push(px,py,pz,cx,cy,u,v);

    // Two triangles: top-left, bottom-left, top-right; then top-right, bottom-left, bottom-right.
    add(x0,y0,u0,vTop);
    add(x0,y1,u0,vBottom);
    add(x1,y0,u1,vTop);
    add(x1,y0,u1,vTop);
    add(x0,y1,u0,vBottom);
    add(x1,y1,u1,vBottom);
   }

   const texture=gl.createTexture();
   gl.bindTexture(gl.TEXTURE_2D,texture);
   gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL,false);
   gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL,true);
   gl.texImage2D(gl.TEXTURE_2D,0,gl.RGBA,gl.RGBA,gl.UNSIGNED_BYTE,atlas);
   gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL,false);
   gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,gl.LINEAR);
   gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MAG_FILTER,gl.LINEAR);
   gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_S,gl.CLAMP_TO_EDGE);
   gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_T,gl.CLAMP_TO_EDGE);

   pages.push({
    texture,
    buffer:createArrayBuffer(new Float32Array(vertices)),
    vertexCount:vertices.length/7
   });
  }

  return pages;
 }
 const poiLabelPages=buildPoiLabelPages();

 let mapTexture=gl.createTexture(),mapReady=false;
 gl.bindTexture(gl.TEXTURE_2D,mapTexture);
 gl.texImage2D(gl.TEXTURE_2D,0,gl.RGBA,1,1,0,gl.RGBA,gl.UNSIGNED_BYTE,new Uint8Array([0,0,0,0]));
 gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,gl.LINEAR);
 gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MAG_FILTER,gl.LINEAR);
 gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_S,gl.CLAMP_TO_EDGE);
 gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_T,gl.CLAMP_TO_EDGE);
 function loadMapTexture(){
  if(!data.map||!data.map.tiles||!data.map.tiles.length)return;
  const width=data.map.width*256,height=data.map.height*256;
  const maxTextureSize=gl.getParameter(gl.MAX_TEXTURE_SIZE);
  const maxTexturePixels=16*1024*1024;
  if(width>maxTextureSize||height>maxTextureSize||width*height>maxTexturePixels){
   statusElement.textContent+=' · map texture too large for this device';
   return;
  }
  const atlas=document.createElement('canvas');atlas.width=width;atlas.height=height;
  const atlasContext=atlas.getContext('2d');
  let pending=data.map.tiles.length;
  const complete=()=>{
   pending--;
   if(pending===0){
    gl.bindTexture(gl.TEXTURE_2D,mapTexture);
    gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL,false);
    gl.texImage2D(gl.TEXTURE_2D,0,gl.RGBA,gl.RGBA,gl.UNSIGNED_BYTE,atlas);
    gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MAG_FILTER,gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_S,gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_T,gl.CLAMP_TO_EDGE);
    mapReady=true;
    scheduleDraw();
   }
  };
  for(const tile of data.map.tiles){
   const image=new Image();
   image.onload=()=>{atlasContext.drawImage(image,(tile.x-data.map.minTileX)*256,(tile.y-data.map.minTileY)*256,256,256);complete();};
   image.onerror=complete;
   image.src=tile.src;
  }
 }
 function draw(){
  framePending=false;
  const w=canvas.width,h=canvas.height;
  if(!w||!h)return;
  gl.viewport(0,0,w,h);
  gl.clearColor(0.86,0.91,0.94,1);
  gl.clear(gl.COLOR_BUFFER_BIT|gl.DEPTH_BUFFER_BIT);
  viewScale=Math.min(w,h*0.95)/extent*0.92;
  gl.enable(gl.DEPTH_TEST);gl.depthFunc(gl.LEQUAL);gl.depthMask(true);

  gl.useProgram(terrainProgram.program);setCamera(terrainProgram);
  const ta=terrainProgram.attributes,tu=terrainProgram.uniforms;
  const stride=8*4;
  gl.uniform1f(tu.uMinHeight,minHeight);gl.uniform1f(tu.uMaxHeight,maxHeight);
  gl.activeTexture(gl.TEXTURE0);
  if(mapTexture)gl.bindTexture(gl.TEXTURE_2D,mapTexture);
  gl.uniform1i(tu.uMap,0);gl.uniform1f(tu.uMapReady,mapReady?1:0);

  if(!detailMapReady){
   // Keep the complete background map visible while local detail images decode.
   bindAttribute(terrain.positionBuffer,ta.aPosition,3,0,0);
   bindAttribute(terrain.uvBuffer,ta.aUv,2,0,0);
   bindAttribute(terrain.normalBuffer,ta.aNormal,3,0,0);
   gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER,terrain.indexBuffer);
   if(terrain.indexCount>0)gl.drawElements(gl.TRIANGLES,terrain.indexCount,gl.UNSIGNED_SHORT,0);
  }else{
   // One partitioned terrain surface: base-map triangles stop exactly at each
   // available detail-tile boundaries; detailed triangles fill those regions.
   bindAttribute(baseTerrainMesh.positionBuffer,ta.aPosition,3,0,0);
   bindAttribute(baseTerrainMesh.uvBuffer,ta.aUv,2,0,0);
   bindAttribute(baseTerrainMesh.normalBuffer,ta.aNormal,3,0,0);
   gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER,null);
   if(baseTerrainMesh.vertexCount>0)gl.drawArrays(gl.TRIANGLES,0,baseTerrainMesh.vertexCount);

   gl.useProgram(detailProgram.program);setCamera(detailProgram);
   const da=detailProgram.attributes,du=detailProgram.uniforms;
   gl.uniform1i(du.uDetailMap,0);
   for(const batch of detailTerrainMeshes){
    if(!batch.ready)continue;
    bindAttribute(batch.buffer,da.aPosition,3,stride,0);
    bindAttribute(batch.buffer,da.aUv,2,stride,3*4);
    bindAttribute(batch.buffer,da.aNormal,3,stride,5*4);
    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D,batch.texture);
    gl.drawArrays(gl.TRIANGLES,0,batch.vertexCount);
   }
   gl.useProgram(terrainProgram.program);
   gl.depthMask(true);
  }

  if(poiPositions.length){
   // POIs must depth-test against terrain but must not write depth and punch holes
   // in the GPX line that is drawn immediately afterward.
   gl.depthMask(false);
   gl.useProgram(markerProgram.program);setCamera(markerProgram);
   const ma=markerProgram.attributes,mu=markerProgram.uniforms;
   bindAttribute(poiBuffer,ma.aPosition,3,0,0);
   gl.uniform1f(mu.uPointSize,9);
   gl.uniform4f(mu.uFillColor,1.0,0.9,0.1,1.0);
   gl.uniform4f(mu.uOutlineColor,0.12,0.18,0.2,1.0);
   gl.drawArrays(gl.POINTS,0,poiPositions.length/3);
   gl.depthMask(true);
  }

  // Keep terrain depth testing enabled so mountains occlude the GPX line.
  // Do not write route depth: the route is an overlay and must not affect later geometry.
  gl.enable(gl.DEPTH_TEST);gl.depthFunc(gl.LEQUAL);gl.depthMask(false);
  if(route.draws.length){
   gl.useProgram(routeProgram.program);setCamera(routeProgram);
   const ra=routeProgram.attributes,ru=routeProgram.uniforms;
   const stride=10*4;
   bindAttribute(route.lineBuffer,ra.aPosition,3,stride,0);
   bindAttribute(route.lineBuffer,ra.aPrevious,3,stride,3*4);
   bindAttribute(route.lineBuffer,ra.aNext,3,stride,6*4);
   bindAttribute(route.lineBuffer,ra.aSide,1,stride,9*4);
   gl.uniform1f(ru.uLineWidthPx,3.5);
   const color=hexToRgba(routeColor);
   gl.uniform4f(ru.uColor,color[0],color[1],color[2],1);
   for(const segment of route.draws)gl.drawArrays(gl.TRIANGLE_STRIP,segment.first,segment.count);
  }
  if(route.markerCount){
   gl.useProgram(markerProgram.program);setCamera(markerProgram);
   const ma=markerProgram.attributes,mu=markerProgram.uniforms;
   bindAttribute(route.markerBuffer,ma.aPosition,3,0,0);
   gl.uniform1f(mu.uPointSize,10);
   gl.uniform4f(mu.uFillColor,1,1,1,1);
   const color=hexToRgba(routeColor);
   gl.uniform4f(mu.uOutlineColor,color[0],color[1],color[2],1);
   gl.drawArrays(gl.POINTS,0,route.markerCount);
  }
  // Draw POI names as screen-facing WebGL quads. Depth testing remains enabled,
  // so the terrain hides both the marker and its label together.
  if(poiLabelPages.length){
   gl.enable(gl.DEPTH_TEST);gl.depthFunc(gl.LEQUAL);gl.depthMask(false);
   gl.enable(gl.BLEND);gl.blendFunc(gl.SRC_ALPHA,gl.ONE_MINUS_SRC_ALPHA);
   gl.useProgram(labelProgram.program);setCamera(labelProgram);
   const la=labelProgram.attributes,lu=labelProgram.uniforms;
   const stride=7*4;
   for(const page of poiLabelPages){
    bindAttribute(page.buffer,la.aPosition,3,stride,0);
    bindAttribute(page.buffer,la.aCorner,2,stride,3*4);
    bindAttribute(page.buffer,la.aUv,2,stride,5*4);
    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D,page.texture);
    gl.uniform1i(lu.uLabelAtlas,0);
    gl.drawArrays(gl.TRIANGLES,0,page.vertexCount);
   }
   gl.disable(gl.BLEND);
  }
  gl.depthMask(true);
 }
 function hexToRgba(hex){
  const value=parseInt(hex.replace('#',''),16);
  return [((value>>16)&255)/255,((value>>8)&255)/255,(value&255)/255,1];
 }
 function scheduleDraw(){
  if(framePending)return;
  framePending=true;
  requestAnimationFrame(draw);
 }
 function resize(){
  const dpr=Math.min(window.devicePixelRatio||1,2);
  const width=Math.max(1,Math.round(canvas.clientWidth*dpr));
  const height=Math.max(1,Math.round(canvas.clientHeight*dpr));
  if(canvas.width!==width||canvas.height!==height){canvas.width=width;canvas.height=height;}
  scheduleDraw();
 }
 function pointDistance(a,b){return Math.hypot(a.x-b.x,a.y-b.y);}
 function midpoint(a,b){return{x:(a.x+b.x)/2,y:(a.y+b.y)/2};}
 canvas.addEventListener('pointerdown',event=>{
  canvas.setPointerCapture(event.pointerId);
  pointers.set(event.pointerId,{x:event.clientX,y:event.clientY});
  if(pointers.size===2){
   const points=[...pointers.values()];
   lastPinch=pointDistance(points[0],points[1]);lastCenter=midpoint(points[0],points[1]);
  }
 });
 canvas.addEventListener('pointermove',event=>{
  if(!pointers.has(event.pointerId))return;
  const previous=pointers.get(event.pointerId),next={x:event.clientX,y:event.clientY};
  pointers.set(event.pointerId,next);
  if(pointers.size===1){
   yaw+=(next.x-previous.x)*0.009;
   pitch=Math.max(0.12,Math.min(1.48,pitch+(next.y-previous.y)*0.008));
  }else if(pointers.size>=2){
   const points=[...pointers.values()],distance=pointDistance(points[0],points[1]),center=midpoint(points[0],points[1]);
   if(lastPinch>0)zoom=Math.max(0.35,Math.min(5,zoom*distance/lastPinch));
   if(lastCenter){
    panX+=(center.x-lastCenter.x)*canvas.width/canvas.clientWidth;
    panY+=(center.y-lastCenter.y)*canvas.height/canvas.clientHeight;
   }
   lastPinch=distance;lastCenter=center;
  }
  scheduleDraw();
 });
 function release(event){pointers.delete(event.pointerId);if(pointers.size<2){lastPinch=0;lastCenter=null;}}
 canvas.addEventListener('pointerup',release);canvas.addEventListener('pointercancel',release);
 canvas.addEventListener('dblclick',()=>{yaw=-0.35;pitch=0.82;zoom=1;panX=0;panY=0;scheduleDraw();});
 canvas.addEventListener('webglcontextlost',event=>{event.preventDefault();showFatal('The WebGL graphics context was lost. Close and reopen the 3D view.');});
 if(window.ResizeObserver)new ResizeObserver(resize).observe(canvas);else window.addEventListener('resize',resize);
 loadMapTexture();
 resize();
 requestAnimationFrame(()=>{loadingElement.classList.add('hidden');scheduleDraw();});
}
</script>
</body>
</html>
""";
    }
}
