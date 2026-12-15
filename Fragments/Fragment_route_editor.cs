using Android.OS;
using Android.Views;
using Android.Widget;
using hajk.Data;
using hajk.GPX;
using hajk.Models;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Manipulations;
using Mapsui.Nts;
using Mapsui.Projections;
using Mapsui.Tiling.Layers;
using Mapsui.UI.Android;
using SharpGPX;
using SharpGPX.GPX1_1;
using OxyPlot.Series;

namespace hajk.Fragments
{
    /// <summary>Edits the name and line colour of a saved route or track, with its full interactive map.</summary>
    public class Fragment_route_editor : AndroidX.Fragment.App.Fragment
    {
        private const string RouteIdArgument = "route_id";

        private static string GetColorName(string value)
        {
            return string.Concat(value.Select((character, index) =>
                index > 0 && char.IsUpper(character)
                    ? $" {char.ToLowerInvariant(character)}"
                    : character.ToString()));
        }

        private GPXDataRouteTrack? _routeTrack;
        private GpxClass? _gpx;
        private Mapsui.Map? _map;
        private float _northRotation;
        private IReadOnlyList<hajk.GPX.Helpers.ElevationProfilePoint> _profilePoints = Array.Empty<hajk.GPX.Helpers.ElevationProfilePoint>();
        private LineSeries? _selectionLine;
        private OxyPlot.Annotations.ImageAnnotation? _selectionImage;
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
                // Load database content after returning the view; never block Android's UI thread.
                _ = InitializeEditorAsync(view);
            }

            return view;
        }

        private async Task InitializeEditorAsync(Android.Views.View view)
        {
            try
            {
                Android.Content.Context? context = view.Context;
                if (context == null)
                {
                    return;
                }

                int routeId = Arguments?.GetInt(RouteIdArgument) ?? 0;
                _routeTrack = await RouteDatabase.GetRouteTrackAsync(routeId);
                if (_routeTrack?.GPX == null)
                {
                    Toast.MakeText(view.Context, view.Context.GetString(Resource.String.route_track_load_failed), ToastLength.Long)?.Show();
                    ParentFragmentManager?.PopBackStack();
                    return;
                }

                _gpx = await Task.Run(() => GpxClass.FromXml(_routeTrack.GPX));

                EditText? name = view.FindViewById<EditText>(Resource.Id.editRouteName);
                Spinner? color = view.FindViewById<Spinner>(Resource.Id.spinnerRouteColor);
                TextView? distance = view.FindViewById<TextView>(Resource.Id.editRouteDistance);
                TextView? ascentDescent = view.FindViewById<TextView>(Resource.Id.editRouteAscentDescent);
                TextView? travelTime = view.FindViewById<TextView>(Resource.Id.editRouteTravelTime);
                TextView? difficulty = view.FindViewById<TextView>(Resource.Id.editRouteDifficulty);

                if (name == null || color == null)
                {
                    Serilog.Log.Error("Fragment_route_editor - The editor layout is missing required fields");
                    return;
                }

                name.Text = _routeTrack.Name;
                var adapter = new ArrayAdapter<string>(context, Android.Resource.Layout.SimpleSpinnerItem, RouteTrackColors.Values.Select(GetColorName).ToArray());
                adapter.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
                color.Adapter = adapter;

                string defaultColor = _routeTrack.LineColor ?? (_routeTrack.GPXType == GPXType.Route ? "Blue" : "Red");
                int selectedColor = Array.IndexOf(RouteTrackColors.Values, defaultColor);
                color.SetSelection(selectedColor >= 0 ? selectedColor : (_routeTrack.GPXType == GPXType.Route ? 0 : 1));

                distance!.TextFormatted = Android.Text.Html.FromHtml(string.Format(view.Context.GetString(Resource.String.route_track_summary), _routeTrack.Distance.ToString("N1"), _routeTrack.Ascent, _routeTrack.Descent), Android.Text.FromHtmlOptions.ModeLegacy);
                ascentDescent!.Visibility = ViewStates.Gone;
                string naismithTime = FormatNaismithTime(_routeTrack.NaismithTravelTime);
                travelTime!.TextFormatted = Android.Text.Html.FromHtml(string.Format(view.Context.GetString(Resource.String.naismith_summary), naismithTime), Android.Text.FromHtmlOptions.ModeLegacy);
                difficulty!.TextFormatted = Android.Text.Html.FromHtml(string.Format(view.Context.GetString(Resource.String.shenandoah_summary), ShenandoahsHikingDifficulty.CalculateRating(_routeTrack.ShenandoahsScale)), Android.Text.FromHtmlOptions.ModeLegacy);

                var elevationPlot = view.FindViewById<OxyPlot.Xamarin.Android.PlotView>(Resource.Id.editRouteElevationPlot);
                if (elevationPlot != null)
                {
                    OxyPlot.PlotModel? elevationModel = await Task.Run(() => hajk.GPX.Helpers.CreatePlotModel(_gpx, out _profilePoints));
                    if (elevationModel != null)
                    {
                        _elevationPlotModel = elevationModel;
                        using (Stream? dogStream = typeof(Fragment_route_editor).Assembly.GetManifestResourceStream("hajk.Images.Dog.png"))
                        {
                            if (dogStream != null)
                            {
                                _selectionImage = new OxyPlot.Annotations.ImageAnnotation
                                {
                                    ImageSource = new OxyPlot.OxyImage(dogStream),
                                    X = new OxyPlot.PlotLength(0, OxyPlot.PlotLengthUnit.Data),
                                    Y = new OxyPlot.PlotLength(0, OxyPlot.PlotLengthUnit.Data),
                                    Width = new OxyPlot.PlotLength(28, OxyPlot.PlotLengthUnit.ScreenUnits),
                                    Height = new OxyPlot.PlotLength(28, OxyPlot.PlotLengthUnit.ScreenUnits),
                                    HorizontalAlignment = OxyPlot.HorizontalAlignment.Center,
                                    VerticalAlignment = OxyPlot.VerticalAlignment.Middle,
                                    Interpolate = true,
                                };
                                elevationModel.Annotations.Add(_selectionImage);
                            }
                            else
                            {
                                Serilog.Log.Error("Fragment_route_editor - Embedded dog image was not found");
                            }
                        }
                        _selectionLine = new LineSeries
                        {
                            Color = OxyPlot.OxyColor.FromArgb(255, 220, 40, 40),
                            StrokeThickness = 2,
                            LineStyle = OxyPlot.LineStyle.Solid,
                        };
                        elevationModel.Series.Add(_selectionLine);
                        elevationPlot.Model = elevationModel;
                        elevationPlot.Controller = new ElevationPlotController(
                            elevationPlot,
                            touchX => SelectFromElevationPlot(elevationPlot, touchX));
                    }
                    else
                    {
                        elevationPlot.Visibility = ViewStates.Gone;
                    }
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

                view.FindViewById<Android.Widget.Button>(Resource.Id.buttonCancelRouteEdit)!.Click += (_, _) => ParentFragmentManager?.PopBackStack();
                view.FindViewById<Android.Widget.Button>(Resource.Id.buttonSaveRouteEdit)!.Click += async (_, _) =>
                {
                    try
                    {
                        _routeTrack.Name = name.Text?.Trim();
                        _routeTrack.LineColor = RouteTrackColors.Values[color.SelectedItemPosition];
                        string? thumbnail = await DisplayMapItems.CreateThumbnailAsync(_routeTrack.GPXType, _gpx, _routeTrack.LineColor);
                        if (thumbnail != null)
                        {
                            _routeTrack.ImageBase64String = thumbnail;
                        }
                        await RouteDatabase.SaveRouteTrackAsync(_routeTrack);
                        DisplayMapItems.RefreshRouteTrackOnMap(_routeTrack);
                        Fragment_gpx.mAdapter?.UpdateItems(_routeTrack.GPXType);
                        ParentFragmentManager?.PopBackStack();
                    }
                    catch (Exception ex)
                    {
                        Serilog.Log.Error(ex, "Fragment_route_editor - Save");
                        Toast.MakeText(view.Context, view.Context.GetString(Resource.String.route_track_save_failed), ToastLength.Long)?.Show();
                    }
                };

                view.FindViewById<Android.Widget.Button>(Resource.Id.buttonDownloadRouteTiles)!.Click += async (_, _) => await DownloadMissingTilesAsync(view);
                _ = UpdateTileStatusAsync(view);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Fragment_route_editor - OnCreateView()");
            }
        }

        private static string FormatNaismithTime(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return Android.App.Application.Context.GetString(Resource.String.NA);
            }

            if (TimeSpan.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out TimeSpan duration))
            {
                int hours = (int)duration.TotalHours;
                return hours > 0
                ? string.Format(Platform.AppContext.GetString(Resource.String.duration_hours_minutes), hours, duration.Minutes)
                : string.Format(Platform.AppContext.GetString(Resource.String.duration_minutes), duration.Minutes);
            }

            return value;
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
            Fragment_map.SetMainNorthIndicatorVisible(false);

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
            var nearest = _profilePoints.OrderBy(point => handler.CalculateDistance(tapped,
                new GPXUtils.Position(point.Latitude, point.Longitude, 0, false, null), GPXUtils.DistanceType.Meters)).First();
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
            var selected = _profilePoints.OrderBy(point => Math.Abs(point.DistanceKm - selectedDistanceKm)).First();

            if (_selectionLine != null && _elevationPlotModel != null)
            {
                OxyPlot.Axes.Axis? yAxis = _elevationPlotModel.Axes.FirstOrDefault(axis => axis.Position == OxyPlot.Axes.AxisPosition.Left);
                _selectionLine.Points.Clear();
                if (yAxis != null)
                {
                    _selectionLine.Points.Add(new OxyPlot.DataPoint(selectedDistanceKm, yAxis.ActualMinimum));
                    _selectionLine.Points.Add(new OxyPlot.DataPoint(selectedDistanceKm, yAxis.ActualMaximum));
                }
                if (_selectionImage != null)
                {
                    OxyPlot.DataPoint? elevationPoint = _elevationPlotModel.Series
                        .OfType<AreaSeries>()
                        .SelectMany(series => series.Points)
                        .OrderBy(point => Math.Abs(point.X - selectedDistanceKm))
                        .Cast<OxyPlot.DataPoint?>()
                        .FirstOrDefault();
                    if (elevationPoint.HasValue)
                    {
                        _selectionImage.X = new OxyPlot.PlotLength(selectedDistanceKm, OxyPlot.PlotLengthUnit.Data);
                        _selectionImage.Y = new OxyPlot.PlotLength(elevationPoint.Value.Y, OxyPlot.PlotLengthUnit.Data);
                    }
                }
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
                Offset = new Offset(0, 0),
                MinVisible = 0.0f,
            });
            if (_selectionLayer == null)
            {
                _selectionLayer = new MemoryLayer { Name = "route-editor-selection", Enabled = true };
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

            foreach (var oldLayer in _map.Layers.Where(layer => layer.Name == "route-editor-preview").ToList())
            {
                _map.Layers.Remove(oldLayer);
            }

            MemoryLayer? layer = DisplayMapItems.CreateEditorLayer(_routeTrack, color);
            if (layer != null)
            {
                layer.Name = "route-editor-preview";
                layer.Enabled = true;
                _map.Layers.Add(layer);
            }
        }

        private async Task UpdateTileStatusAsync(Android.Views.View view)
        {
            try
            {
                if (_gpx == null)
                {
                    return;
                }

                var mapStatus = await Task.Run(() => DownloadRasterImageMap.GetTileStatus(_gpx, _routeTrack!.Id));
                var elevationStatus = await Task.Run(() => Elevation.GetTileStatus(_gpx));

                view.FindViewById<TextView>(Resource.Id.editRouteMapTiles)!.TextFormatted =
                    Android.Text.Html.FromHtml(string.Format(view.Context.GetString(Resource.String.route_editor_map_tiles_progress), mapStatus.Total - mapStatus.Missing, mapStatus.Total), Android.Text.FromHtmlOptions.ModeLegacy);
                view.FindViewById<TextView>(Resource.Id.editRouteElevationTiles)!.TextFormatted =
                    Android.Text.Html.FromHtml(string.Format(view.Context.GetString(Resource.String.route_editor_elevation_tiles_progress), elevationStatus.Total - elevationStatus.Missing, elevationStatus.Total), Android.Text.FromHtmlOptions.ModeLegacy);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Fragment_route_editor - UpdateTileStatusAsync()");
            }
        }

        private async Task DownloadMissingTilesAsync(Android.Views.View view)
        {
            if (_gpx == null || _routeTrack == null)
            {
                return;
            }

            try
            {
                boundsType? bounds = _gpx.GetBounds();
                if (bounds == null)
                {
                    Toast.MakeText(view.Context, view.Context.GetString(Resource.String.route_track_bounds_missing), ToastLength.Long)?.Show();
                    return;
                }

                bool mapDownloaded = await DownloadRasterImageMap.DownloadMapAsync(bounds, _routeTrack.Id);
                bool elevationDownloaded = await Elevation.DownloadElevationData(_gpx);
                if (_map != null)
                {
                    await _map.RefreshDataAsync();
                }
                await UpdateTileStatusAsync(view);

                if (mapDownloaded && elevationDownloaded)
                {
                    Toast.MakeText(view.Context, view.Context.GetString(Resource.String.tiles_up_to_date), ToastLength.Short)?.Show();
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Fragment_route_editor - DownloadMissingTilesAsync()");
                Toast.MakeText(view.Context, view.Context.GetString(Resource.String.tile_download_failed), ToastLength.Long)?.Show();
            }
        }

        public override void OnDestroyView()
        {
            if (_editorMapControl != null)
            {
                _editorMapControl.Info -= OnEditorMapInfo;
                _editorMapControl = null;
            }
            _selectionLayer = null;
            _selectionLine = null;
            _selectionImage = null;
            _elevationPlotModel = null;
            _profilePoints = Array.Empty<hajk.GPX.Helpers.ElevationProfilePoint>();
            _map?.Dispose();
            _map = null;
            Fragment_map.SetMainNorthIndicatorVisible(true);
            base.OnDestroyView();
        }
    }
}
