using GeoTiffCOG;
using hajk.Data;
using hajk.Models;
using Mapsui.Projections;
using System.Security.Cryptography;
using System.Text;

namespace hajk.Fragments
{
    /// <summary>The cache of the 3D view: its key, what is in it, and preparing it ahead of opening the view.</summary>
    public sealed partial class Fragment_gpx_3d
    {
        //The zoom levels that the map or a satellite imagery provider can be shown at
        private static readonly int[] CachedSelectionZooms = [14, DetailMapZoom, DetailMapHighZoom];

        /// <summary>
        /// Prepares what the 3D view needs from the route or track, so that the view does not have to when it is opened.
        /// What is already prepared, and still valid, is kept. The map tile images are not part of it.
        /// </summary>
        /// <param name="report">Is given the percentage done. It is called from a background thread.</param>
        /// <returns><c>true</c> if the cache is ready.</returns>
        internal static Task<bool> PrepareCacheAsync(int routeId, Action<int> report)
        {
            return Task.Run(async () =>
            {
                var elevationFiles = new Dictionary<(int Zoom, int X, int Y), GeoTiff?>();
                try
                {
                    GPXDataRouteTrack? record = await RouteDatabase.GetRouteTrackAsync(routeId);
                    if (record?.GPX == null) return false;

                    string cacheKey = GetCacheKey(routeId, record.GPX);
                    ThreeDPreflightCachePayload? payload = GetUsableCache(cacheKey);
                    if (payload == null)
                    {
                        ParsedGpxData parsed = ParseGpxFor3D(record.GPX);
                        if (parsed.PointCount < 2) return false;
                        report(4);

                        var (minX, minY, maxX, maxY, xCoordinates, zCoordinates) = BuildTerrainGrid(parsed);
                        var diagnostics = new ElevationDiagnostics();
                        float[] heights = SampleTerrain(xCoordinates, zCoordinates, GetCorridorVertices(parsed.Segments, xCoordinates, zCoordinates),
                            elevationFiles, diagnostics);

                        //Not cached when a tile could not be read, so that it is read again after it has been downloaded again
                        if (diagnostics.CorruptTiles.Count > 0) return false;

                        payload = ToCache(parsed, minX, minY, maxX, maxY, xCoordinates, zCoordinates, heights, diagnostics);
                    }
                    report(77);

                    ParsedGpxData cachedGpx = FromCache(payload);
                    var segments = cachedGpx.Segments;
                    float[] validHeights = payload.Heights.Where(float.IsFinite).OrderBy(height => height).ToArray();

                    //Without any elevation there is no 3D view, so there is nothing to drape the line on
                    if (payload.RouteGeometrySegments == null && validHeights.Length > 0)
                    {
                        SetCachedGeometry(payload, BuildRouteGeometry(record.GPXType, segments, cachedGpx.GpxElevationCount,
                            payload.XCoordinates, payload.ZCoordinates, payload.Heights, GetFallbackElevation(validHeights),
                            (payload.MinX + payload.MaxX) / 2, (payload.MinY + payload.MaxY) / 2));
                    }
                    report(80);

                    foreach (int zoom in CachedSelectionZooms)
                    {
                        if (GetCachedSelection(payload, zoom) == null)
                        {
                            SetCachedSelection(payload, zoom, TileCorridor.Select(segments, 1 << zoom));
                        }

                        //The map is shown at zoom 15 and 16, only some satellite imagery at zoom 14
                        report(zoom == DetailMapHighZoom ? 97 : 87);
                    }

                    ThreeDPreflightCache.Put(cacheKey, payload);
                    ThreeDPreflightCache.RemoveOtherEntries(routeId, cacheKey);
                    return true;
                }
                catch (Exception ex)
                {
                    Serilog.Log.Write(ex.LogLevel(), ex, "Fragment_gpx_3d - Unable to prepare the 3D cache of route or track {Id}", routeId);
                    return false;
                }
                finally
                {
                    DisposeElevationFiles(elevationFiles);
                }
            });
        }

        /// <summary>The height of a route point that has no elevation at all: the median of the terrain.</summary>
        private static double GetFallbackElevation(float[] sortedValidHeights) => sortedValidHeights[sortedValidHeights.Length / 2];

        /// <summary>The line of the route or track, draped on the terrain, relative to the centre of the terrain grid.</summary>
        private static RenderedRouteGeometry BuildRouteGeometry(GPXType gpxType,
            List<List<(double Latitude, double Longitude, double? Elevation)>> routeSegments, int gpxElevationCount,
            double[] xCoordinates, double[] zCoordinates, float[] heights, double fallbackElevation,
            double originX, double originY)
        {
            double[] localXCoordinates = xCoordinates.Select(x => x - originX).ToArray();
            double[] localZCoordinates = zCoordinates.Select(y => y - originY).ToArray();
            var renderedSegments = new List<ThreeDPreflightRouteSegment>();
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
                    if (gpxType == GPXType.Route || !elevation.HasValue)
                    {
                        double? terrainElevation = TrySampleTerrainMeshElevation(
                            x, y, xCoordinates, zCoordinates, heights, out double sampledElevation)
                            ? sampledElevation : null;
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
                    var drapedSegment = ConformSegmentToTerrainMesh(
                        segment, localXCoordinates, localZCoordinates, heights,
                        out int segmentSurfaceCorrections);
                    terrainSurfaceCorrections += segmentSurfaceCorrections;
                    var coordinates = new float[drapedSegment.Count * 3];
                    for (int i = 0; i < drapedSegment.Count; i++)
                    {
                        coordinates[i * 3] = (float)drapedSegment[i].X;
                        coordinates[i * 3 + 1] = (float)drapedSegment[i].H!.Value;
                        coordinates[i * 3 + 2] = (float)drapedSegment[i].Z;
                    }

                    renderedSegments.Add(new ThreeDPreflightRouteSegment { Coordinates = coordinates });
                    renderedPoints += drapedSegment.Count;
                }
            }

            return new RenderedRouteGeometry
            {
                Segments = renderedSegments,
                PointCount = renderedPoints,
                TerrainElevationCount = terrainElevations,
                InterpolatedElevationCount = interpolatedElevations,
                TerrainSurfaceCorrectionCount = terrainSurfaceCorrections,
                GpxElevationCount = gpxElevationCount
            };
        }

        private static void SetCachedGeometry(ThreeDPreflightCachePayload payload, RenderedRouteGeometry geometry)
        {
            payload.RouteGeometrySegments = geometry.Segments;
            payload.RouteGeometryPointCount = geometry.PointCount;
            payload.RouteTerrainElevationCount = geometry.TerrainElevationCount;
            payload.RouteInterpolatedElevationCount = geometry.InterpolatedElevationCount;
            payload.RouteSurfaceCorrectionCount = geometry.TerrainSurfaceCorrectionCount;
        }

        /// <summary>The key changes when the GPX or a setting of the terrain changes, not when anything else is saved.</summary>
        private static string GetCacheKey(int routeId, string gpx)
        {
            return string.Join("|",
                ThreeDPreflightCache.KeyVersion, routeId, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(gpx))),
                DetailMapZoom, DetailMapHighZoom, DetailMapCorridorRadiusMeters,
                Fragment_Preferences.Elevation_Tile_Zoom,
                FineTerrainSpacing, CoarseTerrainSpacing, FineTerrainPadding,
                MaxFineTerrainIntervals, MaxCoarseTerrainIntervals);
        }

        /// <summary>The cached entry, unless it was made without elevation tiles that are there now.</summary>
        private static ThreeDPreflightCachePayload? GetUsableCache(string cacheKey)
        {
            ThreeDPreflightCachePayload? cached = ThreeDPreflightCache.Get<ThreeDPreflightCachePayload>(cacheKey);
            if (cached != null && HasNewElevationTiles(cached))
            {
                Serilog.Log.Information("Fragment_gpx_3d - Cached terrain has missing source tiles that are now available; refreshing terrain samples");
                return null;
            }

            return cached;
        }

        private static bool HasNewElevationTiles(ThreeDPreflightCachePayload payload) =>
            payload.MissingElevationTiles.Any(tile =>
                File.Exists(System.IO.Path.Combine(Fragment_Preferences.LiveData,
                    Fragment_Preferences.GeoTiffFolder, $"{tile[0]}-{tile[1]}-{tile[2]}.tif")));

        /// <summary>Adds the tiles of the corridor to the cached entry, if there is one.</summary>
        private static void AddCachedSelection(string cacheKey, int zoom, IEnumerable<(int X, int Y)> selection)
        {
            ThreeDPreflightCache.Update<ThreeDPreflightCachePayload>(cacheKey, current =>
            {
                if (current != null) SetCachedSelection(current, zoom, selection);
                return current;
            });
        }

        private static (double MinX, double MinY, double MaxX, double MaxY, double[] XCoordinates, double[] ZCoordinates) BuildTerrainGrid(ParsedGpxData parsed)
        {
            var (routeMinX, routeMinY, routeMaxX, routeMaxY) = parsed.Bounds;
            const double worldSize = 40075016.68557849;
            double maximumLatitude = Math.Min(parsed.MaximumAbsoluteLatitude, 85.05112878);
            double latitudeCosine = Math.Cos(maximumLatitude * Math.PI / 180);
            double projectedCorridorRadius = DetailMapCorridorRadiusMeters / Math.Max(latitudeCosine, 0.08);
            double mapTileSize = worldSize / (1 << DetailMapZoom);
            double padding = projectedCorridorRadius + mapTileSize * Math.Sqrt(2);
            double minX = routeMinX - padding;
            double minY = routeMinY - padding;
            double maxX = routeMaxX + padding;
            double maxY = routeMaxY + padding;
            double[] xCoordinates = BuildTerrainAxis(minX, maxX, routeMinX, routeMaxX);
            double[] zCoordinates = BuildTerrainAxis(minY, maxY, routeMinY, routeMaxY);
            Array.Reverse(zCoordinates);
            return (minX, minY, maxX, maxY, xCoordinates, zCoordinates);
        }

        /// <summary>
        /// The vertices of the terrain grid that are needed to draw the map tiles of the corridor: those of every grid cell that a tile
        /// covers a part of. In the order of the heights, row by row.
        /// </summary>
        private static bool[] GetCorridorVertices(IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> segments,
            double[] xCoordinates, double[] zCoordinates)
        {
            const double worldSize = 40075016.68557849;
            double tileSize = worldSize / (1 << DetailMapZoom);
            //The rows go from north to south. Negated, they are in the ascending order that the search needs
            double[] southings = zCoordinates.Select(northing => -northing).ToArray();
            var vertices = new bool[xCoordinates.Length * zCoordinates.Length];

            //Zoom 15 tiles cover the zoom 16 tiles of the corridor too
            foreach (var (tileX, tileY) in TileCorridor.Select(segments, 1 << DetailMapZoom))
            {
                double west = tileX * tileSize - worldSize / 2;
                double south = tileY * tileSize - worldSize / 2;
                var (firstColumn, lastColumn) = FindGridLines(xCoordinates, west, west + tileSize);
                var (firstRow, lastRow) = FindGridLines(southings, south, south + tileSize);

                for (int row = firstRow; row <= lastRow; row++)
                {
                    Array.Fill(vertices, true, row * xCoordinates.Length + firstColumn, lastColumn - firstColumn + 1);
                }
            }

            return vertices;
        }

        /// <summary>The grid lines around the range: from the last one at or before its start, to the first one at or after its end.</summary>
        private static (int First, int Last) FindGridLines(double[] ascending, double start, double end)
        {
            int first = Array.BinarySearch(ascending, start);
            if (first < 0) first = ~first - 1;
            int last = Array.BinarySearch(ascending, end);
            if (last < 0) last = ~last;

            return (Math.Clamp(first, 0, ascending.Length - 1), Math.Clamp(last, 0, ascending.Length - 1));
        }

        /// <summary>The elevation tiles that the terrain of the 3D view is read from. None if the GPX has no line.</summary>
        internal static IEnumerable<AwesomeTiles.Tile> GetTerrainElevationTiles(SharpGPX.GpxClass gpx)
        {
            ParsedGpxData parsed = ParseGpxFor3D(gpx.ToXml());
            if (parsed.PointCount < 2) return [];

            var (_, _, _, _, xCoordinates, zCoordinates) = BuildTerrainGrid(parsed);
            bool[] vertices = GetCorridorVertices(parsed.Segments, xCoordinates, zCoordinates);
            int zoom = Fragment_Preferences.Elevation_Tile_Zoom;

            return Enumerable.Range(0, vertices.Length)
                .Where(index => vertices[index])
                .Select(index => GetTileIndex(zCoordinates[index / xCoordinates.Length], xCoordinates[index % xCoordinates.Length], zoom))
                .Distinct()
                .Select(tile => new AwesomeTiles.Tile(tile.X, tile.Y, zoom));
        }

        /// <summary>The tiles of the corridor at the zoom level, or null if they are not cached. They are the same for every imagery.</summary>
        private static HashSet<(int X, int Y)>? GetCachedSelection(ThreeDPreflightCachePayload? payload, int zoom)
        {
            List<int[]>? tiles = zoom switch
            {
                14 => payload?.MapTilesZoom14,
                DetailMapZoom => payload?.MapTilesZoom15,
                DetailMapHighZoom => payload?.MapTilesZoom16,
                _ => null,
            };

            return tiles is { Count: > 0 } ? tiles.Select(tile => (X: tile[0], Y: tile[1])).ToHashSet() : null;
        }

        private static void SetCachedSelection(ThreeDPreflightCachePayload payload, int zoom, IEnumerable<(int X, int Y)> selection)
        {
            List<int[]> tiles = selection.Select(tile => new[] { tile.X, tile.Y }).ToList();
            if (zoom == 14) payload.MapTilesZoom14 = tiles;
            else if (zoom == DetailMapZoom) payload.MapTilesZoom15 = tiles;
            else if (zoom == DetailMapHighZoom) payload.MapTilesZoom16 = tiles;
        }
    }
}
