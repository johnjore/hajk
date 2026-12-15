using Android.OS;
using Android.Views;
using Android.Widget;
using hajk.Data;
using hajk.GPX;
using hajk.Models;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Projections;
using Mapsui.Tiling.Layers;
using Mapsui.UI.Android;
using SharpGPX;
using SharpGPX.GPX1_1;

namespace hajk.Fragments
{
    /// <summary>Edits the name and line colour of a saved route or track, with its full interactive map.</summary>
    public class Fragment_route_editor : AndroidX.Fragment.App.Fragment
    {
        private const string RouteIdArgument = "route_id";
        private static readonly string[] ColorValues = ["Black", "DarkRed", "DarkGreen", "DarkYellow", "DarkBlue", "DarkMagenta", "DarkCyan", "LightGray", "DarkGray", "Red", "Green", "Yellow", "Blue", "Magenta", "Cyan", "White", "Transparent"];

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
                    Toast.MakeText(view.Context, "The route or track could not be loaded", ToastLength.Long)?.Show();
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
                var adapter = new ArrayAdapter<string>(context, Android.Resource.Layout.SimpleSpinnerItem, ColorValues.Select(GetColorName).ToArray());
                adapter.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
                color.Adapter = adapter;

                string defaultColor = _routeTrack.LineColor ?? (_routeTrack.GPXType == GPXType.Route ? "Blue" : "Red");
                int selectedColor = Array.IndexOf(ColorValues, defaultColor);
                color.SetSelection(selectedColor >= 0 ? selectedColor : (_routeTrack.GPXType == GPXType.Route ? 0 : 1));

                distance!.TextFormatted = Android.Text.Html.FromHtml($"Length: <b>{_routeTrack.Distance:N1}km</b>    Ascent: <b>{_routeTrack.Ascent}m</b>    Descent: <b>{_routeTrack.Descent}m</b>", Android.Text.FromHtmlOptions.ModeLegacy);
                ascentDescent!.Visibility = ViewStates.Gone;
                string naismithTime = FormatNaismithTime(_routeTrack.NaismithTravelTime);
                travelTime!.TextFormatted = Android.Text.Html.FromHtml($"Naismith: <b>{naismithTime}</b>", Android.Text.FromHtmlOptions.ModeLegacy);
                difficulty!.TextFormatted = Android.Text.Html.FromHtml($"Shenandoah's Hiking Difficulty: <b>{ShenandoahsHikingDifficulty.CalculateRating(_routeTrack.ShenandoahsScale)}</b>", Android.Text.FromHtmlOptions.ModeLegacy);

                var elevationPlot = view.FindViewById<OxyPlot.Xamarin.Android.PlotView>(Resource.Id.editRouteElevationPlot);
                if (elevationPlot != null)
                {
                    OxyPlot.PlotModel? elevationModel = await Task.Run(() => hajk.GPX.Helpers.CreatePlotModel(_gpx));
                    if (elevationModel != null)
                    {
                        elevationPlot.Model = elevationModel;
                    }
                    else
                    {
                        elevationPlot.Visibility = ViewStates.Gone;
                    }
                }

                SetupMap(view, ColorValues[color.SelectedItemPosition]);
                color.ItemSelected += (_, args) =>
                {
                    if (args.Position >= 0 && args.Position < ColorValues.Length)
                    {
                        SetupRouteLayer(ColorValues[args.Position]);
                    }
                };

                view.FindViewById<Android.Widget.Button>(Resource.Id.buttonCancelRouteEdit)!.Click += (_, _) => ParentFragmentManager?.PopBackStack();
                view.FindViewById<Android.Widget.Button>(Resource.Id.buttonSaveRouteEdit)!.Click += async (_, _) =>
                {
                    try
                    {
                        _routeTrack.Name = name.Text?.Trim();
                        _routeTrack.LineColor = ColorValues[color.SelectedItemPosition];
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
                        Toast.MakeText(view.Context, "Unable to save changes", ToastLength.Long)?.Show();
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
                return "N/A";
            }

            if (TimeSpan.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out TimeSpan duration))
            {
                int hours = (int)duration.TotalHours;
                return hours > 0 ? $"{hours}h {duration.Minutes}min" : $"{duration.Minutes}min";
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
                    Android.Text.Html.FromHtml($"Map tiles: <b>{mapStatus.Total - mapStatus.Missing}/{mapStatus.Total}</b> downloaded", Android.Text.FromHtmlOptions.ModeLegacy);
                view.FindViewById<TextView>(Resource.Id.editRouteElevationTiles)!.TextFormatted =
                    Android.Text.Html.FromHtml($"Elevation tiles: <b>{elevationStatus.Total - elevationStatus.Missing}/{elevationStatus.Total}</b> downloaded", Android.Text.FromHtmlOptions.ModeLegacy);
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
                    Toast.MakeText(view.Context, "The route or track has no map bounds", ToastLength.Long)?.Show();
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
                    Toast.MakeText(view.Context, "Map and elevation tiles are up to date", ToastLength.Short)?.Show();
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Fragment_route_editor - DownloadMissingTilesAsync()");
                Toast.MakeText(view.Context, "Unable to download all tiles", ToastLength.Long)?.Show();
            }
        }

        public override void OnDestroyView()
        {
            _map?.Dispose();
            _map = null;
            Fragment_map.SetMainNorthIndicatorVisible(true);
            base.OnDestroyView();
        }
    }
}
