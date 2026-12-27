using Android.Content;
using Android.OS;
using Android.Views;
using Android.Widget;
using hajk.Data;
using hajk.GPX;
using hajk.Models;
using hajk.Progressbar;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Manipulations;
using Mapsui.Nts;
using Mapsui.Projections;
using Mapsui.Tiling.Layers;
using Mapsui.UI.Android;
using OxyPlot.Annotations;
using SharpGPX;
using SharpGPX.GPX1_1;
using System.Globalization;

namespace hajk.Fragments
{
    /// <summary>Edits the name and line colour of a saved route or track, with its full interactive map.</summary>
    public class Fragment_route_editor : AndroidX.Fragment.App.Fragment
    {
        private const string RouteIdArgument = "route_id";
        private const string PreviewLayerName = "route-editor-preview";
        private const string SelectionLayerName = "route-editor-selection";

        //Cancelled when the view is destroyed, so that work that is still running leaves the view and the map alone
        private CancellationTokenSource? _viewLifetime;
        private GPXDataRouteTrack? _routeTrack;
        private GpxClass? _gpx;
        private Mapsui.Map? _map;
        private float _northRotation;
        private IReadOnlyList<hajk.GPX.Helpers.ElevationProfilePoint> _profilePoints = Array.Empty<hajk.GPX.Helpers.ElevationProfilePoint>();
        private LineAnnotation? _selectionLine;
        private OxyPlot.PlotModel? _elevationPlotModel;
        private MemoryLayer? _selectionLayer;
        private MapControl? _editorMapControl;

        public static Fragment_route_editor Create(int routeId)
        {
            var fragment = new Fragment_route_editor();
            var arguments = new Bundle();
            arguments.PutInt(RouteIdArgument, routeId);
            fragment.Arguments = arguments;
            return fragment;
        }

        public override Android.Views.View? OnCreateView(LayoutInflater? inflater, ViewGroup? container, Bundle? savedInstanceState)
        {
            Android.Views.View? view = inflater?.Inflate(Resource.Layout.fragment_route_editor, container, false);
            if (view != null)
            {
                _viewLifetime = new CancellationTokenSource();

                // Load database content after returning the view; never block Android's UI thread.
                _ = InitializeEditorAsync(view, _viewLifetime.Token);
            }

            return view;
        }

        private async Task InitializeEditorAsync(Android.Views.View view, CancellationToken viewDestroyed)
        {
            try
            {
                Context? context = view.Context;
                if (context == null)
                {
                    return;
                }

                int routeId = Arguments?.GetInt(RouteIdArgument) ?? 0;
                GPXDataRouteTrack? routeTrack = await RouteDatabase.GetRouteTrackAsync(routeId);
                if (viewDestroyed.IsCancellationRequested)
                {
                    return;
                }

                if (routeTrack?.GPX == null)
                {
                    Utils.Misc.ShowToast(context.GetString(Resource.String.route_track_load_failed));
                    ClosePage();
                    return;
                }

                GpxClass gpx = await Task.Run(() => GpxClass.FromXml(routeTrack.GPX));
                if (viewDestroyed.IsCancellationRequested)
                {
                    return;
                }

                _routeTrack = routeTrack;
                _gpx = gpx;

                EditText? name = view.FindViewById<EditText>(Resource.Id.editRouteName);
                Spinner? color = view.FindViewById<Spinner>(Resource.Id.spinnerRouteColor);
                if (name == null || color == null)
                {
                    Serilog.Log.Error("Fragment_route_editor - The editor layout is missing required fields");
                    return;
                }

                name.Text = routeTrack.Name;
                SetupColorSpinner(context, color, routeTrack);
                ShowSummary(context, view, routeTrack);

                await SetupElevationPlotAsync(view, gpx, viewDestroyed);
                if (viewDestroyed.IsCancellationRequested)
                {
                    return;
                }

                SetupMap(view, RouteTrackColors.Values[color.SelectedItemPosition]);
                if (_profilePoints.Count > 0)
                {
                    SetSelectedDistance(_profilePoints[0].DistanceKm);
                }

                color.ItemSelected += (_, args) =>
                {
                    if (args.Position >= 0 && args.Position < RouteTrackColors.Values.Length)
                    {
                        SetupRouteLayer(RouteTrackColors.Values[args.Position]);
                    }
                };

                SetupButtons(view, name, color, viewDestroyed);
                _ = UpdateTileStatusAsync(view, viewDestroyed);
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Fragment_route_editor - InitializeEditorAsync()");
            }
        }

        private static void SetupColorSpinner(Context context, Spinner color, GPXDataRouteTrack routeTrack)
        {
            //The names are in the same order as RouteTrackColors.Values
            string[] names = context.Resources?.GetStringArray(Resource.Array.route_track_colour_names) ?? RouteTrackColors.Values;
            var adapter = new ArrayAdapter<string>(context, Android.Resource.Layout.SimpleSpinnerItem, names);
            adapter.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
            color.Adapter = adapter;

            string defaultColor = RouteTrackColors.DefaultFor(routeTrack.GPXType);
            int selected = Array.IndexOf(RouteTrackColors.Values, routeTrack.LineColor ?? defaultColor);
            color.SetSelection(selected >= 0 ? selected : Array.IndexOf(RouteTrackColors.Values, defaultColor));
        }

        private static void ShowSummary(Context context, Android.Views.View view, GPXDataRouteTrack routeTrack)
        {
            SetHtml(view, Resource.Id.editRouteDistance, string.Format(context.GetString(Resource.String.route_track_summary), routeTrack.Distance.ToString("N1"), routeTrack.Ascent, routeTrack.Descent));
            SetHtml(view, Resource.Id.editRouteTravelTime, string.Format(context.GetString(Resource.String.naismith_summary), FormatNaismithTime(context, routeTrack.NaismithTravelTime)));
            SetHtml(view, Resource.Id.editRouteDifficulty, string.Format(context.GetString(Resource.String.shenandoah_summary), ShenandoahsHikingDifficulty.CalculateRating(routeTrack.ShenandoahsScale)));
        }

        private static void SetHtml(Android.Views.View view, int textViewId, string html)
        {
            TextView? textView = view.FindViewById<TextView>(textViewId);
            if (textView != null)
            {
                textView.TextFormatted = Android.Text.Html.FromHtml(html, Android.Text.FromHtmlOptions.ModeLegacy);
            }
        }

        private async Task SetupElevationPlotAsync(Android.Views.View view, GpxClass gpx, CancellationToken viewDestroyed)
        {
            var elevationPlot = view.FindViewById<OxyPlot.Xamarin.Android.PlotView>(Resource.Id.editRouteElevationPlot);
            if (elevationPlot == null)
            {
                return;
            }

            var (model, profilePoints) = await Task.Run(() =>
            {
                OxyPlot.PlotModel? plotModel = hajk.GPX.Helpers.CreatePlotModel(gpx, out IReadOnlyList<hajk.GPX.Helpers.ElevationProfilePoint> points);
                return (plotModel, points);
            });

            if (viewDestroyed.IsCancellationRequested)
            {
                return;
            }

            _profilePoints = profilePoints;
            if (model == null)
            {
                elevationPlot.Visibility = ViewStates.Gone;
                return;
            }

            _elevationPlotModel = model;
            _selectionLine = new LineAnnotation
            {
                Type = LineAnnotationType.Vertical,
                X = profilePoints.Count > 0 ? profilePoints[0].DistanceKm : 0,
                Color = OxyPlot.OxyColor.FromArgb(255, 220, 40, 40),
                StrokeThickness = 2,
                LineStyle = OxyPlot.LineStyle.Solid,
            };
            model.Annotations.Add(_selectionLine);
            elevationPlot.Model = model;
            elevationPlot.Controller = new ElevationPlotController(
                elevationPlot,
                touchX => SelectFromElevationPlot(elevationPlot, touchX));
        }

        private void SetupButtons(Android.Views.View view, EditText name, Spinner color, CancellationToken viewDestroyed)
        {
            var cancelButton = view.FindViewById<Android.Widget.Button>(Resource.Id.buttonCancelRouteEdit);
            var saveButton = view.FindViewById<Android.Widget.Button>(Resource.Id.buttonSaveRouteEdit);
            var downloadButton = view.FindViewById<Android.Widget.Button>(Resource.Id.buttonDownloadRouteTiles);

            if (cancelButton != null)
            {
                cancelButton.Click += (_, _) => ClosePage();
            }

            if (saveButton != null)
            {
                saveButton.Click += async (_, _) =>
                {
                    //A second tap must not save again, and then leave the list as well
                    saveButton.Enabled = false;
                    try
                    {
                        await SaveAsync(name.Text, RouteTrackColors.Values[color.SelectedItemPosition]);
                        if (!viewDestroyed.IsCancellationRequested)
                        {
                            ClosePage();
                        }
                    }
                    catch (Exception ex)
                    {
                        Serilog.Log.Write(ex.LogLevel(), ex, "Fragment_route_editor - Save");
                        Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.route_track_save_failed));
                        saveButton.Enabled = true;
                    }
                };
            }

            if (downloadButton != null)
            {
                downloadButton.Click += async (_, _) =>
                {
                    downloadButton.Enabled = false;
                    await DownloadMissingTilesAsync(view, viewDestroyed);
                    downloadButton.Enabled = true;
                };
            }
        }

        private async Task SaveAsync(string? requestedName, string lineColor)
        {
            GPXDataRouteTrack opened = _routeTrack ?? throw new InvalidOperationException("No route or track is open");
            GpxClass gpx = _gpx ?? throw new InvalidOperationException("No GPX is loaded");

            string? thumbnail = await DisplayMapItems.CreateThumbnailAsync(opened.GPXType, gpx, lineColor);

            //Read the record again: a map or elevation download may have updated it since the editor was opened
            GPXDataRouteTrack record = await RouteDatabase.GetRouteTrackAsync(opened.Id)
                ?? throw new InvalidOperationException($"Route or track {opened.Id} no longer exists");

            //An empty name keeps the name there was
            string? newName = requestedName?.Trim();
            if (!string.IsNullOrEmpty(newName))
            {
                record.Name = newName;
            }

            record.LineColor = lineColor;
            if (record.GPX != null)
            {
                //So that an export has the name and the colour too
                record.GPX = GarminGpx.ApplyNameAndLineColor(record.GPX, record.GPXType, record.Name, lineColor);
            }

            if (thumbnail != null)
            {
                record.ImageBase64String = thumbnail;
            }

            await RouteDatabase.SaveRouteTrackAsync(record);
            DisplayMapItems.RefreshRouteTrackOnMap(record);
            Fragment_gpx.mAdapter?.UpdateItems(record.GPXType);
        }

        private void ClosePage()
        {
            //Popping after the state has been saved throws
            if (IsAdded && ParentFragmentManager is { IsStateSaved: false } manager)
            {
                manager.PopBackStack();
            }
        }

        private static string FormatNaismithTime(Context context, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return context.GetString(Resource.String.NA);
            }

            //Stored as hours:minutes, where the hours can be more than 23, which TimeSpan can not parse
            string[] parts = value.Split(':');
            if (parts.Length != 2
                || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int hours)
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int minutes))
            {
                return value;
            }

            return hours > 0
                ? string.Format(context.GetString(Resource.String.duration_hours_minutes), hours, minutes)
                : string.Format(context.GetString(Resource.String.duration_minutes), minutes);
        }

        private void SetupMap(Android.Views.View view, string color)
        {
            MapControl? control = view.FindViewById<MapControl>(Resource.Id.editRouteMap);
            if (control == null || _gpx == null)
            {
                return;
            }

            _map?.Dispose();
            _map = new Mapsui.Map { CRS = "EPSG:3857" };
            _map.Navigator.UnSnapRotation = 0;
            _map.Navigator.ReSnapRotation = 0;
            _map.Navigator.RotationLock = Preferences.Get("MapLockNorth", Fragment_Preferences.DisableMapRotate_b);
            // Match the main map: keep normal map widgets but disable the performance diagnostics.
            Mapsui.Widgets.InfoWidgets.PerformanceWidget? performanceWidget = _map.Widgets.OfType<Mapsui.Widgets.InfoWidgets.PerformanceWidget>().FirstOrDefault();
            if (performanceWidget != null)
            {
                performanceWidget.Performance.IsActive = Mapsui.Widgets.ActiveMode.No;
            }

            SetupNorthIndicator(view, _map);
            Fragment_map.SetMainMapControlsVisible(false);

            TileLayer? visibleTileLayer = Fragment_map.Map.Layers.FindLayer(Fragment_Preferences.TileLayerName).OfType<TileLayer>().FirstOrDefault();
            if (visibleTileLayer != null)
            {
                _map.Layers.Add(new TileLayer(visibleTileLayer.TileSource));
            }

            SetupRouteLayer(color);
            control.Map = _map;
            _editorMapControl = control;
            control.Info += OnEditorMapInfo;

            //The map is inside a ScrollView. Keep vertical drags on the map so Mapsui can pan it.
            control.Touch += (_, args) =>
            {
                MotionEventActions action = args.Event?.Action ?? MotionEventActions.Cancel;
                control.Parent?.RequestDisallowInterceptTouchEvent(action is MotionEventActions.Down or MotionEventActions.Move);
            };

            boundsType? bounds = _gpx.GetBounds();
            if (bounds != null)
            {
                var (minX, minY) = SphericalMercator.FromLonLat((double)bounds.minlon, (double)bounds.minlat);
                var (maxX, maxY) = SphericalMercator.FromLonLat((double)bounds.maxlon, (double)bounds.maxlat);
                control.Post(() => _map?.Navigator.ZoomToBox(new MRect(minX, minY, maxX, maxY), MBoxFit.Fit));
            }
        }

        private void OnEditorMapInfo(object? sender, MapInfoEventArgs args)
        {
            if (args.GestureType != GestureType.SingleTap || _profilePoints.Count == 0)
            {
                return;
            }

            (double longitude, double latitude) = SphericalMercator.ToLonLat(args.WorldPosition.X, args.WorldPosition.Y);
            var handler = new GPXUtils.PositionHandler();
            var tapped = new GPXUtils.Position(latitude, longitude, 0, false, null);
            var nearest = _profilePoints.MinBy(point => handler.CalculateDistance(tapped,
                new GPXUtils.Position(point.Latitude, point.Longitude, 0, false, null), GPXUtils.DistanceType.Meters));
            SetSelectedDistance(nearest.DistanceKm);
        }

        private void SelectFromElevationPlot(OxyPlot.Xamarin.Android.PlotView plotView, float touchX)
        {
            if (plotView.Model == null || _profilePoints.Count == 0)
            {
                return;
            }

            OxyPlot.Axes.Axis? distanceAxis = plotView.Model.Axes.FirstOrDefault(axis => axis.Position == OxyPlot.Axes.AxisPosition.Bottom);
            OxyPlot.OxyRect area = plotView.Model.PlotArea;
            if (distanceAxis == null || area.Width <= 0 || touchX < area.Left || touchX > area.Right)
            {
                return;
            }

            double distanceKm = distanceAxis.InverseTransform(touchX);
            SetSelectedDistance(distanceKm);
        }

        private sealed class ElevationPlotController : OxyPlot.PlotController
        {
            private readonly OxyPlot.Xamarin.Android.PlotView _plotView;
            private readonly Action<float> _onTouch;

            public ElevationPlotController(
                OxyPlot.Xamarin.Android.PlotView plotView,
                Action<float> onTouch)
            {
                _plotView = plotView;
                _onTouch = onTouch;
            }

            public override bool HandleTouchStarted(OxyPlot.IView view, OxyPlot.OxyTouchEventArgs args)
            {
                _plotView.Parent?.RequestDisallowInterceptTouchEvent(true);
                _onTouch((float)args.Position.X);
                return true;
            }

            public override bool HandleTouchDelta(OxyPlot.IView view, OxyPlot.OxyTouchEventArgs args)
            {
                _onTouch((float)args.Position.X);
                return true;
            }

            public override bool HandleTouchCompleted(OxyPlot.IView view, OxyPlot.OxyTouchEventArgs args)
            {
                _plotView.Parent?.RequestDisallowInterceptTouchEvent(false);
                return true;
            }
        }

        private void SetSelectedDistance(double distanceKm)
        {
            if (_profilePoints.Count == 0)
            {
                return;
            }

            double selectedDistanceKm = Math.Clamp(distanceKm, _profilePoints[0].DistanceKm, _profilePoints[^1].DistanceKm);
            var selected = _profilePoints.MinBy(point => Math.Abs(point.DistanceKm - selectedDistanceKm));

            if (_selectionLine != null && _elevationPlotModel != null)
            {
                _selectionLine.X = selectedDistanceKm;
                _elevationPlotModel.InvalidatePlot(false);
            }

            if (_map == null)
            {
                return;
            }

            var (x, y) = SphericalMercator.FromLonLat(selected.Longitude, selected.Latitude);
            var feature = new PointFeature(new MPoint(x, y));
            feature.Styles.Add(new Mapsui.Styles.ImageStyle
            {
                Image = "embedded://hajk.Images.Dog.png",
                SymbolScale = 1.0f,
                RotateWithMap = false,
                Offset = new Mapsui.Styles.Offset(0, 0),
                MinVisible = 0.0f,
            });
            if (_selectionLayer == null)
            {
                _selectionLayer = new MemoryLayer { Name = SelectionLayerName, Enabled = true, Style = null };
                _map.Layers.Add(_selectionLayer);
            }
            _selectionLayer.Features = new List<IFeature> { feature };
            _selectionLayer.DataHasChanged();
        }

        private void SetupNorthIndicator(Android.Views.View view, Mapsui.Map map)
        {
            Android.Widget.ImageView? indicator = view.FindViewById<Android.Widget.ImageView>(Resource.Id.editRouteMapNorth);
            if (indicator == null)
            {
                return;
            }

            _northRotation = (float)map.Navigator.Viewport.Rotation;
            indicator.Rotation = _northRotation;
            indicator.Click += (_, _) =>
            {
                double north = Math.Round(map.Navigator.Viewport.Rotation / 360) * 360;
                map.Navigator.RotateTo(north, 300, Mapsui.Animations.Easing.CubicOut);
            };
            map.Navigator.ViewportChanged += (_, args) =>
            {
                float rotation = (float)args.Viewport.Rotation;
                if (rotation == _northRotation)
                {
                    return;
                }

                _northRotation = rotation;
                indicator.Post(() => indicator.Rotation = rotation);
            };
        }

        private void SetupRouteLayer(string color)
        {
            if (_map == null || _routeTrack == null)
            {
                return;
            }

            foreach (var oldLayer in _map.Layers.Where(layer => layer.Name == PreviewLayerName).ToList())
            {
                _map.Layers.Remove(oldLayer);
            }

            MemoryLayer? layer = DisplayMapItems.CreateEditorLayer(_routeTrack, color);
            if (layer != null)
            {
                layer.Name = PreviewLayerName;
                layer.Enabled = true;
                _map.Layers.Add(layer);
            }
        }

        private async Task UpdateTileStatusAsync(Android.Views.View view, CancellationToken viewDestroyed)
        {
            try
            {
                Context? context = view.Context;
                GpxClass? gpx = _gpx;
                GPXDataRouteTrack? routeTrack = _routeTrack;
                if (context == null || gpx == null || routeTrack == null)
                {
                    return;
                }

                var mapStatus = await Task.Run(() => DownloadRasterImageMap.GetTileStatus(gpx, routeTrack.Id));
                var satelliteStatus = await Task.Run(() => DownloadRasterImageMap.GetSatelliteTileStatus(gpx, routeTrack.Id));
                var elevationStatus = await Task.Run(() => Elevation.GetTileStatus(gpx));
                if (viewDestroyed.IsCancellationRequested)
                {
                    return;
                }

                SetHtml(view, Resource.Id.editRouteMapTiles,
                    string.Format(context.GetString(Resource.String.route_editor_map_tiles_progress), mapStatus.Total - mapStatus.Missing, mapStatus.Total));
                SetHtml(view, Resource.Id.editRouteSatelliteTiles,
                    string.Format(context.GetString(Resource.String.route_editor_satellite_tiles_progress), satelliteStatus.Total - satelliteStatus.Missing, satelliteStatus.Total));
                SetHtml(view, Resource.Id.editRouteElevationTiles,
                    string.Format(context.GetString(Resource.String.route_editor_elevation_tiles_progress), elevationStatus.Total - elevationStatus.Missing, elevationStatus.Total));
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Fragment_route_editor - UpdateTileStatusAsync()");
            }
        }

        private async Task DownloadMissingTilesAsync(Android.Views.View view, CancellationToken viewDestroyed)
        {
            if (_gpx == null || _routeTrack == null)
            {
                return;
            }

            try
            {
                GpxClass gpx = _gpx;
                boundsType? bounds = gpx.GetBounds();
                if (bounds == null)
                {
                    Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.route_track_bounds_missing));
                    return;
                }

                TileCache.ReportSkippedMapTiles();

                bool elevationDownloaded;
                bool tilesDownloaded;
                using (OfflineMapProgress progress = await OfflineMapProgress.ShowAsync(DownloadStep.Elevation, DownloadStep.Navigation, DownloadStep.Satellite))
                {
                    progress.StartItem(_routeTrack.Name);
                    Task<bool> elevationDownload = Elevation.DownloadElevationData(gpx, progress);
                    Task<bool> mapDownload = DownloadRasterImageMap.DownloadOfflineMapAsync(bounds, gpx, _routeTrack.Id, progress);
                    await Task.WhenAll(elevationDownload, mapDownload);
                    elevationDownloaded = await elevationDownload;
                    tilesDownloaded = await mapDownload;

                    if (progress.IsCancelled)
                    {
                        return;
                    }
                }

                if (!viewDestroyed.IsCancellationRequested)
                {
                    if (_map != null)
                    {
                        await _map.RefreshDataAsync();
                    }

                    await UpdateTileStatusAsync(view, viewDestroyed);
                }

                bool complete = tilesDownloaded && elevationDownloaded;
                Utils.Misc.ShowToast(
                    Platform.AppContext.GetString(complete ? Resource.String.tiles_up_to_date : Resource.String.tile_download_failed),
                    complete ? ToastLength.Short : ToastLength.Long);
            }
            catch (Exception ex)
            {
                Serilog.Log.Write(ex.LogLevel(), ex, "Fragment_route_editor - DownloadMissingTilesAsync()");
                Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.tile_download_failed));
            }
        }

        public override void OnDestroyView()
        {
            _viewLifetime?.Cancel();
            _viewLifetime?.Dispose();
            _viewLifetime = null;

            if (_editorMapControl != null)
            {
                _editorMapControl.Info -= OnEditorMapInfo;
                _editorMapControl = null;
            }
            _selectionLayer = null;
            _selectionLine = null;
            _elevationPlotModel = null;
            _profilePoints = Array.Empty<hajk.GPX.Helpers.ElevationProfilePoint>();
            _map?.Dispose();
            _map = null;
            Fragment_map.SetMainMapControlsVisible(true);
            base.OnDestroyView();
        }
    }
}
