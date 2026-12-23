using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using GeoTiffCOG;
using hajk.Data;
using hajk.Models;
using Mapsui.Projections;
using System.Text.Json;
using System.Diagnostics;
using System.Globalization;
using System.Xml;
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
        private const int MaxFineTerrainIntervals = 200;
        private const int MaxCoarseTerrainIntervals = 12;
        private Android.Webkit.WebView? _webView;

        private sealed class ElevationDiagnostics
        {
            public long SampleCount, ValidSampleCount, InvalidSampleCount, ZeroElevationCount;
            public double MinimumElevation = double.PositiveInfinity;
            public double MaximumElevation = double.NegativeInfinity;
            public int MissingTileCount, OpenFailureCount, ReadFailureCount;
            public long TileIndexTicks, TileCacheLookupTicks, FileCheckTicks, TileOpenTicks, ElevationReadTicks;
            public long TileCacheHits, TileCacheMisses, FileExistenceChecks, ElevationReadCount;
            public readonly HashSet<(int Zoom, int X, int Y)> MissingTiles = new();
            public readonly HashSet<(int Zoom, int X, int Y)> CorruptTiles = new();
            public readonly HashSet<(int Zoom, int X, int Y)> OpenedTiles = new();
            public readonly List<string> FailureDetails = new();
            public void AddFailure(string detail) { if (FailureDetails.Count < 20) FailureDetails.Add(detail); }
        }

        private sealed class Prepared3DData
        {
            public required GPXDataRouteTrack Record { get; init; }
            public required string CacheKey { get; init; }
            public required List<List<(double Latitude, double Longitude, double? Elevation)>> Segments { get; init; }
            public required (double MinX, double MinY, double MaxX, double MaxY) Bounds { get; init; }
            public required int PointCount { get; init; }
            public required int GpxElevationCount { get; init; }
            public required double MaximumAbsoluteLatitude { get; init; }
            public required double MinX { get; init; }
            public required double MinY { get; init; }
            public required double MaxX { get; init; }
            public required double MaxY { get; init; }
            public required double[] XCoordinates { get; init; }
            public required double[] ZCoordinates { get; init; }
            public required float[] Heights { get; init; }
            public required Dictionary<(int Zoom, int X, int Y), GeoTiff?> ElevationFiles { get; init; }
            public required ElevationDiagnostics ElevationDiagnostics { get; init; }
            public CorridorMapTileSet? CorridorMapTiles { get; init; }
            public int MissingMapTiles { get; init; }
        }

        private sealed class RenderedRouteGeometry
        {
            public List<ThreeDPreflightRouteSegment> Segments { get; init; } = new();
            public int PointCount { get; init; }
            public int TerrainElevationCount { get; init; }
            public int InterpolatedElevationCount { get; init; }
            public int TerrainSurfaceCorrectionCount { get; init; }
            public int GpxElevationCount { get; init; }
        }

        private Prepared3DData? _prepared;
        private CancellationTokenSource? _viewLifetime;         //Cancelled when the view is destroyed
        private AndroidX.AppCompat.App.AlertDialog? _preflightDialog;
        private bool _routeLoading;                             //LoadRouteAsync disposes the elevation files once it has started
        private MapImagery _imagery;                            //What the view shows: the map, or the satellite imagery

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
            if (_webView != null)
            {
                _webView.SetBackgroundColor(Android.Graphics.Color.Rgb(225, 235, 242));
            }
            var exitButton = view.FindViewById<Android.Widget.Button>(Resource.Id.buttonExitGpx3d);
            if (exitButton != null)
            {
                exitButton.Click += (_, _) => ClosePage();
            }

            _routeLoading = false;
            LocationForegroundService.LocationUpdated += OnLocationUpdated;
            _imagery = MapImageryPreference.Get3D();
            _viewLifetime = new CancellationTokenSource();
            _ = RunPreflightAsync(view, _viewLifetime.Token);
            return view;
        }

        private static void SetPreflightProgress(Android.Views.View view, int progress)
        {
            Android.Widget.ProgressBar? bar = view.FindViewById<Android.Widget.ProgressBar>(Resource.Id.gpx3dPreflightProgress);
            if (bar != null)
            {
                bar.Visibility = ViewStates.Visible;
                bar.Progress = Math.Clamp(progress, 0, 100);
            }
        }

        private static void ShowRenderingSpinner(Android.Views.View view)
        {
            Android.Widget.ProgressBar? preflight = view.FindViewById<Android.Widget.ProgressBar>(Resource.Id.gpx3dPreflightProgress);
            Android.Widget.ProgressBar? spinner = view.FindViewById<Android.Widget.ProgressBar>(Resource.Id.gpx3dProgress);
            if (preflight != null) preflight.Visibility = ViewStates.Gone;
            if (spinner != null) spinner.Visibility = ViewStates.Visible;
        }

        private static void HidePreflightProgress(Android.Views.View view)
        {
            Android.Widget.ProgressBar? preflight = view.FindViewById<Android.Widget.ProgressBar>(Resource.Id.gpx3dPreflightProgress);
            if (preflight != null) preflight.Visibility = ViewStates.Gone;
        }

        private async Task RunPreflightAsync(Android.Views.View view, CancellationToken viewDestroyed)
        {
            SetPreflightProgress(view, 0);
            var preflightTimer = Stopwatch.StartNew();
            var elevationFiles = new Dictionary<(int Zoom, int X, int Y), GeoTiff?>();
            try
            {
                int routeId = Arguments?.GetInt(RouteIdArgument) ?? 0;
                string routeVersion = RouteDatabase.GetCacheVersion();
                string cacheKey = string.Join("|",
                    "3d-preflight-v2", routeId, routeVersion,
                    DetailMapZoom, DetailMapHighZoom, DetailMapCorridorRadiusMeters,
                    Fragment_Preferences.Elevation_Tile_Zoom,
                    FineTerrainSpacing, CoarseTerrainSpacing, FineTerrainPadding,
                    MaxFineTerrainIntervals, MaxCoarseTerrainIntervals);

                var stageTimer = Stopwatch.StartNew();
                ThreeDPreflightCachePayload? cached = await Task.Run(() =>
                {
                    ThreeDPreflightCache.RemoveStale(routeVersion);
                    return ThreeDPreflightCache.Get<ThreeDPreflightCachePayload>(cacheKey);
                });
                if (cached != null && cached.MissingElevationTiles.Any(tile =>
                    File.Exists(System.IO.Path.Combine(Fragment_Preferences.LiveData,
                        Fragment_Preferences.GeoTiffFolder, $"{tile[0]}-{tile[1]}-{tile[2]}.tif"))))
                {
                    Serilog.Log.Information("Fragment_gpx_3d - Cached terrain has missing source tiles that are now available; refreshing terrain samples");
                    cached = null;
                }
                GPXDataRouteTrack? record;
                ParsedGpxData parsed;
                double minX, minY, maxX, maxY;
                double[] xCoordinates, zCoordinates;
                float[] heights;
                var elevationDiagnostics = new ElevationDiagnostics();
                HashSet<(int X, int Y)>? cachedMapSelection = null;

                if (cached != null)
                {
                    record = new GPXDataRouteTrack
                    {
                        Id = cached.RouteId,
                        GPXType = (GPXType)cached.GpxType,
                        Name = cached.Name
                    };
                    parsed = FromCache(cached);
                    minX = cached.MinX;
                    minY = cached.MinY;
                    maxX = cached.MaxX;
                    maxY = cached.MaxY;
                    xCoordinates = cached.XCoordinates;
                    zCoordinates = cached.ZCoordinates;
                    heights = cached.Heights;
                    cachedMapSelection = cached.MapTilesZoom15.Count > 0
                        ? cached.MapTilesZoom15.Select(tile => (X: tile[0], Y: tile[1])).ToHashSet()
                        : null;
                    RestoreElevationDiagnostics(cached, heights, elevationDiagnostics);
                    Serilog.Log.Information(
                        "Fragment_gpx_3d PERF - Preflight cache hit: route lookup, GPX parsing, bounds/grid calculation and elevation sampling skipped ({CacheBytes} bytes of terrain samples)",
                        (long)heights.Length * sizeof(float));
                }
                else
                {
                    record = await RouteDatabase.GetRouteTrackAsync(routeId);
                    Serilog.Log.Information("Fragment_gpx_3d PERF - Preflight - Route database read: {ElapsedMs} ms", stageTimer.ElapsedMilliseconds);
                    SetPreflightProgress(view, 4);
                    if (record?.GPX == null)
                    {
                        ShowError(view, Resource.String.route_track_load_failed);
                        return;
                    }

                    stageTimer.Restart();
                    parsed = await Task.Run(() => ParseGpxFor3D(record.GPX));
                    Serilog.Log.Information("Fragment_gpx_3d PERF - Preflight - GPX streaming parse and extraction: {ElapsedMs} ms ({XmlChars} chars, {PointCount} points, {SegmentCount} segments)",
                        stageTimer.ElapsedMilliseconds, record.GPX.Length, parsed.PointCount, parsed.Segments.Count);
                    if (parsed.PointCount < 2)
                    {
                        ShowError(view, Resource.String.gpx3d_no_usable_points);
                        return;
                    }

                    stageTimer.Restart();
                    var (routeMinX, routeMinY, routeMaxX, routeMaxY) = parsed.Bounds;
                    const double worldSize = 40075016.68557849;
                    double maximumLatitude = Math.Min(parsed.MaximumAbsoluteLatitude, 85.05112878);
                    double latitudeCosine = Math.Cos(maximumLatitude * Math.PI / 180);
                    double projectedCorridorRadius = DetailMapCorridorRadiusMeters / Math.Max(latitudeCosine, 0.08);
                    double mapTileSize = worldSize / (1 << DetailMapZoom);
                    double padding = projectedCorridorRadius + mapTileSize * Math.Sqrt(2);
                    minX = routeMinX - padding;
                    minY = routeMinY - padding;
                    maxX = routeMaxX + padding;
                    maxY = routeMaxY + padding;
                    xCoordinates = BuildTerrainAxis(minX, maxX, routeMinX, routeMaxX);
                    zCoordinates = BuildTerrainAxis(minY, maxY, routeMinY, routeMaxY);
                    Array.Reverse(zCoordinates);
                    Serilog.Log.Information("Fragment_gpx_3d PERF - Preflight - Terrain bounds and grid axes: {ElapsedMs} ms ({GridWidth}x{GridHeight})",
                        stageTimer.ElapsedMilliseconds, xCoordinates.Length, zCoordinates.Length);
                    SetPreflightProgress(view, 5);

                    stageTimer.Restart();
                    heights = await Task.Run(() =>
                        SampleTerrain(xCoordinates, zCoordinates, elevationFiles, elevationDiagnostics));
                    Serilog.Log.Information("Fragment_gpx_3d PERF - Preflight - Elevation tile discovery and sampling: {ElapsedMs} ms ({OpenedTiles} opened, {MissingTiles} missing, {CorruptTiles} corrupt)",
                        stageTimer.ElapsedMilliseconds, elevationDiagnostics.OpenedTiles.Count,
                        elevationDiagnostics.MissingTiles.Count, elevationDiagnostics.CorruptTiles.Count);
                    static double ToMilliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
                    Serilog.Log.Information(
                        "Fragment_gpx_3d PERF - Elevation detail - samples {Samples}; tile index {TileIndexMs:F1} ms; cache lookup {CacheLookupMs:F1} ms ({CacheHits} hits, {CacheMisses} misses); file checks {FileCheckMs:F1} ms ({FileChecks} checks); GeoTIFF opens {TileOpenMs:F1} ms ({OpenedTiles} opened); elevation reads {ElevationReadMs:F1} ms ({ElevationReads} reads)",
                        elevationDiagnostics.SampleCount,
                        ToMilliseconds(elevationDiagnostics.TileIndexTicks),
                        ToMilliseconds(elevationDiagnostics.TileCacheLookupTicks),
                        elevationDiagnostics.TileCacheHits, elevationDiagnostics.TileCacheMisses,
                        ToMilliseconds(elevationDiagnostics.FileCheckTicks), elevationDiagnostics.FileExistenceChecks,
                        ToMilliseconds(elevationDiagnostics.TileOpenTicks), elevationDiagnostics.OpenedTiles.Count,
                        ToMilliseconds(elevationDiagnostics.ElevationReadTicks), elevationDiagnostics.ElevationReadCount);
                }

                SetPreflightProgress(view, 80);
                stageTimer.Restart();
                HashSet<(int X, int Y)>? selectedMapTiles = null;

                //The selection is cached for the map: the satellite imagery can have another zoom level
                bool isMap = _imagery == MapImagery.Map;
                CorridorMapTileSet? mapTiles = await Task.Run(() =>
                    LoadCorridorMapTiles(parsed.Segments, GetDetailZooms(_imagery).Zoom, _imagery, isMap ? cachedMapSelection : null,
                        selection =>
                        {
                            if (isMap)
                            {
                                selectedMapTiles = selection;
                            }
                        }));
                Serilog.Log.Information("Fragment_gpx_3d PERF - Preflight - Map tile lookup: {ElapsedMs} ms ({MissingTiles} missing; selection {SelectionMode})",
                    stageTimer.ElapsedMilliseconds, mapTiles?.MissingTileCount ?? -1,
                    isMap && cachedMapSelection != null ? "cached" : "calculated");
                SetPreflightProgress(view, 100);

                //Not cached when a tile could not be read, so that it is read again after it has been downloaded again
                if (cached == null && record != null && elevationDiagnostics.CorruptTiles.Count == 0)
                {
                    var payload = ToCache(record, parsed, minX, minY, maxX, maxY,
                        xCoordinates, zCoordinates, heights,
                        selectedMapTiles ?? Enumerable.Empty<(int X, int Y)>(), elevationDiagnostics);
                    await Task.Run(() => ThreeDPreflightCache.Put(cacheKey, payload));
                }
                else if (cached != null && cached.MapTilesZoom15.Count == 0 && selectedMapTiles != null)
                {
                    cached.MapTilesZoom15 = selectedMapTiles.Select(tile => new[] { tile.X, tile.Y }).ToList();
                    await Task.Run(() => ThreeDPreflightCache.Put(cacheKey, cached));
                }

                int missingMapTiles = mapTiles?.MissingTileCount ?? -1;
                _prepared = new Prepared3DData
                {
                    Record = record!,
                    CacheKey = cacheKey,
                    Segments = parsed.Segments,
                    Bounds = parsed.Bounds,
                    PointCount = parsed.PointCount,
                    GpxElevationCount = parsed.GpxElevationCount,
                    MaximumAbsoluteLatitude = parsed.MaximumAbsoluteLatitude,
                    MinX = minX,
                    MinY = minY,
                    MaxX = maxX,
                    MaxY = maxY,
                    XCoordinates = xCoordinates,
                    ZCoordinates = zCoordinates,
                    Heights = heights,
                    ElevationFiles = elevationFiles,
                    ElevationDiagnostics = elevationDiagnostics,
                    CorridorMapTiles = mapTiles,
                    MissingMapTiles = missingMapTiles
                };

                int missingElevationTiles = elevationDiagnostics.MissingTiles.Count;
                int corruptElevationTiles = elevationDiagnostics.CorruptTiles.Count;
                int missingSamples = heights.Count(height => !float.IsFinite(height));
                Serilog.Log.Information(
                    "Fragment_gpx_3d PERF - Preflight - Total: {ElapsedMs} ms; cache {CacheStatus}; map missing {MissingMapTiles}; elevation missing {MissingElevationTiles}, corrupt {CorruptElevationTiles}; missing samples {MissingSamples}",
                    preflightTimer.ElapsedMilliseconds, cached == null ? "miss" : "hit",
                    missingMapTiles, missingElevationTiles, corruptElevationTiles, missingSamples);

                //The user left while this was running: nothing will use what was prepared
                if (viewDestroyed.IsCancellationRequested)
                {
                    ReleasePrepared();
                    return;
                }

                bool hasMapProblems = mapTiles == null || missingMapTiles > 0;
                bool hasProblems = hasMapProblems || missingElevationTiles > 0 ||
                    corruptElevationTiles > 0 || missingSamples > 0;
                if (!hasProblems)
                {
                    _ = LoadRouteAsync(view);
                    return;
                }

                Android.Content.Context? context = Context;
                if (!IsAdded || context == null) return;

                string mapStatus = GetTileStatus(context, mapTiles);
                string message = mapStatus + "\n" + string.Format(context.GetString(Resource.String.gpx3d_elevation_problems),
                    missingElevationTiles, corruptElevationTiles, missingSamples);

                //The map tiles of OpenStreetMap can't be downloaded in bulk
                bool osmMapProblems = hasMapProblems && isMap && TileCache.IsOpenStreetMapSelected();
                if (osmMapProblems)
                {
                    message = context.GetString(Resource.String.gpx3d_osm_not_downloadable) + "\n" + message;
                }
                bool canDownload = missingElevationTiles > 0 || (hasMapProblems && !osmMapProblems);

                HidePreflightProgress(view);
                var dialog = new AndroidX.AppCompat.App.AlertDialog.Builder(context)
                    .SetTitle(Resource.String.gpx3d_preflight_title)
                    ?.SetMessage(message)
                    ?.SetCancelable(false)
                    ?.SetNegativeButton(Resource.String.Cancel, (_, _) => CancelPreflight())
                    ?.SetPositiveButton(Resource.String.gpx3d_continue, (_, _) => _ = LoadRouteAsync(view));
                if (canDownload)
                {
                    dialog?.SetNeutralButton(Resource.String.gpx3d_download, (_, _) => _ = DownloadTilesAsync(view, viewDestroyed));
                }
                _preflightDialog = dialog?.Show();
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "3D pre-flight validation failed");
                DisposeElevationFiles(elevationFiles);
                ShowError(view, Resource.String.gpx3d_preflight_failed);
            }
        }

        /// <summary>Downloads what "Save offline map" downloads, which covers the area of the 3D view, and then checks again.</summary>
        private async Task DownloadTilesAsync(Android.Views.View view, CancellationToken viewDestroyed)
        {
            ReleasePrepared();
            try
            {
                await GPX.Menus.DownloadAndSaveOfflineMap(Arguments?.GetInt(RouteIdArgument) ?? 0);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Fragment_gpx_3d - Unable to download the tiles for the 3D view");
            }

            if (!viewDestroyed.IsCancellationRequested)
            {
                await RunPreflightAsync(view, viewDestroyed);
            }
        }

        private static ParsedGpxData FromCache(ThreeDPreflightCachePayload payload)
        {
            return new ParsedGpxData
            {
                Segments = payload.Segments.Select(segment => segment.Select(point =>
                    (point.Latitude, point.Longitude, point.Elevation)).ToList()).ToList(),
                Bounds = (payload.Bounds[0], payload.Bounds[1], payload.Bounds[2], payload.Bounds[3]),
                PointCount = payload.PointCount,
                GpxElevationCount = payload.GpxElevationCount,
                MaximumAbsoluteLatitude = payload.MaximumAbsoluteLatitude
            };
        }

        private static ThreeDPreflightCachePayload ToCache(
            GPXDataRouteTrack record, ParsedGpxData parsed,
            double minX, double minY, double maxX, double maxY,
            double[] xCoordinates, double[] zCoordinates, float[] heights,
            IEnumerable<(int X, int Y)> mapTiles, ElevationDiagnostics diagnostics)
        {
            return new ThreeDPreflightCachePayload
            {
                RouteId = record.Id,
                Name = record.Name ?? string.Empty,
                GpxType = (int)record.GPXType,
                Segments = parsed.Segments.Select(segment => segment.Select(point =>
                    new ThreeDPreflightPoint { Latitude = point.Latitude, Longitude = point.Longitude, Elevation = point.Elevation }).ToList()).ToList(),
                Bounds = new[] { parsed.Bounds.MinX, parsed.Bounds.MinY, parsed.Bounds.MaxX, parsed.Bounds.MaxY },
                PointCount = parsed.PointCount,
                GpxElevationCount = parsed.GpxElevationCount,
                MaximumAbsoluteLatitude = parsed.MaximumAbsoluteLatitude,
                MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY,
                XCoordinates = xCoordinates,
                ZCoordinates = zCoordinates,
                Heights = heights,
                MapTilesZoom15 = mapTiles.Select(tile => new[] { tile.X, tile.Y }).ToList(),
                MissingElevationTiles = diagnostics.MissingTiles.Select(tile => new[] { tile.Zoom, tile.X, tile.Y }).ToList(),
                CorruptElevationTiles = diagnostics.CorruptTiles.Select(tile => new[] { tile.Zoom, tile.X, tile.Y }).ToList(),
                OpenedElevationTiles = diagnostics.OpenedTiles.Select(tile => new[] { tile.Zoom, tile.X, tile.Y }).ToList(),
                MissingElevationTileCount = diagnostics.MissingTileCount,
                CorruptElevationTileCount = diagnostics.OpenFailureCount + diagnostics.ReadFailureCount
            };
        }

        private static void RestoreElevationDiagnostics(
            ThreeDPreflightCachePayload payload, float[] heights, ElevationDiagnostics diagnostics)
        {
            diagnostics.SampleCount = heights.Length;
            diagnostics.ValidSampleCount = heights.LongCount(float.IsFinite);
            diagnostics.InvalidSampleCount = diagnostics.SampleCount - diagnostics.ValidSampleCount;
            foreach (float height in heights)
            {
                if (!float.IsFinite(height)) continue;
                diagnostics.MinimumElevation = Math.Min(diagnostics.MinimumElevation, height);
                diagnostics.MaximumElevation = Math.Max(diagnostics.MaximumElevation, height);
                if (height == 0) diagnostics.ZeroElevationCount++;
            }
            foreach (int[] tile in payload.MissingElevationTiles)
                diagnostics.MissingTiles.Add((tile[0], tile[1], tile[2]));
            foreach (int[] tile in payload.CorruptElevationTiles)
                diagnostics.CorruptTiles.Add((tile[0], tile[1], tile[2]));
            foreach (int[] tile in payload.OpenedElevationTiles)
                diagnostics.OpenedTiles.Add((tile[0], tile[1], tile[2]));
            diagnostics.MissingTileCount = payload.MissingElevationTileCount;
            diagnostics.OpenFailureCount = payload.CorruptElevationTileCount;
        }

        private void CancelPreflight()
        {
            ReleasePrepared();
            ClosePage();
        }

        private void ReleasePrepared()
        {
            if (_prepared != null)
            {
                DisposeElevationFiles(_prepared.ElevationFiles);
                _prepared.CorridorMapTiles?.Images.Release();
                _prepared = null;
            }
        }

        private static void DisposeElevationFiles(Dictionary<(int Zoom, int X, int Y), GeoTiff?> elevationFiles)
        {
            foreach (GeoTiff? tile in elevationFiles.Values)
            {
                tile?.Dispose();
            }

            elevationFiles.Clear();
        }

        private void ClosePage()
        {
            //Popping after the state has been saved throws
            if (IsAdded && !ParentFragmentManager.IsStateSaved)
            {
                ParentFragmentManager.PopBackStack();
            }
        }

        private async Task LoadRouteAsync(Android.Views.View view)
        {
            _routeLoading = true;
            ShowRenderingSpinner(view);
            var totalTimer = Stopwatch.StartNew();
            LogMemoryDiagnostics("before 3D preparation");
            try
            {
                Prepared3DData prepared = _prepared ?? throw new InvalidOperationException("3D pre-flight data is unavailable");
                GPXDataRouteTrack record = prepared.Record;
                var routeSegments = prepared.Segments;
                var (routeMinX, routeMinY, routeMaxX, routeMaxY) = prepared.Bounds;
                double minX = prepared.MinX;
                double minY = prepared.MinY;
                double maxX = prepared.MaxX;
                double maxY = prepared.MaxY;
                double padding = routeMinX - minX;
                double[] xCoordinates = prepared.XCoordinates;
                double[] zCoordinates = prepared.ZCoordinates;
                var elevationFiles = prepared.ElevationFiles;
                var elevationDiagnostics = prepared.ElevationDiagnostics;
                try
                {
                    var stageTimer = Stopwatch.StartNew();
                    float[] heights = prepared.Heights;
                    Serilog.Log.Information("Fragment_gpx_3d PERF - Reused pre-flight terrain grid {Width}x{Height}; no GPX parsing, tile discovery or elevation sampling repeated",
                        xCoordinates.Length, zCoordinates.Length);
                    LogMemoryDiagnostics("elevation grid ready");
                    float[] validTerrainHeights = heights.Where(float.IsFinite).OrderBy(height => height).ToArray();
                    if (validTerrainHeights.Length == 0)
                    {
                        var emptyDiagnosticsTimer = Stopwatch.StartNew();
                        ReportElevationDiagnostics(elevationDiagnostics, xCoordinates.Length, zCoordinates.Length);
                        Serilog.Log.Information("Fragment_gpx_3d PERF - ReportElevationDiagnostics: {ElapsedMs} ms", emptyDiagnosticsTimer.ElapsedMilliseconds);
                        ShowError(view, Resource.String.gpx3d_no_elevation);
                        return;
                    }

                    double fallbackElevation = validTerrainHeights[validTerrainHeights.Length / 2];
                    double originX = (minX + maxX) / 2;
                    double originY = (minY + maxY) / 2;
                    double[] localXCoordinates = xCoordinates.Select(x => x - originX).ToArray();
                    double[] localZCoordinates = zCoordinates.Select(y => y - originY).ToArray();

                    stageTimer.Restart();
                    ThreeDPreflightCachePayload? geometryCache = await Task.Run(() =>
                        ThreeDPreflightCache.Get<ThreeDPreflightCachePayload>(prepared.CacheKey));
                    RenderedRouteGeometry routeGeometry;
                    if (geometryCache?.RouteGeometrySegments != null)
                    {
                        routeGeometry = new RenderedRouteGeometry
                        {
                            Segments = geometryCache.RouteGeometrySegments,
                            PointCount = geometryCache.RouteGeometryPointCount,
                            TerrainElevationCount = geometryCache.RouteTerrainElevationCount,
                            InterpolatedElevationCount = geometryCache.RouteInterpolatedElevationCount,
                            TerrainSurfaceCorrectionCount = geometryCache.RouteSurfaceCorrectionCount,
                            GpxElevationCount = prepared.GpxElevationCount
                        };
                        Serilog.Log.Information("Fragment_gpx_3d PERF - Reused cached route geometry ({PointCount} rendered points)",
                            routeGeometry.PointCount);
                    }
                    else
                    {
                        routeGeometry = await Task.Run(() =>
                        {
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
                                    if (record.GPXType == GPXType.Route || !elevation.HasValue)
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

                                    renderedSegments.Add(new ThreeDPreflightRouteSegment { coordinates = coordinates });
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
                                GpxElevationCount = prepared.GpxElevationCount
                            };
                        });

                        if (geometryCache != null)
                        {
                            geometryCache.RouteGeometrySegments = routeGeometry.Segments;
                            geometryCache.RouteGeometryPointCount = routeGeometry.PointCount;
                            geometryCache.RouteTerrainElevationCount = routeGeometry.TerrainElevationCount;
                            geometryCache.RouteInterpolatedElevationCount = routeGeometry.InterpolatedElevationCount;
                            geometryCache.RouteSurfaceCorrectionCount = routeGeometry.TerrainSurfaceCorrectionCount;
                            await Task.Run(() => ThreeDPreflightCache.Put(prepared.CacheKey, geometryCache));
                        }
                    }
                    Serilog.Log.Information("Fragment_gpx_3d PERF - GPX elevation/conformance/geometry: {ElapsedMs} ms", stageTimer.ElapsedMilliseconds);
                    var renderedRouteSegments = routeGeometry.Segments;
                    int renderedRoutePoints = routeGeometry.PointCount;
                    int missingTerrainSamples = heights.Count(height => !float.IsFinite(height));
                    Serilog.Log.Information(
                        "Fragment_gpx_3d - Terrain sample grid is {GridWidth} x {GridHeight} ({SampleCount} samples, {MissingSampleCount} missing)",
                        xCoordinates.Length, zCoordinates.Length,
                        (long)xCoordinates.Length * zCoordinates.Length, missingTerrainSamples);
                    Serilog.Log.Information(
                        "Fragment_gpx_3d - Prepared {SegmentCount} GPX segments and {PointCount} points; {GpxElevationCount} GPX elevations, {TerrainElevationCount} terrain fallbacks, {InterpolatedElevationCount} interpolated elevations, {TerrainSurfaceCorrectionCount} terrain-surface corrections",
                        renderedRouteSegments.Count, renderedRoutePoints,
                        routeGeometry.GpxElevationCount,
                        routeGeometry.TerrainElevationCount, routeGeometry.InterpolatedElevationCount,
                        routeGeometry.TerrainSurfaceCorrectionCount);

                    stageTimer.Restart();
                    var pois = Preferences.Get("DrawPOIOnGui", Fragment_Preferences.DrawPOIonGui_b)
                        ? await POIDatabase.GetAllPOIsAsync()
                        : new List<GPXDataPOI>();
                    var poiIcons = new List<string>();
                    var poiIconIndices = new Dictionary<string, int>(StringComparer.Ordinal);
                    var poiPoints = await Task.Run(() =>
                    {
                        var result = new List<object>();
                        foreach (GPXDataPOI poi in pois)
                        {
                            var (poiX, poiY) = SphericalMercator.FromLonLat((double)poi.Lon, (double)poi.Lat);
                            if (poiX < minX || poiX > maxX || poiY < minY || poiY > maxY) continue;

                            string iconName = POISymbols.GetIcon(poi.Symbol);
                            if (!poiIconIndices.TryGetValue(iconName, out int iconIndex))
                            {
                                string? icon = LoadIconDataUri(iconName);
                                if (icon == null)
                                {
                                    Serilog.Log.Warning("3D POI icon resource '{Icon}' was not found; using the default icon", iconName);
                                    icon = LoadIconDataUri(POISymbols.DefaultIcon);
                                }

                                if (icon == null) continue;
                                iconIndex = poiIcons.Count;
                                poiIcons.Add(icon);
                                poiIconIndices[iconName] = iconIndex;
                            }

                            // Use the terrain mesh when its surrounding samples are valid.
                            // If the mesh cell is incomplete, read the local DEM directly so a
                            // POI does not disappear merely because a neighbouring sample is missing.
                            double? poiElevation = TrySampleTerrainMeshElevation(
                                poiX, poiY, xCoordinates, zCoordinates, heights, out double sampledPoiElevation)
                                ? sampledPoiElevation
                                : ReadLocalElevationProjected(poiY, poiX, elevationFiles, elevationDiagnostics);
                            if (poiElevation.HasValue && double.IsFinite(poiElevation.Value))
                            {
                                result.Add(new
                                {
                                    x = poiX - (minX + maxX) / 2,
                                    z = poiY - (minY + maxY) / 2,
                                    h = poiElevation.Value,
                                    name = poi.Name ?? string.Empty,
                                    iconIndex
                                });
                            }
                        }

                        return result;
                    });

                    Serilog.Log.Information("Fragment_gpx_3d PERF - POI query/projection/elevation: {ElapsedMs} ms", stageTimer.ElapsedMilliseconds);
                    var diagnosticsTimer = Stopwatch.StartNew();
                    ReportElevationDiagnostics(elevationDiagnostics, xCoordinates.Length, zCoordinates.Length);
                    Serilog.Log.Information("Fragment_gpx_3d PERF - ReportElevationDiagnostics: {ElapsedMs} ms", diagnosticsTimer.ElapsedMilliseconds);
                    stageTimer.Restart();
                    CorridorMapTileSet? corridorMapTiles = prepared.CorridorMapTiles;
                    Serilog.Log.Information("Fragment_gpx_3d PERF - Reused pre-flight map corridor tile set");
                    MapAttribution.ApplyTo3D(view, _imagery);
                    Android.Locations.Location? gpsLocation = LocationForegroundService.GetLocation();
                    var data = new
                    {
                        gpsIcon = LoadIconDataUri(POISymbols.GetIcon(GpsMarkerSymbol)),
                        gpsPosition = gpsLocation == null ? null : CreateGpsPosition(gpsLocation),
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
                        poiIcons,
                        detailMap = corridorMapTiles?.Data,
                        imagery = GetViewerName(_imagery),
                        colourMode = View3DPreferences.GetColourMode(),
                        exaggeration = View3DPreferences.GetExaggeration(),
                        viewExtent = Math.Max(
                            routeMaxX - routeMinX + 2 * padding,
                            routeMaxY - routeMinY + 2 * padding),
                        name = record.Name ?? string.Empty
                    };

                    stageTimer.Restart();
                    string json = await Task.Run(() => JsonSerializer.Serialize(data));
                    Serilog.Log.Information("Fragment_gpx_3d PERF - JSON serialization ({JsonChars} chars): {ElapsedMs} ms", json.Length, stageTimer.ElapsedMilliseconds);
                    string html = ViewerHtml.Replace("__GPX_DATA__", json, StringComparison.Ordinal);
                    LogMemoryDiagnostics("JSON and HTML ready; before WebView load");
                    if (_webView == null || !IsAdded)
                    {
                        return;
                    }

                    _webView.Settings.JavaScriptEnabled = true;
                    _webView.Settings.DomStorageEnabled = false;
                    var tileImages = corridorMapTiles?.Images;
                    Android.Widget.ProgressBar? progress = view.FindViewById<Android.Widget.ProgressBar>(Resource.Id.gpx3dProgress);
                    var tileClient = new WebViewClientWithProgress(() =>
                    {
                        LogMemoryDiagnostics("WebView document loaded; map atlases may still be uploading");
                        if (progress != null) progress.Visibility = ViewStates.Gone;
                    }, tileImages);
                    _webView.SetWebViewClient(tileClient);
                    Android.Webkit.WebView activeWebView = _webView!;
                    _webView.SetWebChromeClient(new WebChromeClientWithMemoryDiagnostics(message =>
                    {
                        if (message == DetailReadyMessage)
                        {
                            tileClient.ReleaseTileImages();
                            LogMemoryDiagnostics("detail map visible; high zoom loading started");
                            _ = LoadHighZoomMapTilesAsync(prepared.Segments, prepared.CacheKey, _imagery, tileClient, activeWebView);
                        }
                        else if (message == DetailHighReadyMessage)
                        {
                            tileClient.ReleaseTileImages();
                            LogMemoryDiagnostics("high zoom uploaded; previous GPU resources released");
                        }
                        else if (message.StartsWith(ImageryMessagePrefix, StringComparison.Ordinal))
                        {
                            _ = ChangeImageryAsync(message[ImageryMessagePrefix.Length..], prepared.Segments, tileClient, activeWebView);
                        }
                        else if (message.StartsWith(ColourModeMessagePrefix, StringComparison.Ordinal))
                        {
                            View3DPreferences.SetColourMode(message[ColourModeMessagePrefix.Length..]);
                        }
                        else if (message.StartsWith(ExaggerationMessagePrefix, StringComparison.Ordinal))
                        {
                            View3DPreferences.SetExaggeration(message[ExaggerationMessagePrefix.Length..]);
                        }
                    }));
                    _webView.LoadDataWithBaseURL("https://appassets.androidplatform.net/", html, "text/html", "UTF-8", null);
                    Serilog.Log.Information("Fragment_gpx_3d PERF - WebView load submitted; total preparation: {ElapsedMs} ms", totalTimer.ElapsedMilliseconds);
                }
                finally
                {
                    DisposeElevationFiles(elevationFiles);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Fragment_gpx_3d - Failed to create 3D view");
                ShowError(view, Resource.String.gpx3d_view_failed);
            }
        }

        /// <summary>A location as the viewer wants it. The viewer puts it in the scene, as it knows what the scene is centred on.</summary>
        private static object CreateGpsPosition(Android.Locations.Location location)
        {
            return new
            {
                latitude = location.Latitude,
                longitude = location.Longitude,
                altitude = location.HasAltitude ? location.Altitude : (double?)null,
            };
        }

        /// <summary>Moves the GPS marker in the viewer. The viewer may not be ready yet, the next location will do then.</summary>
        private void OnLocationUpdated(Android.Locations.Location location)
        {
            Android.Webkit.WebView? webView = _webView;
            if (webView == null || !IsAdded)
            {
                return;
            }

            string script = "if(window.updateGpsPosition)window.updateGpsPosition(" + JsonSerializer.Serialize(CreateGpsPosition(location)) + ");";
            webView.Post(() =>
            {
                if (IsAdded && _webView == webView)
                {
                    webView.EvaluateJavascript(script, null);
                }
            });
        }

        /// <summary>An embedded PNG icon as a data URI, or null if there is no such resource.</summary>
        private static string? LoadIconDataUri(string resourceName)
        {
            using Stream? stream = typeof(Fragment_gpx_3d).Assembly.GetManifestResourceStream(resourceName);
            if (stream == null)
            {
                return null;
            }

            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return "data:image/png;base64," + Convert.ToBase64String(memory.ToArray());
        }

        private sealed class ParsedGpxData
        {
            public required List<List<(double Latitude, double Longitude, double? Elevation)>> Segments { get; init; }
            public required (double MinX, double MinY, double MaxX, double MaxY) Bounds { get; init; }
            public required int PointCount { get; init; }
            public required int GpxElevationCount { get; init; }
            public required double MaximumAbsoluteLatitude { get; init; }
        }

        // Forward-only GPX reader. Extracts only route/track coordinates and optional elevations;
        // computes projected bounds and summary counts as points are accepted, without building
        // an intermediate SharpGPX object graph, flattened point list, or projected-point list.
        private static ParsedGpxData ParseGpxFor3D(string xml)
        {
            var segments = new List<List<(double Latitude, double Longitude, double? Elevation)>>();
            List<(double Latitude, double Longitude, double? Elevation)>? current = null;
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            double maximumAbsoluteLatitude = 0;
            int pointCount = 0, elevationCount = 0;

            void IncludePoint((double Latitude, double Longitude, double? Elevation) point)
            {
                var projected = SphericalMercator.FromLonLat(point.Longitude, point.Latitude);
                minX = Math.Min(minX, projected.x);
                minY = Math.Min(minY, projected.y);
                maxX = Math.Max(maxX, projected.x);
                maxY = Math.Max(maxY, projected.y);
                maximumAbsoluteLatitude = Math.Max(maximumAbsoluteLatitude, Math.Abs(point.Latitude));
                pointCount++;
                if (point.Elevation.HasValue) elevationCount++;
            }

            void FinishSegment()
            {
                if (current is { Count: >= 2 }) segments.Add(current);
                current = null;
            }

            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true,
                IgnoreProcessingInstructions = true,
                CloseInput = true
            };

            using var textReader = new StringReader(xml);
            using XmlReader reader = XmlReader.Create(textReader, settings);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    string name = reader.LocalName;
                    if (name is "rte" or "trkseg")
                    {
                        FinishSegment();
                        current = new List<(double Latitude, double Longitude, double? Elevation)>();
                        continue;
                    }

                    if (name is not ("rtept" or "trkpt")) continue;

                    bool hasLatitude = double.TryParse(reader.GetAttribute("lat"), NumberStyles.Float, CultureInfo.InvariantCulture, out double latitude);
                    bool hasLongitude = double.TryParse(reader.GetAttribute("lon"), NumberStyles.Float, CultureInfo.InvariantCulture, out double longitude);
                    bool validCoordinates =
                        hasLatitude && hasLongitude &&
                        double.IsFinite(latitude) && double.IsFinite(longitude) &&
                        latitude >= -90 && latitude <= 90 && longitude >= -180 && longitude <= 180;

                    double? elevation = null;
                    if (!reader.IsEmptyElement)
                    {
                        int pointDepth = reader.Depth;
                        while (reader.Read())
                        {
                            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == pointDepth) break;
                            if (reader.NodeType == XmlNodeType.Element && reader.Depth == pointDepth + 1 && reader.LocalName == "ele")
                            {
                                string value = reader.ReadString();
                                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedElevation) &&
                                    double.IsFinite(parsedElevation))
                                    elevation = parsedElevation;
                            }
                        }
                    }

                    if (!validCoordinates)
                    {
                        FinishSegment();
                        current = new List<(double Latitude, double Longitude, double? Elevation)>();
                        continue;
                    }

                    current ??= new List<(double Latitude, double Longitude, double? Elevation)>();
                    var point = (Latitude: latitude, Longitude: longitude, Elevation: elevation);
                    if (current.Count == 1) IncludePoint(current[0]);
                    if (current.Count >= 1) IncludePoint(point);
                    current.Add(point);
                }
                else if (reader.NodeType == XmlNodeType.EndElement && (reader.LocalName is "rte" or "trkseg"))
                {
                    FinishSegment();
                }
            }
            FinishSegment();

            var bounds = pointCount > 0
                ? (minX, minY, maxX, maxY)
                : (0d, 0d, 0d, 0d);
            return new ParsedGpxData
            {
                Segments = segments,
                Bounds = bounds,
                PointCount = pointCount,
                GpxElevationCount = elevationCount,
                MaximumAbsoluteLatitude = maximumAbsoluteLatitude
            };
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
            if (Math.Abs(delta) < 1e-9 || coordinates.Length < 3) return;

            double minimum = Math.Min(start, end) + 1e-8;
            double maximum = Math.Max(start, end) - 1e-8;
            bool ascending = coordinates[0] < coordinates[^1];

            // Find the first grid coordinate inside the segment's range. Scanning the
            // complete terrain axis for every GPX edge was O(points * grid dimension);
            // binary search makes it O(log grid dimension + crossed cells).
            int low = 0;
            int high = coordinates.Length;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                bool beforeRange = ascending
                    ? coordinates[middle] <= minimum
                    : coordinates[middle] >= maximum;
                if (beforeRange) low = middle + 1;
                else high = middle;
            }

            for (int i = low; i < coordinates.Length; i++)
            {
                double coordinate = coordinates[i];
                if (ascending ? coordinate >= maximum : coordinate <= minimum) break;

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

        private static float[] SampleTerrain(
            double[] xCoordinates, double[] zCoordinates,
            Dictionary<(int Zoom, int X, int Y), GeoTiff?> openTiles,
            ElevationDiagnostics diagnostics)
        {
            var heights = new float[xCoordinates.Length * zCoordinates.Length];
            for (int row = 0; row < zCoordinates.Length; row++)
            {
                double northing = zCoordinates[row];
                int rowOffset = row * xCoordinates.Length;
                for (int column = 0; column < xCoordinates.Length; column++)
                {
                    diagnostics.SampleCount++;
                    double? elevation = ReadLocalElevationProjected(northing, xCoordinates[column], openTiles, diagnostics, countZeroElevation: true);
                    if (elevation.HasValue)
                    {
                        diagnostics.ValidSampleCount++;
                        diagnostics.MinimumElevation = Math.Min(diagnostics.MinimumElevation, elevation.Value);
                        diagnostics.MaximumElevation = Math.Max(diagnostics.MaximumElevation, elevation.Value);
                    }
                    else diagnostics.InvalidSampleCount++;
                    heights[rowOffset + column] = (float)(elevation ?? float.NaN);
                }
            }

            return heights;
        }

        /// <summary>Reads an already-downloaded GeoTIFF only. This method never starts a network request.</summary>
        private static double? ReadLocalElevationProjected(
            double northing, double easting,
            Dictionary<(int Zoom, int X, int Y), GeoTiff?> openTiles,
            ElevationDiagnostics? diagnostics = null,
            bool countZeroElevation = false)
        {
            // AwesomeTiles uses the standard XYZ Web Mercator tile scheme. Calculate the
            // index directly instead of allocating a Position and a one-tile TileRange for
            // every terrain-grid sample and every GPX point.
            if (!double.IsFinite(northing) || !double.IsFinite(easting))
            {
                if (diagnostics != null) diagnostics.InvalidSampleCount++;
                return null;
            }

            long timingStart = diagnostics != null ? Stopwatch.GetTimestamp() : 0;
            int zoom = Fragment_Preferences.Elevation_Tile_Zoom;
            int tileCount = 1 << zoom;
            const double halfWorld = 20037508.342789244;
            int tileX = Math.Clamp((int)Math.Floor((easting + halfWorld) / (2 * halfWorld) * tileCount), 0, tileCount - 1);
            int tileY = Math.Clamp((int)Math.Floor((halfWorld - northing) / (2 * halfWorld) * tileCount), 0, tileCount - 1);
            if (diagnostics != null)
                diagnostics.TileIndexTicks += Stopwatch.GetTimestamp() - timingStart;

            var tileKey = (Zoom: zoom, X: tileX, Y: tileY);
            timingStart = diagnostics != null ? Stopwatch.GetTimestamp() : 0;
            bool tileWasCached = openTiles.TryGetValue(tileKey, out GeoTiff? geoTiff);
            if (diagnostics != null)
            {
                diagnostics.TileCacheLookupTicks += Stopwatch.GetTimestamp() - timingStart;
                if (tileWasCached) diagnostics.TileCacheHits++;
                else diagnostics.TileCacheMisses++;
            }

            if (!tileWasCached)
            {
                string file = System.IO.Path.Combine(Fragment_Preferences.LiveData, Fragment_Preferences.GeoTiffFolder,
                    $"{zoom}-{tileX}-{tileY}.tif");
                timingStart = diagnostics != null ? Stopwatch.GetTimestamp() : 0;
                bool fileExists = File.Exists(file);
                if (diagnostics != null)
                {
                    diagnostics.FileCheckTicks += Stopwatch.GetTimestamp() - timingStart;
                    diagnostics.FileExistenceChecks++;
                }
                if (!fileExists)
                {
                    // Cache missing files too; otherwise dense grids repeatedly hit the filesystem
                    // for every sample that falls inside the same unavailable elevation tile.
                    openTiles.Add(tileKey, null);
                    if (diagnostics != null)
                    {
                        diagnostics.MissingTileCount++;
                        diagnostics.MissingTiles.Add(tileKey);
                        diagnostics.AddFailure($"Missing tile {zoom}-{tileX}-{tileY}");
                    }
                    return null;
                }

                try
                {
                    timingStart = diagnostics != null ? Stopwatch.GetTimestamp() : 0;
                    geoTiff = new GeoTiff(file);
                    if (diagnostics != null)
                        diagnostics.TileOpenTicks += Stopwatch.GetTimestamp() - timingStart;
                    openTiles.Add(tileKey, geoTiff);
                    diagnostics?.OpenedTiles.Add(tileKey);
                }
                catch (Exception ex)
                {
                    if (diagnostics != null)
                        diagnostics.TileOpenTicks += Stopwatch.GetTimestamp() - timingStart;
                    openTiles.Add(tileKey, null);
                    if (diagnostics != null)
                    {
                        diagnostics.OpenFailureCount++;
                        diagnostics.CorruptTiles.Add(tileKey);
                        diagnostics.AddFailure($"Open {zoom}-{tileX}-{tileY}: {ex.GetType().Name}: {ex.Message}");
                    }
                    return null;
                }
            }

            if (geoTiff == null)
            {
                return null;
            }

            try
            {
                timingStart = diagnostics != null ? Stopwatch.GetTimestamp() : 0;
                float elevation = geoTiff.GetElevationAtLatLon(northing, easting);
                if (diagnostics != null)
                {
                    diagnostics.ElevationReadTicks += Stopwatch.GetTimestamp() - timingStart;
                    diagnostics.ElevationReadCount++;
                }
                if (elevation == 0f && diagnostics != null && countZeroElevation)
                {
                    diagnostics.ZeroElevationCount++;
                }
                if (float.IsFinite(elevation) && elevation >= -1000 && elevation < 10000) return elevation;
                diagnostics?.AddFailure($"Invalid/no-data sample in {zoom}-{tileX}-{tileY}: {elevation}");
                return null;
            }
            catch (Exception ex)
            {
                if (diagnostics != null)
                {
                    diagnostics.ReadFailureCount++;
                    diagnostics.CorruptTiles.Add(tileKey);
                    diagnostics.AddFailure($"Read {zoom}-{tileX}-{tileY}: {ex.GetType().Name}: {ex.Message}");
                }
                Serilog.Log.Debug(ex, "Fragment_gpx_3d - No elevation sample at projected {Northing}, {Easting}", northing, easting);
                return null;
            }
        }


        private static void ReportElevationDiagnostics(ElevationDiagnostics diagnostics, int gridWidth, int gridHeight)
        {
            Serilog.Log.Information(
                "Fragment_gpx_3d ELEVATION - Grid {GridWidth}x{GridHeight}; samples {SampleCount}, valid {ValidSampleCount}, zero elevations {ZeroElevationCount}, other missing {InvalidSampleCount}, range {MinimumElevation}..{MaximumElevation} m; opened tiles {OpenedTileCount}, missing tile files {MissingTileCount}, open failures {OpenFailureCount}, read failures {ReadFailureCount}",
                gridWidth, gridHeight, diagnostics.SampleCount, diagnostics.ValidSampleCount,
                diagnostics.ZeroElevationCount, diagnostics.InvalidSampleCount,
                double.IsFinite(diagnostics.MinimumElevation) ? diagnostics.MinimumElevation : double.NaN,
                double.IsFinite(diagnostics.MaximumElevation) ? diagnostics.MaximumElevation : double.NaN,
                diagnostics.OpenedTiles.Count, diagnostics.MissingTileCount,
                diagnostics.OpenFailureCount, diagnostics.ReadFailureCount);

        }

        private const int DetailMapZoom = 15;
        private const int DetailMapHighZoom = 16;
        private const int DetailAtlasColumns = 4;
        private const int DetailTilesPerAtlas = DetailAtlasColumns * DetailAtlasColumns;
        private const double DetailMapCorridorRadiusMeters = 3000;

        //What the viewer logs to the console for the app, and the app gives it back with a script. The viewer has the same texts
        private const string ViewerMessagePrefix = "HAJK_3D_";
        private const string DetailReadyMessage = "HAJK_3D_DETAIL_READY";
        private const string DetailHighReadyMessage = "HAJK_3D_DETAIL_HIGH_READY";
        private const string ImageryMessagePrefix = "HAJK_3D_IMAGERY:";
        private const string ColourModeMessagePrefix = "HAJK_3D_COLOUR:";
        private const string ExaggerationMessagePrefix = "HAJK_3D_EXAGGERATION:";

        //The POI symbol whose icon marks the GPS position
        private const string GpsMarkerSymbol = "Dog";

        /// <summary>
        /// The zoom levels that the detail map of the imagery is shown at. The tiles of the first are shown as soon as they are there. The
        /// tiles of the second, if there is one, replace them when they are there. Satellite imagery goes no higher than the zoom level that
        /// its provider has tiles for: that is 14 for EOX Cloudless and Copernicus Sentinel.
        /// </summary>
        private static (int Zoom, int? HighZoom) GetDetailZooms(MapImagery imagery)
        {
            if (imagery == MapImagery.Map)
            {
                return (DetailMapZoom, DetailMapHighZoom);
            }

            int maxZoom = TileCache.GetSatelliteMaxZoom();
            return (Math.Min(DetailMapZoom, maxZoom), maxZoom >= DetailMapHighZoom ? DetailMapHighZoom : (int?)null);
        }

        /// <summary>The name that the viewer has for the imagery.</summary>
        private static string GetViewerName(MapImagery imagery)
        {
            return imagery.ToString().ToLowerInvariant();
        }

        /// <summary>What the pre-flight check tells about the tiles of the imagery.</summary>
        private string GetTileStatus(Android.Content.Context context, CorridorMapTileSet? tiles)
        {
            if (_imagery == MapImagery.Map)
            {
                return tiles == null
                    ? context.GetString(Resource.String.gpx3d_map_tiles_unchecked)
                    : string.Format(context.GetString(Resource.String.gpx3d_map_tiles_missing), tiles.MissingTileCount);
            }

            int zoom = GetDetailZooms(_imagery).Zoom;
            return tiles == null
                ? string.Format(context.GetString(Resource.String.gpx3d_satellite_tiles_unchecked), zoom)
                : string.Format(context.GetString(Resource.String.gpx3d_satellite_tiles_missing), zoom, tiles.MissingTileCount);
        }

        /// <summary>
        /// Loads only cached tiles of the zoom level whose tile rectangles are within 3 km of a
        /// continuous GPX segment. The resulting tile set forms a narrow corridor rather
        /// than a rectangular area around the GPX bounds.
        /// </summary>
        private static CorridorMapTileSet? LoadCorridorMapTiles(
            IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> routeSegments, int zoom, MapImagery imagery,
            IReadOnlyCollection<(int X, int Y)>? cachedSelection = null,
            Action<HashSet<(int X, int Y)>?>? selectionCaptured = null)
        {
            //The cache of the tile source that the map shows, or the offline database of the satellite imagery provider
            string databasePath = imagery == MapImagery.Satellite
                ? TileCache.GetSatelliteDatabasePath(TileCache.GetSatelliteSourceName())
                : System.IO.Path.Combine(Fragment_Preferences.MapFolder,
                    TileCache.ResolveBrowseTileServer().SourceName + TileCache.MbTilesFileExtension);
            if (!File.Exists(databasePath) || routeSegments.Count == 0)
            {
                return null;
            }

            SQLiteConnection? connection = null;
            try
            {
                connection = new SQLiteConnection(databasePath, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex, true);
                const int QueryBatchSize = 350;
                int tileCount = 1 << zoom;

                HashSet<(int X, int Y)> selectedTiles = cachedSelection != null
                    ? new HashSet<(int X, int Y)>(cachedSelection)
                    : SelectCorridorTiles(routeSegments, tileCount);
                selectionCaptured?.Invoke(selectedTiles);

                // Bounded SQL batches stay below SQLite's variable limit, including
                // long GPX files whose corridor crosses many tiles.
                var candidates = selectedTiles.OrderBy(tile => tile.Y).ThenBy(tile => tile.X).ToList();
                var rows = new List<MapTile>();
                for (int offset = 0; offset < candidates.Count; offset += QueryBatchSize)
                {
                    var batch = candidates.Skip(offset).Take(QueryBatchSize).ToList();
                    var conditions = string.Join(" OR ", batch.Select(_ => "(tile_column = ? AND tile_row = ?)"));
                    var arguments = new object[1 + batch.Count * 2];
                    arguments[0] = zoom;
                    for (int i = 0; i < batch.Count; i++)
                    {
                        arguments[1 + i * 2] = batch[i].X;
                        arguments[2 + i * 2] = tileCount - batch[i].Y - 1; // MBTiles stores TMS rows.
                    }

                    string sql = "SELECT zoom_level, tile_column, tile_row, tile_data FROM tiles WHERE zoom_level = ? AND (" + conditions + ")";
                    rows.AddRange(connection.Query<MapTile>(sql, arguments));
                }

                var rowsByCoordinate = rows
                    .GroupBy(tile => (X: tile.TileColumn, Y: tileCount - tile.TileRow - 1))
                    .ToDictionary(group => group.Key, group => group.First());

                var availableTiles = new List<(int X, int Y, byte[] Data)>();
                int missingTileCount = 0;
                foreach (var coordinate in selectedTiles)
                {
                    if (!rowsByCoordinate.TryGetValue(coordinate, out MapTile? tile) ||
                        tile.TileData is not { Length: > 0 })
                    {
                        missingTileCount++;
                        continue;
                    }

                    availableTiles.Add((tile.TileColumn, tileCount - tile.TileRow - 1, tile.TileData));
                }

                Serilog.Log.Information(
                    "Fragment_gpx_3d - Selected {AvailableTileCount} cached zoom-{Zoom} tiles ({CandidateTileCount} candidates) within {Radius} m GPX corridor",
                    availableTiles.Count, zoom, selectedTiles.Count, DetailMapCorridorRadiusMeters);

                // Atlas slots are assigned across the corridor tile set. Each atlas is
                // bounded to 4x4 tiles to limit texture size on mobile devices.
                var orderedTiles = availableTiles.OrderBy(tile => tile.Y).ThenBy(tile => tile.X).ToList();

                //The web view shows an image that it has loaded before when it is asked for the same address again,
                //so the tiles of every set have addresses of their own
                int tileSetId = CorridorMapTileImageStore.CreateId();
                var tiles = orderedTiles.Select((tile, index) => (object)new
                {
                    x = tile.X,
                    y = tile.Y,
                    zoom,
                    atlasIndex = index / DetailTilesPerAtlas,
                    atlasColumn = index % DetailAtlasColumns,
                    atlasRow = (index % DetailTilesPerAtlas) / DetailAtlasColumns,
                    src = "/gpx3d-tiles/" + tileSetId + "/" + index + ".png"
                }).ToList();

                long tileDataBytes = orderedTiles.Sum(tile => (long)tile.Data.Length);
                long atlasCount = (tiles.Count + DetailTilesPerAtlas - 1) / DetailTilesPerAtlas;
                long atlasTextureBytes = atlasCount * 1024L * 1024 * 4;
                long workingAtlasCanvasBytes = tiles.Count > 0 ? 1024L * 1024 * 4 : 0;
                Serilog.Log.Information(
                    "Fragment_gpx_3d - Prepared {TileCount} cached zoom-{Zoom} corridor tiles within {Radius} m across {AtlasCount} atlases ({TileDataBytes} image bytes); WebGL texture allocation {TextureMiB:F1} MiB, working canvas {CanvasMiB:F1} MiB",
                    tiles.Count, zoom, DetailMapCorridorRadiusMeters,
                    atlasCount, tileDataBytes,
                    atlasTextureBytes / (1024.0 * 1024.0),
                    workingAtlasCanvasBytes / (1024.0 * 1024.0));

                var imageStore = new CorridorMapTileImageStore(
                    tileSetId, orderedTiles.Select(tile => tile.Data).ToArray());
                var detailMap = new
                {
                    atlasColumns = DetailAtlasColumns,
                    tiles
                };
                return new CorridorMapTileSet(detailMap, tiles, imageStore, missingTileCount);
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

        /// <summary>The map tiles within <see cref="DetailMapCorridorRadiusMeters"/> of the route or track.</summary>
        private static HashSet<(int X, int Y)> SelectCorridorTiles(
            IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> routeSegments,
            int tileCount)
        {
            const double worldSize = 40075016.68557849;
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
                    double projectedRadius = DetailMapCorridorRadiusMeters / cosine;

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

            return selectedTiles;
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

        private static void LogMemoryDiagnostics(string stage)
        {
            try
            {
                using var memoryInfo = new Android.OS.Debug.MemoryInfo();
                Android.OS.Debug.GetMemoryInfo(memoryInfo);

                long managedHeapBytes = GC.GetTotalMemory(false);
                long nativeHeapBytes = Android.OS.Debug.NativeHeapAllocatedSize;
                string graphicsMemoryKb = memoryInfo.GetMemoryStat("summary.graphics") ?? "unavailable";

                Serilog.Log.Information(
                    "Fragment_gpx_3d MEMORY - {Stage}; process PSS {TotalPssMiB:F1} MiB (Dalvik {DalvikPssMiB:F1}, native {NativePssMiB:F1}, other {OtherPssMiB:F1}); graphics {GraphicsMemoryKb} KiB; .NET managed heap {ManagedHeapMiB:F1} MiB; native heap allocated {NativeHeapMiB:F1} MiB",
                    stage,
                    memoryInfo.TotalPss / 1024.0,
                    memoryInfo.DalvikPss / 1024.0,
                    memoryInfo.NativePss / 1024.0,
                    memoryInfo.OtherPss / 1024.0,
                    graphicsMemoryKb,
                    managedHeapBytes / (1024.0 * 1024.0),
                    nativeHeapBytes / (1024.0 * 1024.0));
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "Fragment_gpx_3d - Unable to collect Android memory diagnostics at {Stage}", stage);
            }
        }

        private sealed class CorridorMapTileSet
        {
            public object Data { get; }
            public IReadOnlyList<object> Tiles { get; }
            public CorridorMapTileImageStore Images { get; }
            public int MissingTileCount { get; }

            /// <summary>Every tile of the corridor is there.</summary>
            public bool IsComplete => MissingTileCount == 0 && Tiles.Count > 0;

            public CorridorMapTileSet(object data, IReadOnlyList<object> tiles, CorridorMapTileImageStore images, int missingTileCount)
            {
                Data = data;
                Tiles = tiles;
                Images = images;
                MissingTileCount = missingTileCount;
            }
        }

        private sealed class CorridorMapTileImageStore
        {
            private static int _lastId;

            private readonly int _id;
            private byte[][]? _images;
            private int _servedImageCount;

            public int ImageCount { get; }
            public int ServedImageCount => Volatile.Read(ref _servedImageCount);

            /// <summary>The number that makes the addresses of the images of a tile set different from the ones of every other set.</summary>
            public static int CreateId()
            {
                return Interlocked.Increment(ref _lastId);
            }

            public CorridorMapTileImageStore(int id, byte[][] images)
            {
                _id = id;
                _images = images;
                ImageCount = images.Length;
            }

            /// <summary>The image of a tile. A viewer that is still busy with an earlier tile set gets nothing, not the images of this one.</summary>
            public bool TryGetImage(int tileSetId, int index, out byte[]? image)
            {
                byte[][]? images = Volatile.Read(ref _images);
                if (tileSetId == _id && images != null && (uint)index < (uint)images.Length)
                {
                    image = images[index];
                    Interlocked.Increment(ref _servedImageCount);
                    return true;
                }

                image = null;
                return false;
            }

            public void Release()
            {
                Interlocked.Exchange(ref _images, null);
            }
        }

        private sealed class WebChromeClientWithMemoryDiagnostics : WebChromeClient
        {
            private readonly Action<string> _onMessage;

            public WebChromeClientWithMemoryDiagnostics(Action<string> onMessage)
            {
                _onMessage = onMessage;
            }

            public override bool OnConsoleMessage(ConsoleMessage? consoleMessage)
            {
                string? message = consoleMessage?.Message();
                if (message != null && message.StartsWith(ViewerMessagePrefix, StringComparison.Ordinal))
                {
                    _onMessage(message);
                    return true;
                }

                return base.OnConsoleMessage(consoleMessage);
            }
        }

        private sealed class WebViewClientWithProgress : WebViewClient
        {
            private const string DetailTileRequestPrefix = "https://appassets.androidplatform.net/gpx3d-tiles/";
            private readonly Action _onPageFinished;
            private CorridorMapTileImageStore? _tileImages;

            public WebViewClientWithProgress(Action onPageFinished, CorridorMapTileImageStore? tileImages)
            {
                _onPageFinished = onPageFinished;
                _tileImages = tileImages;
            }

            public void SetTileImages(CorridorMapTileImageStore? tileImages)
            {
                Volatile.Write(ref _tileImages, tileImages);
            }

            public void ReleaseTileImages()
            {
                CorridorMapTileImageStore? images = Interlocked.Exchange(ref _tileImages, null);
                if (images == null) return;
                int servedImageCount = images.ServedImageCount;
                images.Release();
                Serilog.Log.Information(
                    "Fragment_gpx_3d - Served {ServedImageCount}/{AvailableImageCount} local map tile image resources; released cached image data",
                    servedImageCount, images.ImageCount);
            }

            public override WebResourceResponse? ShouldInterceptRequest(Android.Webkit.WebView? view, IWebResourceRequest? request)
            {
                string? url = request?.Url?.ToString();
                if (url != null && url.StartsWith(DetailTileRequestPrefix, StringComparison.Ordinal))
                {
                    //The tile set, then the tile in the set, as in "3/17.png"
                    string[] resourceName = url.Substring(DetailTileRequestPrefix.Length).Split('/');
                    if (resourceName.Length == 2 &&
                        resourceName[1].EndsWith(".png", StringComparison.Ordinal) &&
                        int.TryParse(resourceName[0], out int tileSetId) &&
                        int.TryParse(resourceName[1].AsSpan(0, resourceName[1].Length - 4), out int tileIndex) &&
                        Volatile.Read(ref _tileImages)?.TryGetImage(tileSetId, tileIndex, out byte[]? image) == true &&
                        image != null)
                    {
                        return new WebResourceResponse(GetImageMimeType(image), null, new MemoryStream(image, writable: false));
                    }

                    return new WebResourceResponse("text/plain", "utf-8", new MemoryStream(Array.Empty<byte>()));
                }

                return base.ShouldInterceptRequest(view, request);
            }

            /// <summary>The map tiles are PNG images, the satellite tiles are JPEG images.</summary>
            private static string GetImageMimeType(byte[] image)
            {
                return image.Length > 2 && image[0] == 0xFF && image[1] == 0xD8 ? "image/jpeg" : "image/png";
            }

            public override void OnPageFinished(Android.Webkit.WebView? view, string? url)
            {
                base.OnPageFinished(view, url);
                _onPageFinished();
            }
        }

        private async Task LoadHighZoomMapTilesAsync(
            IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> routeSegments,
            string cacheKey,
            MapImagery imagery,
            WebViewClientWithProgress tileClient,
            Android.Webkit.WebView webView)
        {
            try
            {
                //Satellite imagery that has no tiles for the high zoom level stays as it is
                if (GetDetailZooms(imagery).HighZoom == null)
                {
                    return;
                }

                var timer = Stopwatch.StartNew();

                //The selection is cached for the map: the satellite imagery can have other zoom levels
                ThreeDPreflightCachePayload? cachedPayload = imagery == MapImagery.Map
                    ? await Task.Run(() => ThreeDPreflightCache.Get<ThreeDPreflightCachePayload>(cacheKey))
                    : null;
                HashSet<(int X, int Y)>? cachedSelection = cachedPayload != null && cachedPayload.MapTilesZoom16.Count > 0
                    ? cachedPayload.MapTilesZoom16.Select(tile => (X: tile[0], Y: tile[1])).ToHashSet()
                    : null;
                HashSet<(int X, int Y)>? selectedTiles = null;
                CorridorMapTileSet? highZoomTiles = await Task.Run(() =>
                    LoadCorridorMapTiles(routeSegments, DetailMapHighZoom, imagery, cachedSelection,
                        selection => selectedTiles = selection));
                if (cachedPayload != null && cachedSelection == null && selectedTiles != null)
                {
                    cachedPayload.MapTilesZoom16 = selectedTiles.Select(tile => new[] { tile.X, tile.Y }).ToList();
                    await Task.Run(() => ThreeDPreflightCache.Put(cacheKey, cachedPayload));
                }
                if (highZoomTiles == null)
                {
                    Serilog.Log.Warning("Fragment_gpx_3d - Zoom 16 corridor lookup failed; retaining zoom 15");
                    return;
                }

                Serilog.Log.Information(
                    "Fragment_gpx_3d PERF - Zoom 16 corridor lookup: {ElapsedMs} ms; {TileCount} tiles; {MissingTiles} missing; selection {SelectionMode}",
                    timer.ElapsedMilliseconds, highZoomTiles.Tiles.Count,
                    highZoomTiles.MissingTileCount,
                    cachedSelection == null ? "calculated" : "cached");
                if (!highZoomTiles.IsComplete)
                {
                    highZoomTiles.Images.Release();
                    Serilog.Log.Warning("Fragment_gpx_3d - Zoom 16 corridor is incomplete; retaining zoom 15 as the fallback layer");
                    return;
                }

                string tilesJson = JsonSerializer.Serialize(highZoomTiles.Tiles);
                if (!webView.Post(() =>
                {
                    //The user can have chosen the other imagery while the tiles were loaded
                    if (!IsAdded || _webView != webView || imagery != _imagery)
                    {
                        highZoomTiles.Images.Release();
                        return;
                    }

                    tileClient.SetTileImages(highZoomTiles.Images);
                    webView.EvaluateJavascript("window.replaceDetailMapTiles(" + tilesJson + ",'" + DetailHighReadyMessage + "');", null);
                    LogMemoryDiagnostics("zoom 16 metadata supplied; atlas construction started");
                }))
                {
                    highZoomTiles.Images.Release();
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Fragment_gpx_3d - Unable to load zoom 16 corridor; retaining zoom 15");
            }
        }

        /// <summary>
        /// Shows the imagery that the user chose with the switch of the viewer. The tiles of its first zoom level replace the tiles that are shown.
        /// The viewer then reports that they are shown, and the tiles of the high zoom level follow, as when the view opens.
        /// </summary>
        private async Task ChangeImageryAsync(
            string imageryName,
            IReadOnlyList<List<(double Latitude, double Longitude, double? Elevation)>> routeSegments,
            WebViewClientWithProgress tileClient,
            Android.Webkit.WebView webView)
        {
            try
            {
                if (!Enum.TryParse(imageryName, ignoreCase: true, out MapImagery imagery) || !Enum.IsDefined(imagery))
                {
                    Serilog.Log.Warning("Fragment_gpx_3d - The viewer asked for the unknown imagery '{Imagery}'", imageryName);
                    CancelImageryChange(webView);
                    return;
                }

                int zoom = GetDetailZooms(imagery).Zoom;
                CorridorMapTileSet? tiles = await Task.Run(() => LoadCorridorMapTiles(routeSegments, zoom, imagery));
                if (tiles == null || tiles.Tiles.Count == 0)
                {
                    tiles?.Images.Release();
                    Serilog.Log.Warning("Fragment_gpx_3d - There are no {Imagery} tiles for this route at zoom {Zoom}", imagery, zoom);
                    Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.gpx3d_no_satellite_tiles));
                    CancelImageryChange(webView);
                    return;
                }

                string script = "window.showImagery('" + GetViewerName(imagery) + "');" +
                    "window.replaceDetailMapTiles(" + JsonSerializer.Serialize(tiles.Tiles) + ",'" + DetailReadyMessage + "');";
                if (!webView.Post(() =>
                {
                    if (!IsAdded || _webView != webView)
                    {
                        tiles.Images.Release();
                        return;
                    }

                    _imagery = imagery;
                    MapImageryPreference.Set3D(imagery);
                    if (webView.Parent is Android.Views.View root)
                    {
                        MapAttribution.ApplyTo3D(root, imagery);
                    }

                    tileClient.SetTileImages(tiles.Images);
                    webView.EvaluateJavascript(script, null);
                    LogMemoryDiagnostics("imagery changed; atlas construction started");
                }))
                {
                    tiles.Images.Release();
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Fragment_gpx_3d - Unable to change the imagery to '{Imagery}'", imageryName);
                CancelImageryChange(webView);
            }
        }

        /// <summary>Tells the viewer that the imagery stays as it was, so it stops showing that it is busy.</summary>
        private void CancelImageryChange(Android.Webkit.WebView webView)
        {
            webView.Post(() =>
            {
                if (IsAdded && _webView == webView)
                {
                    webView.EvaluateJavascript("window.cancelImageryChange();", null);
                }
            });
        }

        private void ShowError(Android.Views.View view, int messageId)
        {
            if (!IsAdded)
            {
                return;
            }

            Toast.MakeText(view.Context, messageId, ToastLength.Long)?.Show();
            ClosePage();
        }

        public override void OnDestroyView()
        {
            LocationForegroundService.LocationUpdated -= OnLocationUpdated;
            _viewLifetime?.Cancel();
            _viewLifetime?.Dispose();
            _viewLifetime = null;

            //The dialog can still be open if the user pressed back while it was shown
            _preflightDialog?.Dismiss();
            _preflightDialog = null;
            if (!_routeLoading)
            {
                ReleasePrepared();
            }

            if (_webView != null)
            {
                //Android wants a WebView out of the view hierarchy before it is destroyed
                (_webView.Parent as ViewGroup)?.RemoveView(_webView);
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
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src 'self' data: blob:;">
<style>
html,body{margin:0;width:100%;height:100%;overflow:hidden;background:#dce8ef;font-family:sans-serif}
#scene{position:absolute;inset:0;width:100%;height:100%;display:block;touch-action:none}
#rendering{position:fixed;inset:0;display:flex;align-items:center;justify-content:center;background:#dce8efdd;z-index:5}
#rendering.hidden{display:none}
#rendering .spinner{width:42px;height:42px;border:4px solid #9aabb5;border-top-color:#1565c0;border-radius:50%;animation:spin .8s linear infinite}
@keyframes spin{to{transform:rotate(360deg)}}
#fatal{display:none;position:fixed;inset:16px;align-items:center;justify-content:center;text-align:center;padding:18px;background:#fff;color:#263238;border:1px solid #90a4ae;border-radius:8px;z-index:10}
#fatal.visible{display:flex}
/* One line. Imagery is top left, where the switch of the 2D map is */
#controls{position:fixed;top:16px;left:16px;right:4px;z-index:4;display:flex;flex-wrap:wrap;align-items:flex-start;gap:4px;pointer-events:none}
#colour-mode,#terrain-exaggeration,#imagery{pointer-events:auto;display:flex;padding:3px;gap:2px;border:1px solid #607d8b;border-radius:7px;background:#fff;box-shadow:0 2px 6px #0003}
#colour-mode button,#terrain-exaggeration button,#imagery button{padding:5px 8px;border:0;border-radius:4px;background:transparent;color:#263238;font-size:12px;font-weight:600;line-height:1.2}
#colour-mode button,#terrain-exaggeration button{padding-left:4px;padding-right:4px}
#colour-mode button.active,#terrain-exaggeration button.active,#imagery button.active{background:#263238;color:#fff}
#colour-mode button:focus-visible,#terrain-exaggeration button:focus-visible,#imagery button:focus-visible{outline:2px solid #1976d2;outline-offset:1px}
#gps-marker{position:absolute;display:none;width:36px;height:36px;object-fit:contain;pointer-events:none;z-index:3;transform:translate(-50%,-100%);filter:drop-shadow(0 1px 2px #263238)}
</style>
</head>
<body>
<canvas id="scene"></canvas>
<img id="gps-marker" alt="GPS position">
<div id="rendering"><div class="spinner"></div></div>
<div id="fatal"></div>
<div id="controls">
<div id="imagery" role="group" aria-label="Map or satellite imagery"><button type="button" data-imagery="map" aria-pressed="true" class="active">OSM</button><button type="button" data-imagery="satellite" aria-pressed="false">Satellite</button></div>
<div id="colour-mode" role="group" aria-label="Line colour mode"><button type="button" data-mode="gradient">Gradient</button><button type="button" data-mode="elevation">Elevation</button></div>
<div id="terrain-exaggeration" role="group" aria-label="Terrain vertical exaggeration"><button type="button" data-exaggeration="1">1×</button><button type="button" data-exaggeration="2">2×</button><button type="button" data-exaggeration="3">3×</button></div>
</div>
<script>
'use strict';
const data=__GPX_DATA__;
const canvas=document.getElementById('scene');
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
 const jsInitStart=performance.now();
 let yaw=-0.35,pitch=0.82,zoom=1,panX=0,panY=0;
 // Zoom is an orthographic screen-scale change, not camera movement through the 3D world.
 // This allows closer inspection without moving the viewpoint below the terrain surface.
 const MIN_ZOOM=0.35,MAX_ZOOM=20;
 let pointers=new Map(),lastPinch=0,lastCenter=null,framePending=false;
 let routeColorMode=data.colourMode;
 let terrainExaggeration=data.exaggeration;
 function showActive(buttons,isActive){
  buttons.forEach(item=>{
   const active=isActive(item);
   item.classList.toggle('active',active);
   item.setAttribute('aria-pressed',String(active));
  });
 }
 const verticalScale=1.5;
 const exaggerationButtons=document.querySelectorAll('#terrain-exaggeration button');
 const showExaggeration=()=>showActive(exaggerationButtons,item=>Number(item.dataset.exaggeration)===terrainExaggeration);
 showExaggeration();
 exaggerationButtons.forEach(button=>button.addEventListener('click',()=>{
  terrainExaggeration=Number(button.dataset.exaggeration);
  showExaggeration();
  console.log('HAJK_3D_EXAGGERATION:'+terrainExaggeration);
  scheduleDraw();
 }));
 const colourModeButtons=document.querySelectorAll('#colour-mode button');
 const showColourMode=()=>showActive(colourModeButtons,item=>item.dataset.mode===routeColorMode);
 showColourMode();
 colourModeButtons.forEach(button=>button.addEventListener('click',()=>{
  routeColorMode=button.dataset.mode;
  showColourMode();
  console.log('HAJK_3D_COLOUR:'+routeColorMode);
  scheduleDraw();
 }));
 // The app has the tiles of the imagery. It answers a tap with showImagery() and replaceDetailMapTiles(), or with cancelImageryChange()
 const imageryButtons=document.querySelectorAll('#imagery button');
 window.showImagery=function(imagery){
  showActive(imageryButtons,item=>item.dataset.imagery===imagery);
 };
 window.cancelImageryChange=function(){loadingElement.classList.add('hidden');};
 imageryButtons.forEach(button=>button.addEventListener('click',()=>{
  if(button.classList.contains('active'))return;
  // The spinner also stops taps on the switch while the tiles are loaded
  loadingElement.classList.remove('hidden');
  console.log('HAJK_3D_IMAGERY:'+button.dataset.imagery);
 }));
 window.showImagery(data.imagery);
 const worldSize=40075016.68557849;
 const gridWidth=data.gridWidth,gridHeight=data.gridHeight;
 const validHeights=data.heights.filter(Number.isFinite);
 const minHeight=validHeights.length?Math.min.apply(null,validHeights):0;
 const maxHeight=validHeights.length?Math.max.apply(null,validHeights):1;
 const baseHeight=Number.isFinite(data.baseElevation)?data.baseElevation:(minHeight+maxHeight)/2;
 const extent=Math.max(data.viewExtent||Math.max(data.maxX-data.minX,data.maxY-data.minY),1);
 let viewScale=1,depthRange=Math.max(extent*2,Math.abs(maxHeight-minHeight)*3,1000);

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
 const cameraUniforms=['uViewport','uPan','uYaw','uPitch','uScale','uZoom','uBaseHeight','uVerticalScale','uTerrainExaggeration','uDepthRange'];
 const projectionFunction=
  'vec4 projectPoint(vec3 p){'+
  'float c=cos(uYaw),s=sin(uYaw);'+
  'float xx=p.x*c-p.z*s;float zz=p.x*s+p.z*c;'+
  'float v=(p.y-uBaseHeight)*uVerticalScale*uTerrainExaggeration;'+
  'float sy=v*cos(uPitch)+zz*sin(uPitch);'+
  'float depth=-zz*cos(uPitch)+v*sin(uPitch);'+
  'float xNdc=xx*uScale*uZoom*2.0/uViewport.x+uPan.x;'+
  'float yNdc=sy*uScale*uZoom*2.0/uViewport.y+uPan.y;'+
  'float zNdc=clamp(-depth/uDepthRange,-0.99,0.99);'+
  'return vec4(xNdc,yNdc,zNdc,1.0);}';
 const commonUniformDeclarations=
  'uniform vec2 uViewport;uniform vec2 uPan;uniform float uYaw;uniform float uPitch;'+
  'uniform float uScale;uniform float uZoom;uniform float uBaseHeight;'+
  'uniform float uVerticalScale;uniform float uTerrainExaggeration;uniform float uDepthRange;';
 const detailProgram=createProgram(
  'attribute vec3 aPosition;attribute vec2 aUv;attribute vec3 aNormal;'+commonUniformDeclarations+
  'varying vec2 vUv;varying float vLight;'+projectionFunction+
  'void main(){gl_Position=projectPoint(aPosition);vUv=aUv;'+
  'vec3 n=normalize(vec3(aNormal.x,aNormal.y/uTerrainExaggeration,aNormal.z));'+
  'vLight=0.72+0.28*max(dot(n,normalize(vec3(-0.35,0.85,0.4))),0.0);}',
  'precision mediump float;uniform sampler2D uDetailMap;varying vec2 vUv;varying float vLight;'+
  'void main(){vec4 mapColor=texture2D(uDetailMap,vUv);if(mapColor.a<0.5)discard;'+
  'gl_FragColor=vec4(mapColor.rgb*vLight,1.0);}',
  ['aPosition','aUv','aNormal'],
  cameraUniforms.concat(['uDetailMap'])
 );
 const routeProgram=createProgram(
  'attribute vec3 aPosition;attribute vec3 aPrevious;attribute vec3 aNext;attribute float aSide;attribute float aGrade;attribute float aElevation;'+
  commonUniformDeclarations+'uniform float uLineWidthPx;varying float vGrade;varying float vElevation;'+
  projectionFunction+
  'void main(){vec4 current=projectPoint(aPosition);vec2 p=current.xy/current.w;'+
  'vec2 before=projectPoint(aPrevious).xy;vec2 after=projectPoint(aNext).xy;'+
  'vec2 d1=p-before;vec2 d2=after-p;float l1=length(d1);float l2=length(d2);'+
  'if(l1<0.00001)d1=d2;else d1/=l1;if(l2<0.00001)d2=d1;else d2/=l2;'+
  'vec2 tangent=d1+d2;if(length(tangent)<0.00001)tangent=d2;else tangent=normalize(tangent);'+
  'vec2 normal=vec2(-tangent.y,tangent.x);float denominator=max(0.5,abs(dot(normal,vec2(-d1.y,d1.x))));'+
  'float miter=min(2.0,1.0/denominator);'+
  'vec2 offset=normal*aSide*miter*uLineWidthPx*vec2(2.0/uViewport.x,2.0/uViewport.y);'+
  'current.xy+=offset*current.w;gl_Position=current;vGrade=aGrade;vElevation=aElevation;}',
  'precision mediump float;uniform float uColorMode;varying float vGrade;varying float vElevation;'+
  'vec3 gradientColour(float grade){'+
  'if(grade<3.0)return vec3(0.10,0.72,0.24);'+
  'if(grade<9.0)return mix(vec3(0.10,0.72,0.24),vec3(0.65,0.82,0.16),(grade-3.0)/6.0);'+
  'if(grade<18.0)return mix(vec3(0.95,0.88,0.12),vec3(1.0,0.58,0.08),(grade-9.0)/9.0);'+
  'if(grade<30.0)return mix(vec3(1.0,0.58,0.08),vec3(0.92,0.18,0.12),(grade-18.0)/12.0);'+
  'if(grade<40.0)return mix(vec3(0.92,0.18,0.12),vec3(0.78,0.12,0.48),(grade-30.0)/10.0);'+
  'if(grade<50.0)return mix(vec3(0.78,0.12,0.48),vec3(0.48,0.12,0.72),(grade-40.0)/10.0);'+
  'return vec3(0.30,0.08,0.58);}'+
  'vec3 elevationColour(float elevation){'+
  'if(elevation<0.0)return vec3(0.38,0.05,0.62);'+
  'float t=clamp(elevation/3000.0,0.0,1.0);'+
  'if(t<0.17)return mix(vec3(0.38,0.05,0.62),vec3(0.10,0.20,0.90),t/0.17);'+
  'if(t<0.34)return mix(vec3(0.10,0.20,0.90),vec3(0.0,0.75,0.95),(t-0.17)/0.17);'+
  'if(t<0.50)return mix(vec3(0.0,0.75,0.95),vec3(0.10,0.75,0.25),(t-0.34)/0.16);'+
  'if(t<0.67)return mix(vec3(0.10,0.75,0.25),vec3(0.95,0.90,0.05),(t-0.50)/0.17);'+
  'if(t<0.84)return mix(vec3(0.95,0.90,0.05),vec3(1.0,0.45,0.05),(t-0.67)/0.17);'+
  'return mix(vec3(1.0,0.45,0.05),vec3(0.90,0.05,0.05),(t-0.84)/0.16);}'+
  'void main(){vec3 colour=uColorMode<0.5?gradientColour(vGrade):elevationColour(vElevation);gl_FragColor=vec4(colour,1.0);}',
  ['aPosition','aPrevious','aNext','aSide','aGrade','aElevation'],
  cameraUniforms.concat(['uLineWidthPx','uColorMode'])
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
  gl.uniform1f(u.uBaseHeight,baseHeight);gl.uniform1f(u.uVerticalScale,verticalScale);
  gl.uniform1f(u.uTerrainExaggeration,terrainExaggeration);
  gl.uniform1f(u.uDepthRange,depthRange*terrainExaggeration);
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
  const normals=new Float32Array(count*3);
  for(let row=0;row<gridHeight;row++){
   for(let column=0;column<gridWidth;column++){
    const index=row*gridWidth+column;
    const height=data.heights[index];
    positions[index*3]=data.xCoordinates[column];
    positions[index*3+1]=Number.isFinite(height)?height:baseHeight;
    positions[index*3+2]=data.zCoordinates[row];
   }
  }
  const addFaceNormal=(ia,ib,ic)=>{
   const ax=positions[ia*3],ay=positions[ia*3+1],az=positions[ia*3+2];
   const bx=positions[ib*3],by=positions[ib*3+1],bz=positions[ib*3+2];
   const cx=positions[ic*3],cy=positions[ic*3+1],cz=positions[ic*3+2];
   const ux=bx-ax,uy=by-ay,uz=bz-az,vx=cx-ax,vy=cy-ay,vz=cz-az;
   let nx=uy*vz-uz*vy,ny=uz*vx-ux*vz,nz=ux*vy-uy*vx;
   if(ny<0){nx=-nx;ny=-ny;nz=-nz;}
   for(const index of [ia,ib,ic]){
    normals[index*3]+=nx;
    normals[index*3+1]+=ny;
    normals[index*3+2]+=nz;
   }
  };
  for(let row=0;row<gridHeight-1;row++){
   for(let column=0;column<gridWidth-1;column++){
    const a=row*gridWidth+column,b=a+1,d=(row+1)*gridWidth+column+1,e=d-1;
    if(Number.isFinite(data.heights[a])&&Number.isFinite(data.heights[e])&&Number.isFinite(data.heights[b]))
     addFaceNormal(a,e,b);
    if(Number.isFinite(data.heights[b])&&Number.isFinite(data.heights[e])&&Number.isFinite(data.heights[d]))
     addFaceNormal(b,e,d);
   }
  }
  for(let i=0;i<count;i++){
   const length=Math.hypot(normals[i*3],normals[i*3+1],normals[i*3+2]);
   if(length>0){
    normals[i*3]/=length;normals[i*3+1]/=length;normals[i*3+2]/=length;
   }else{
    normals[i*3]=0;normals[i*3+1]=1;normals[i*3+2]=0;
   }
  }
  return {positions,normals};
 }
 const terrain=buildTerrain();
 const terrainBuildMs=performance.now()-jsInitStart;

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
 function findTerrainInterval(values,value,descending){
  if(values.length<2)return -1;
  if(descending
    ?(value>values[0]||value<values[values.length-1])
    :(value<values[0]||value>values[values.length-1]))return -1;
  let low=0,high=values.length-1;
  while(high-low>1){
   const middle=(low+high)>>1;
   const afterMiddle=descending?value<=values[middle]:value>=values[middle];
   if(afterMiddle)low=middle;else high=middle;
  }
  return low;
 }
 function getTileAxisCoordinates(values,min,max,descending){
  // Keep original terrain sample coordinates inside the tile, adding exact
  // tile edges. A small tolerance prevents duplicate nearly-identical edges.
  const innerMin=min+0.001,innerMax=max-0.001;
  let low=0,high=values.length;
  while(low<high){
   const middle=(low+high)>>1;
   const beforeRange=descending
    ?values[middle]>=innerMax
    :values[middle]<=innerMin;
   if(beforeRange)low=middle+1;else high=middle;
  }
  const result=[descending?max:min];
  for(let i=low;i<values.length;i++){
   const value=values[i];
   if(descending){
    if(value<=innerMin)break;
    if(value<innerMax)result.push(value);
   }else{
    if(value>=innerMax)break;
    if(value>innerMin)result.push(value);
   }
  }
  result.push(descending?min:max);
  return result;
 }
 function sampleTerrainVertex(x,z){
  const column=findTerrainInterval(data.xCoordinates,x,false);
  const row=findTerrainInterval(data.zCoordinates,z,true);
  if(column<0||row<0)return null;
  const tx=(x-data.xCoordinates[column])/
      (data.xCoordinates[column+1]-data.xCoordinates[column]);
  const tz=(z-data.zCoordinates[row])/
      (data.zCoordinates[row+1]-data.zCoordinates[row]);
  const a=row*gridWidth+column,b=a+1,e=(row+1)*gridWidth+column,d=e+1;
  const weights=tx+tz<=1
   ?[[a,1-tx-tz],[e,tz],[b,tx]]
   :[[b,1-tz],[e,1-tx],[d,tx+tz-1]];
  // Do not interpolate across a missing elevation sample. Returning null
  // prevents map-textured terrain from being drawn over unknown ground.
  for(const [index] of weights){
   if(!Number.isFinite(data.heights[index]))return null;
  }
  const positions=terrain.positions,normals=terrain.normals;
  let height=0,nx=0,ny=0,nz=0;
  for(const [index,weight] of weights){
   const p=index*3;
   height+=positions[p+1]*weight;
   nx+=normals[p]*weight;
   ny+=normals[p+1]*weight;
   nz+=normals[p+2]*weight;
  }
  const normalLength=Math.hypot(nx,ny,nz)||1;
  return [height,nx/normalLength,ny/normalLength,nz/normalLength];
 }
 function buildDetailTerrainMeshes(tiles,onReady){
  if(!tiles.length){
   if(onReady)onReady();
   return [];
  }
  const atlasGroups=new Map();
  for(const tile of tiles){
   if(!atlasGroups.has(tile.atlasIndex))atlasGroups.set(tile.atlasIndex,[]);
   atlasGroups.get(tile.atlasIndex).push(tile);
  }

  const batches=[];
  let atlasLoadQueue=Promise.resolve();
  const atlasLoadStart=performance.now();
  for(const [atlasIndex,atlasTiles] of atlasGroups){
   const tileGrids=atlasTiles.map(tile=>{
    const bounds=terrainTileBounds(tile);
    const xCoordinates=getTileAxisCoordinates(data.xCoordinates,bounds.minX,bounds.maxX,false);
    const zCoordinates=getTileAxisCoordinates(data.zCoordinates,bounds.minZ,bounds.maxZ,true);
    return {tile,bounds,xCoordinates,zCoordinates};
   });
   const totalVertexCount=tileGrids.reduce((total,grid)=>
    total+(grid.xCoordinates.length-1)*(grid.zCoordinates.length-1)*6,0);
   if(!totalVertexCount)continue;

   // Each tile mesh uses its exact geographic edges. Neighbouring tiles
   // therefore share the same positions and terrain heights at their seam.
   const vertices=new Float32Array(totalVertexCount*8);
   let vertexOffset=0;
   const tilePixels=256,atlasColumns=(data.detailMap&&data.detailMap.atlasColumns)||4;
   const atlasSize=tilePixels*atlasColumns,gutter=1.5,usablePixels=tilePixels-2*gutter;
   for(const grid of tileGrids){
    const {tile,bounds,xCoordinates,zCoordinates}=grid;
    const columns=xCoordinates.length,rows=zCoordinates.length;
    const tileGrid=new Float32Array(columns*rows*8);
    const tileGridValid=new Uint8Array(columns*rows);
    for(let row=0;row<rows;row++){
     const z=zCoordinates[row];
     for(let column=0;column<columns;column++){
      const vertex=row*columns+column,index=vertex*8;
      const x=xCoordinates[column],sampled=sampleTerrainVertex(x,z);
      if(!sampled)continue;
      tileGridValid[vertex]=1;
      tileGrid[index]=x;
      tileGrid[index+1]=sampled[0];
      tileGrid[index+2]=z;
      tileGrid[index+3]=(tile.atlasColumn*tilePixels+gutter+
          (x-bounds.minX)/bounds.size*usablePixels)/atlasSize;
      tileGrid[index+4]=(tile.atlasRow*tilePixels+gutter+
          (bounds.maxZ-z)/bounds.size*usablePixels)/atlasSize;
      tileGrid[index+5]=sampled[1];
      tileGrid[index+6]=sampled[2];
      tileGrid[index+7]=sampled[3];
     }
    }
    const copyVertex=index=>{
     const source=index*8;
     for(let component=0;component<8;component++)
      vertices[vertexOffset++]=tileGrid[source+component];
    };
    for(let row=0;row<rows-1;row++){
     for(let column=0;column<columns-1;column++){
      const a=row*columns+column,b=a+1,e=(row+1)*columns+column,d=e+1;
      // Omit each triangle independently if any vertex needs missing elevation.
      if(tileGridValid[a]&&tileGridValid[e]&&tileGridValid[b]){
       copyVertex(a);copyVertex(e);copyVertex(b);
      }
      if(tileGridValid[b]&&tileGridValid[e]&&tileGridValid[d]){
       copyVertex(b);copyVertex(e);copyVertex(d);
      }
     }
    }
   }

   const texture=gl.createTexture();
   gl.bindTexture(gl.TEXTURE_2D,texture);
   gl.texImage2D(gl.TEXTURE_2D,0,gl.RGBA,1,1,0,gl.RGBA,gl.UNSIGNED_BYTE,new Uint8Array([0,0,0,0]));
   gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,gl.LINEAR);
   gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MAG_FILTER,gl.LINEAR);
   gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_S,gl.CLAMP_TO_EDGE);
   gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_T,gl.CLAMP_TO_EDGE);
   const batch={
    index:atlasIndex,zoom:atlasTiles[0].zoom,texture,buffer:createArrayBuffer(vertices.subarray(0,vertexOffset)),
    vertexCount:vertexOffset/8,ready:false
   };
   batches.push(batch);

   // Decode one atlas at a time and one tile at a time to limit peak image memory.
   atlasLoadQueue=atlasLoadQueue.then(()=>new Promise(resolve=>{
    const atlas=document.createElement('canvas');
    atlas.width=atlasSize;atlas.height=atlasSize;
    const context=atlas.getContext('2d');
    let tileIndex=0;
    const loadNextTile=()=>{
     if(tileIndex>=atlasTiles.length){
      gl.bindTexture(gl.TEXTURE_2D,texture);
      gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL,false);
      gl.texImage2D(gl.TEXTURE_2D,0,gl.RGBA,gl.RGBA,gl.UNSIGNED_BYTE,atlas);
      gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,gl.LINEAR);
      gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MAG_FILTER,gl.LINEAR);
      batch.ready=true;
      atlas.width=1;atlas.height=1;
      scheduleDraw();
      resolve();
      return;
     }
     const tile=atlasTiles[tileIndex++];
     const image=new Image();
     const releaseImage=()=>{
      tile.src=null;
      image.onload=null;image.onerror=null;image.src='';
     };
     image.onload=()=>{
      // Some raster sources store 512px retina tiles in MBTiles. Always scale
      // the complete source image into the 256px atlas slot; never crop its corner.
      const sourceWidth=image.naturalWidth||image.width;
      const sourceHeight=image.naturalHeight||image.height;
      context.drawImage(image,0,0,sourceWidth,sourceHeight,
       tile.atlasColumn*tilePixels+1,tile.atlasRow*tilePixels+1,254,254);
      releaseImage();loadNextTile();
     };
     image.onerror=()=>{
      tile.failed=true;releaseImage();loadNextTile();
     };
     image.src=tile.src;
    };
    loadNextTile();
   }));
  }

  atlasLoadQueue.then(()=>{
   if(onReady)onReady();
  });
  return batches;
 }
 let detailTerrainMeshes=buildDetailTerrainMeshes(
  data.detailMap&&data.detailMap.tiles?data.detailMap.tiles:[],
  ()=>{
   loadingElement.classList.add('hidden');
   scheduleDraw();
   requestAnimationFrame(()=>console.log('HAJK_3D_DETAIL_READY'));
  });
 if(data.detailMap)data.detailMap.tiles=[];
 function deleteDetailMeshes(meshes){
  for(const batch of meshes){
   gl.deleteBuffer(batch.buffer);
   gl.deleteTexture(batch.texture);
  }
 }
 // Replaces the detail map when all its atlases are built, and logs the message then. Only the latest call is shown: the atlases of an
 // earlier call that is not done yet are thrown away.
 let detailMapRequest=0;
 window.replaceDetailMapTiles=function(tiles,readyMessage){
  const request=++detailMapRequest;
  let meshes=[];
  meshes=buildDetailTerrainMeshes(tiles,()=>{
   if(request!==detailMapRequest){
    deleteDetailMeshes(meshes);
    return;
   }
   const previousMeshes=detailTerrainMeshes;
   detailTerrainMeshes=meshes;
   deleteDetailMeshes(previousMeshes);
   loadingElement.classList.add('hidden');
   console.log(readyMessage);
   scheduleDraw();
  });
 };
 const terrainMeshBuildMs=performance.now()-jsInitStart-terrainBuildMs;

 function buildRouteBuffers(){
  const totalPoints=data.routeSegments.reduce((total,segment)=>total+segment.coordinates.length/3,0);
  const values=new Float32Array(totalPoints*24);
  const startMarkers=new Float32Array(3);
  const finishMarkers=new Float32Array(3);
  const draws=[];
  let valueOffset=0,vertexOffset=0,startMarkerOffset=0,finishMarkerOffset=0;

  for(const segment of data.routeSegments){
   const points=segment.coordinates;
   const pointCount=points.length/3;
   if(pointCount<2)continue;

   const first=vertexOffset;
   for(let i=0;i<pointCount;i++){
    const current=i*3,previous=Math.max(0,i-1)*3,next=Math.min(pointCount-1,i+1)*3;
    const dx=points[next]-points[previous],dz=points[next+2]-points[previous+2];
    const mercatorY=points[current+2]+data.originY,latitude=Math.atan(Math.sinh(mercatorY/6378137.0));
    const groundDistance=Math.hypot(dx,dz)*Math.max(0.01,Math.cos(latitude));
    const grade=groundDistance>0.01?Math.abs(points[next+1]-points[previous+1])/groundDistance*100.0:0.0;
    const x=points[current],h=points[current+1]+5,z=points[current+2];
    const px=points[previous],ph=points[previous+1]+5,pz=points[previous+2];
    const nx=points[next],nh=points[next+1]+5,nz=points[next+2];
    for(const side of [-1,1]){
     values[valueOffset++]=x;values[valueOffset++]=h;values[valueOffset++]=z;
     values[valueOffset++]=px;values[valueOffset++]=ph;values[valueOffset++]=pz;
     values[valueOffset++]=nx;values[valueOffset++]=nh;values[valueOffset++]=nz;
     values[valueOffset++]=side;
     values[valueOffset++]=grade;values[valueOffset++]=points[current+1];
    }
   }

   draws.push({first,count:pointCount*2});
   vertexOffset+=pointCount*2;
   const firstPoint=0,lastPoint=(pointCount-1)*3;
   // The 2D map shows one start and one finish marker for the displayed GPX line,
   // not markers at every boundary between separate GPX segments.
   if(startMarkerOffset===0){
    startMarkers[0]=points[firstPoint];
    startMarkers[1]=points[firstPoint+1]+5;
    startMarkers[2]=points[firstPoint+2];
    startMarkerOffset=3;
   }
   finishMarkers[0]=points[lastPoint];
   finishMarkers[1]=points[lastPoint+1]+5;
   finishMarkers[2]=points[lastPoint+2];
   finishMarkerOffset=3;
  }

  return {
   lineBuffer:createArrayBuffer(values),
   draws,
   startMarkerBuffer:createArrayBuffer(startMarkers.subarray(0,startMarkerOffset)),
   finishMarkerBuffer:createArrayBuffer(finishMarkers.subarray(0,finishMarkerOffset)),
   markerCount:startMarkerOffset/3
  };
 }
 const route=buildRouteBuffers();
 const routeBufferBuildMs=performance.now()-jsInitStart-terrainBuildMs-terrainMeshBuildMs;

 const iconCellSize=64,iconColumns=4;
 const iconAtlasWidth=iconColumns*iconCellSize;
 const iconAtlasRows=Math.max(1,Math.ceil((data.poiIcons||[]).length/iconColumns));
 const iconAtlasHeight=iconAtlasRows*iconCellSize;
 const poiIconVertices=[];
 for(const poi of (data.pois||[])){
  const index=Math.max(0,Math.min((data.poiIcons||[]).length-1,poi.iconIndex||0));
  const column=index%iconColumns,row=Math.floor(index/iconColumns);
  const u0=column/iconColumns,u1=(column+1)/iconColumns;
  const vTop=1-row/iconAtlasRows,vBottom=1-(row+1)/iconAtlasRows;
  const px=poi.x,py=poi.h+12,pz=poi.z,size=20;
  const vertex=(cx,cy,u,v)=>poiIconVertices.push(px,py,pz,cx,cy,u,v);
  vertex(-size,-size,u0,vBottom);vertex(-size,size,u0,vTop);vertex(size,-size,u1,vBottom);
  vertex(size,-size,u1,vBottom);vertex(-size,size,u0,vTop);vertex(size,size,u1,vTop);
 }
 const poiIconBuffer=createArrayBuffer(new Float32Array(poiIconVertices));
 let poiIconTexture=null;
 if((data.poiIcons||[]).length){
  const iconImages=(data.poiIcons||[]).map(source=>new Promise(resolve=>{
   const image=new Image();image.onload=()=>resolve(image);image.onerror=()=>resolve(null);image.src=source;
  }));
  Promise.all(iconImages).then(images=>{
   const atlas=document.createElement('canvas');atlas.width=iconAtlasWidth;atlas.height=iconAtlasHeight;
   const context=atlas.getContext('2d');
   images.forEach((image,index)=>{
    if(!image)return;
    const x=(index%iconColumns)*iconCellSize,y=Math.floor(index/iconColumns)*iconCellSize;
    context.drawImage(image,x+4,y+4,iconCellSize-8,iconCellSize-8);
   });
   poiIconTexture=gl.createTexture();gl.bindTexture(gl.TEXTURE_2D,poiIconTexture);
   gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL,false);gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL,true);
   gl.texImage2D(gl.TEXTURE_2D,0,gl.RGBA,gl.RGBA,gl.UNSIGNED_BYTE,atlas);
   gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL,false);
   gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,gl.LINEAR);gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MAG_FILTER,gl.LINEAR);
   gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_S,gl.CLAMP_TO_EDGE);gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_T,gl.CLAMP_TO_EDGE);
   scheduleDraw();
  });
 }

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
 const overlayBuildMs=performance.now()-jsInitStart-terrainBuildMs-terrainMeshBuildMs-routeBufferBuildMs;

 function draw(){
  framePending=false;
  const w=canvas.width,h=canvas.height;
  if(!w||!h)return;
  gl.viewport(0,0,w,h);
  gl.clearColor(0.86,0.91,0.94,1);
  gl.clear(gl.COLOR_BUFFER_BIT|gl.DEPTH_BUFFER_BIT);
  viewScale=Math.min(w,h*0.95)/extent*0.92;
  gl.enable(gl.DEPTH_TEST);gl.depthFunc(gl.LEQUAL);gl.depthMask(true);

  gl.useProgram(detailProgram.program);setCamera(detailProgram);
  const da=detailProgram.attributes,du=detailProgram.uniforms;
  const stride=8*4;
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

  if(poiIconTexture&&(data.pois||[]).length){
   gl.depthMask(false);gl.enable(gl.BLEND);gl.blendFunc(gl.SRC_ALPHA,gl.ONE_MINUS_SRC_ALPHA);
   gl.useProgram(labelProgram.program);setCamera(labelProgram);
   const ia=labelProgram.attributes,iu=labelProgram.uniforms,stride=7*4;
   bindAttribute(poiIconBuffer,ia.aPosition,3,stride,0);
   bindAttribute(poiIconBuffer,ia.aCorner,2,stride,3*4);
   bindAttribute(poiIconBuffer,ia.aUv,2,stride,5*4);
   gl.activeTexture(gl.TEXTURE0);gl.bindTexture(gl.TEXTURE_2D,poiIconTexture);
   gl.uniform1i(iu.uLabelAtlas,0);gl.drawArrays(gl.TRIANGLES,0,(data.pois||[]).length*6);
   gl.disable(gl.BLEND);gl.depthMask(true);
  }

  // Keep terrain depth testing enabled so mountains occlude the GPX line.
  // Do not write route depth: the route is an overlay and must not affect later geometry.
  gl.enable(gl.DEPTH_TEST);gl.depthFunc(gl.LEQUAL);gl.depthMask(false);
  if(route.draws.length){
   gl.useProgram(routeProgram.program);setCamera(routeProgram);
   const ra=routeProgram.attributes,ru=routeProgram.uniforms;
   const stride=12*4;
   bindAttribute(route.lineBuffer,ra.aPosition,3,stride,0);
   bindAttribute(route.lineBuffer,ra.aPrevious,3,stride,3*4);
   bindAttribute(route.lineBuffer,ra.aNext,3,stride,6*4);
   bindAttribute(route.lineBuffer,ra.aSide,1,stride,9*4);
   bindAttribute(route.lineBuffer,ra.aGrade,1,stride,10*4);
   bindAttribute(route.lineBuffer,ra.aElevation,1,stride,11*4);
   gl.uniform1f(ru.uLineWidthPx,3.5);
   gl.uniform1f(ru.uColorMode,routeColorMode==='gradient'?0:1);
   for(const segment of route.draws)gl.drawArrays(gl.TRIANGLE_STRIP,segment.first,segment.count);
  }
  if(route.markerCount){
   gl.useProgram(markerProgram.program);setCamera(markerProgram);
   const ma=markerProgram.attributes,mu=markerProgram.uniforms;
   gl.uniform1f(mu.uPointSize,28);
   gl.uniform4f(mu.uFillColor,0.12,0.72,0.24,1);
   gl.uniform4f(mu.uOutlineColor,0.04,0.24,0.08,1);
   bindAttribute(route.startMarkerBuffer,ma.aPosition,3,0,0);
   gl.drawArrays(gl.POINTS,0,route.markerCount);
   gl.uniform4f(mu.uFillColor,0.92,0.12,0.12,1);
   gl.uniform4f(mu.uOutlineColor,0.35,0.02,0.02,1);
   bindAttribute(route.finishMarkerBuffer,ma.aPosition,3,0,0);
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
  updateGpsMarker();
 }
 // The GPS position is the dog icon, an element over the scene so that it is also there when the position is outside the terrain. It is
 // placed with the same projection as projectPoint(). On the terrain it is 5 m above it, as the icon would be hidden in it otherwise.
 // Off the terrain the altitude of the GPS is used, and the marker is not shown if there is none.
 const gpsMarker=document.getElementById('gps-marker');
 const gpsMarkerHeightAboveTerrain=5;
 let gpsPosition=data.gpsPosition||null;
 if(data.gpsIcon)gpsMarker.src=data.gpsIcon;
 window.updateGpsPosition=function(position){
  gpsPosition=position;
  scheduleDraw();
 };
 function updateGpsMarker(){
  if(!gpsPosition||!data.gpsIcon){
   gpsMarker.style.display='none';
   return;
  }
  const x=gpsPosition.longitude/360*worldSize-data.originX;
  const z=Math.log(Math.tan(Math.PI/4+gpsPosition.latitude*Math.PI/360))*worldSize/(2*Math.PI)-data.originY;
  const terrainPoint=sampleTerrainVertex(x,z);
  const elevation=terrainPoint?terrainPoint[0]+gpsMarkerHeightAboveTerrain:gpsPosition.altitude;
  if(!Number.isFinite(elevation)){
   gpsMarker.style.display='none';
   return;
  }
  const c=Math.cos(yaw),s=Math.sin(yaw);
  const xx=x*c-z*s,zz=x*s+z*c;
  const v=(elevation-baseHeight)*verticalScale*terrainExaggeration;
  const sy=v*Math.cos(pitch)+zz*Math.sin(pitch);
  const w=canvas.width,h=canvas.height;
  const xNdc=xx*viewScale*zoom*2/w+2*panX/w;
  const yNdc=sy*viewScale*zoom*2/h-2*panY/h;
  gpsMarker.style.left=((xNdc+1)/2*canvas.clientWidth)+'px';
  gpsMarker.style.top=((1-yNdc)/2*canvas.clientHeight)+'px';
  gpsMarker.style.display='block';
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
   if(lastPinch>0)zoom=Math.max(MIN_ZOOM,Math.min(MAX_ZOOM,zoom*distance/lastPinch));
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
 
 resize();
 requestAnimationFrame(()=>{scheduleDraw();});
}
</script>
</body>
</html>
""";
    }
}
