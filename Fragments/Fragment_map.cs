//AI-REVIEWED 2026-12-31 (note for AI agents): reviewed for code quality. Do not pick this file again unless it has changed since.
using Android.OS;
using Android.Views;
using AndroidX.Fragment.App;
using GPXUtils;
using hajk.Data;
using hajk.GPX;
using hajk.Models;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Manipulations;
using Mapsui.Projections;
using Mapsui.UI.Android;
using Mapsui.Widgets;
using Mapsui.Widgets.InfoWidgets;
using Mapsui.Widgets.ScaleBar;
using Serilog;
using System.Globalization;

namespace hajk.Fragments
{
    /// <summary>
    /// The map screen. It shows the map with the tiles, the POIs, the routes and the tracks, and handles the taps on the map:
    /// a double tap on the map creates a POI, a tap on a POI deletes it, a double tap on a POI moves or edits it,
    /// and a tap on a route or track shows the information about it.
    /// </summary>
    public class Fragment_map : AndroidX.Fragment.App.Fragment
    {
        private const string MapCrs = "EPSG:3857"; //https://epsg.io/3857

        //The layer of a route or a track is named "name|id"
        private const char LayerNameSeparator = '|';

        //How long it takes to turn the map to north, in milliseconds
        private const long NorthResetDuration = 300;

        //A SingleTap is always reported before the DoubleTap it is part of. This is how long to wait after a SingleTap to see whether a DoubleTap follows
        private static readonly TimeSpan SingleTapDelay = TimeSpan.FromMilliseconds(300);

        private PendingPoiMove? _pendingMove;
        private CancellationTokenSource? _pendingSingleTap;
        private CancellationTokenSource? _viewLifetime;
        private MapControl? _mapControl;
        private Position? _tappedPosition;

        //What part of the map was shown when the view was destroyed. A new map is made when the view is created again
        private Mapsui.Viewport? _savedViewport;

        //Shows where north is on the map. Turned with the map, and turns the map to north when tapped
        private Android.Widget.ImageView? _northIndicator;
        private static Android.Widget.ImageView? _mainNorthIndicator;
        private Mapsui.Navigator? _northNavigator;
        private float _northRotation;

        //Switches the map between the map and the satellite imagery
        private Android.Views.View? _imagerySwitch;
        private static Android.Views.View? _mainImagerySwitch;
        private Android.Widget.TextView? _mapImageryButton;
        private Android.Widget.TextView? _satelliteImageryButton;
        private bool _imageryChanging;

        /// <summary>
        /// The map that is shown. A new one is made each time the view of the fragment is created.
        /// </summary>
        public static Mapsui.Map Map { get; private set; } = new() { CRS = MapCrs };

        /// <summary>
        /// The control that shows the map. Null while the view of the fragment does not exist.
        /// </summary>
        public static MapControl? MapControl { get; private set; }

        /// <summary>
        /// What the user chose in the Move / Edit POI dialog. It is applied when the next tap places the POI.
        /// A value that is null is left as it is. An empty name or description clears it.
        /// </summary>
        private sealed record PendingPoiMove(int PoiId, string? Symbol, string? Name, string? Description);

        public override Android.Views.View? OnCreateView(LayoutInflater? inflater, ViewGroup? container, Bundle? savedInstanceState)
        {
            try
            {
                Android.Views.View? view = inflater?.Inflate(Resource.Layout.fragment_map, container, false);
                MapControl? mapControl = view?.FindViewById<MapControl>(Resource.Id.mapcontrol);
                if (view == null || mapControl == null)
                {
                    Log.Fatal("Fragment_map - The layout of the map has no map control");
                    return null;
                }

                view.SetBackgroundColor(Android.Graphics.Color.White);

                Mapsui.Map map = CreateMap();
                mapControl.Map = map;

                //The tile layer, and everything else that is added to the map from here on, goes to the static map
                Map = map;
                MapControl = mapControl;
                _mapControl = mapControl;

                RestoreViewport(map);
                SetUpNorthIndicator(view, map);

                _viewLifetime = new CancellationTokenSource();

                Log.Information("Fragment_map - Cache downloaded tiles");
                DownloadRasterImageMap.LoadTileLayer();
                SetUpImagerySwitch(view);

                _ = AddScaleBarWhenLayersAreReadyAsync(map, _viewLifetime.Token);

                if (Preferences.Get("DrawPOIOnGui", AppSettings.DrawPoiOnGui))
                {
                    _ = DisplayMapItems.AddPOIToMapAsync();
                }

                if (Preferences.Get("DrawTracksOnGui", AppSettings.DrawTracksOnGui))
                {
                    _ = DisplayMapItems.AddAllTracksToMapAsync();
                }

                mapControl.Info += OnMapInfo;

                return view;
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "Fragment_map - OnCreateView() crashed");
                return null;
            }
        }

        public override void OnDestroyView()
        {
            SaveViewport();
            TearDownNorthIndicator();
            TearDownImagerySwitch();

            CancelPendingSingleTap();

            _viewLifetime?.Cancel();
            _viewLifetime?.Dispose();
            _viewLifetime = null;

            if (_mapControl != null)
            {
                _mapControl.Info -= OnMapInfo;

                //Do not keep the destroyed view alive. A newer view of this fragment is left alone
                if (ReferenceEquals(MapControl, _mapControl))
                {
                    MapControl = null;
                }

                _mapControl = null;
            }

            base.OnDestroyView();
        }

        /// <summary>
        /// Remembers what part of the map is shown, so the same part is shown when the view is created again,
        /// for example after the settings have been shown instead of the map.
        /// </summary>
        private void SaveViewport()
        {
            Mapsui.Viewport? viewport = _mapControl?.Map?.Navigator.Viewport;

            //A viewport without a size was never shown, so there is nothing to go back to
            if (viewport is { } shown && shown.HasSize())
            {
                _savedViewport = shown;
            }
        }

        /// <summary>
        /// Shows the part of the map that was shown before the view was destroyed. Without it the new map shows the whole world.
        /// </summary>
        private void RestoreViewport(Mapsui.Map map)
        {
            if (_savedViewport is not { } viewport)
            {
                return;
            }

            Log.Debug("Fragment_map - Restore the view of the map: {X:0.0}, {Y:0.0}, resolution {Resolution:0.000}", viewport.CenterX, viewport.CenterY, viewport.Resolution);

            //Mapsui waits with these until the map has a size, and does them after it has zoomed to the whole world
            map.Navigator.CenterOnAndZoomTo(new MPoint(viewport.CenterX, viewport.CenterY), viewport.Resolution);

            //A map that is locked to north stays pointing north
            if (!map.Navigator.RotationLock)
            {
                map.Navigator.RotateTo(viewport.Rotation);
            }
        }

        #region North indicator

        /// <summary>
        /// Makes the indicator in the corner of the map show where north is on the map. The map can be rotated, so this is
        /// not where the compass button points: that is north as seen from the phone.
        /// </summary>
        private void SetUpNorthIndicator(Android.Views.View view, Mapsui.Map map)
        {
            Android.Widget.ImageView? indicator = view.FindViewById<Android.Widget.ImageView>(Resource.Id.mapNorth);
            if (indicator == null)
            {
                Log.Warning("Fragment_map - The layout of the map has no north indicator");
                return;
            }

            _northRotation = NorthRotation(map.Navigator.Viewport);
            indicator.Rotation = _northRotation;
            indicator.Click += OnNorthIndicatorClick;
            map.Navigator.ViewportChanged += OnMapViewportChanged;

            _northIndicator = indicator;
            _northNavigator = map.Navigator;
            _mainNorthIndicator = indicator;
        }

        private void TearDownNorthIndicator()
        {
            if (_northNavigator != null)
            {
                _northNavigator.ViewportChanged -= OnMapViewportChanged;
                _northNavigator = null;
            }

            if (_northIndicator != null)
            {
                _northIndicator.Click -= OnNorthIndicatorClick;
                if (ReferenceEquals(_mainNorthIndicator, _northIndicator))
                {
                    _mainNorthIndicator = null;
                }
                _northIndicator = null;
            }
        }

        /// <summary>
        /// The viewport rotation is how far the map is turned clockwise on the screen, so north has turned the same way and by the same amount.
        /// </summary>
        private static float NorthRotation(Mapsui.Viewport viewport)
        {
            return (float)viewport.Rotation;
        }

        private void OnMapViewportChanged(object sender, ViewportChangedEventArgs e)
        {
            //Also raised for every pan and zoom, and not necessarily from the UI thread
            float rotation = NorthRotation(e.Viewport);
            if (rotation == _northRotation)
            {
                return;
            }

            _northRotation = rotation;

            Android.Widget.ImageView? indicator = _northIndicator;
            if (indicator == null)
            {
                return;
            }

            indicator.Post(() => indicator.Rotation = _northRotation);
        }

        private void OnNorthIndicatorClick(object? sender, EventArgs e)
        {
            try
            {
                Mapsui.Navigator? navigator = _northNavigator;
                if (navigator == null)
                {
                    return;
                }

                //The rotation is not kept between 0 and 360, so go to the nearest north. That can be 360 or -360, and it saves a spin from 350 degrees
                double north = Math.Round(navigator.Viewport.Rotation / 360) * 360;
                navigator.RotateTo(north, NorthResetDuration, Mapsui.Animations.Easing.CubicOut);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Fragment_map - OnNorthIndicatorClick()");
            }
        }

        #endregion

        #region Imagery switch

        /// <summary>
        /// Makes the switch in the corner of the map show the map or the satellite imagery. The satellite imagery is shown again
        /// if that is what the map showed the last time.
        /// </summary>
        private void SetUpImagerySwitch(Android.Views.View view)
        {
            Android.Views.View? imagerySwitch = view.FindViewById<Android.Views.View>(Resource.Id.mapImagerySwitch);
            Android.Widget.TextView? mapButton = view.FindViewById<Android.Widget.TextView>(Resource.Id.mapImageryMap);
            Android.Widget.TextView? satelliteButton = view.FindViewById<Android.Widget.TextView>(Resource.Id.mapImagerySatellite);
            if (imagerySwitch == null || mapButton == null || satelliteButton == null)
            {
                Log.Warning("Fragment_map - The layout of the map has no imagery switch");
                return;
            }

            mapButton.Click += OnMapImageryClick;
            satelliteButton.Click += OnSatelliteImageryClick;

            _imagerySwitch = imagerySwitch;
            _mainImagerySwitch = imagerySwitch;
            _mapImageryButton = mapButton;
            _satelliteImageryButton = satelliteButton;

            //The map is what is shown until the satellite imagery is
            ShowSelectedImagery(MapImagery.Map);
            if (MapImageryPreference.Get2D() == MapImagery.Satellite)
            {
                _ = ChangeImageryAsync(MapImagery.Satellite);
            }
        }

        private void TearDownImagerySwitch()
        {
            if (_mapImageryButton != null)
            {
                _mapImageryButton.Click -= OnMapImageryClick;
                _mapImageryButton = null;
            }

            if (_satelliteImageryButton != null)
            {
                _satelliteImageryButton.Click -= OnSatelliteImageryClick;
                _satelliteImageryButton = null;
            }

            if (ReferenceEquals(_mainImagerySwitch, _imagerySwitch))
            {
                _mainImagerySwitch = null;
            }
            _imagerySwitch = null;

            //A change that is still going on is for the map of this view. The next view starts its own
            _imageryChanging = false;
        }

        private void OnMapImageryClick(object? sender, EventArgs e)
        {
            _ = ChangeImageryAsync(MapImagery.Map);
        }

        private void OnSatelliteImageryClick(object? sender, EventArgs e)
        {
            _ = ChangeImageryAsync(MapImagery.Satellite);
        }

        private async Task ChangeImageryAsync(MapImagery imagery)
        {
            //A provider that is signed in to can take a moment, and another tap must not start another change
            if (_imageryChanging)
            {
                return;
            }

            _imageryChanging = true;

            //The view can be replaced while this runs. The new view has its own map, and looks after its own switch
            Mapsui.Map map = Map;
            try
            {
                MapImagery shown = await DownloadRasterImageMap.ShowImageryAsync(imagery);
                if (ReferenceEquals(map, Map))
                {
                    MapImageryPreference.Set2D(shown);
                    ShowSelectedImagery(shown);
                }
            }
            catch (Exception ex)
            {
                Log.Write(ex.LogLevel(), ex, "Fragment_map - ChangeImageryAsync()");
            }
            finally
            {
                if (ReferenceEquals(map, Map))
                {
                    _imageryChanging = false;
                }
            }
        }

        private void ShowSelectedImagery(MapImagery imagery)
        {
            SelectImageryButton(_mapImageryButton, _satelliteImageryButton, imagery);
        }

        /// <summary>Marks the imagery on the switch of the main map, when it is changed by something else than the switch.</summary>
        internal static void ShowMainMapImagery(MapImagery imagery)
        {
            SelectImageryButton(
                _mainImagerySwitch?.FindViewById(Resource.Id.mapImageryMap),
                _mainImagerySwitch?.FindViewById(Resource.Id.mapImagerySatellite),
                imagery);
        }

        private static void SelectImageryButton(Android.Views.View? mapButton, Android.Views.View? satelliteButton, MapImagery imagery)
        {
            if (mapButton != null)
            {
                mapButton.Selected = imagery == MapImagery.Map;
            }

            if (satelliteButton != null)
            {
                satelliteButton.Selected = imagery == MapImagery.Satellite;
            }
        }

        #endregion

        /// <summary>Hides or shows the north indicator and the imagery switch of the main map while another map is presented.</summary>
        public static void SetMainMapControlsVisible(bool visible)
        {
            foreach (Android.Views.View? control in new[] { _mainNorthIndicator, _mainImagerySwitch })
            {
                if (control != null)
                {
                    control.Post(() => control.Visibility = visible ? ViewStates.Visible : ViewStates.Gone);
                }
            }
        }

        /// <summary>A map without layers, set up the way every interactive map in the app is.</summary>
        internal static Mapsui.Map CreateMap()
        {
            Mapsui.Map map = new() { CRS = MapCrs };

            //No performance metrics in the bottom right corner
            PerformanceWidget? performanceWidget = map.Widgets.OfType<PerformanceWidget>().FirstOrDefault();
            if (performanceWidget != null)
            {
                performanceWidget.Performance.IsActive = ActiveMode.No;
            }

            //Fix for map rotation on Mapsui 5
            map.Navigator.UnSnapRotation = 0;
            map.Navigator.ReSnapRotation = 0;

            bool lockMapRotation = Preferences.Get("MapLockNorth", AppSettings.MapLockNorth);
            Log.Information("Fragment_map - Map rotation locked: {LockMapRotation}", lockMapRotation);
            map.Navigator.RotationLock = lockMapRotation;

            return map;
        }

        /// <summary>
        /// Adds the scale bar once the layers have finished loading. It has always been added after the tile layer was ready,
        /// but without blocking the UI thread while the tiles are loaded from the network.
        /// </summary>
        private static async Task AddScaleBarWhenLayersAreReadyAsync(Mapsui.Map map, CancellationToken cancellationToken)
        {
            try
            {
                await DisplayMapItems.WaitForLayersAsync(map, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                map.Widgets.Add(new ScaleBarWidget(map)
                {
                    MaxWidth = 300,
                    ShowEnvelop = true,
                    Font = new Mapsui.Styles.Font { FontFamily = "sans serif", Size = 20 },
                    TickLength = 15,
                    TextColor = new Mapsui.Styles.Color(0, 0, 0, 255),
                    Halo = new Mapsui.Styles.Color(0, 0, 0, 0),
                    HorizontalAlignment = Mapsui.Widgets.HorizontalAlignment.Left,
                    VerticalAlignment = Mapsui.Widgets.VerticalAlignment.Bottom,
                    TextAlignment = Alignment.Center,
                    ScaleBarMode = ScaleBarMode.Both,
                    UnitConverter = MetricUnitConverter.Instance,
                    SecondaryUnitConverter = ImperialUnitConverter.Instance,
                    Margin = new MRect(10, 20),
                });
            }
            catch (System.OperationCanceledException)
            {
                //The view was destroyed before the layers were ready
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Fragment_map - AddScaleBarWhenLayersAreReadyAsync()");
            }
        }

        #region Taps on the map

        private void OnMapInfo(object? sender, MapInfoEventArgs e)
        {
            try
            {
                //A DoubleTap is always preceded by a SingleTap. Cancel the action of that SingleTap before anything else
                if (e.GestureType == GestureType.DoubleTap)
                {
                    CancelPendingSingleTap();
                }

                MPoint world = e.WorldPosition;
                (double longitude, double latitude) = SphericalMercator.ToLonLat(world.X, world.Y);
                _tappedPosition = new Position(latitude, longitude);
                Log.Debug("Fragment_map - Tapped at {Latitude}, {Longitude}", latitude, longitude);

                //The next tap places the POI that is being moved. This is checked before "Create POI?", so the DoubleTap
                //that follows the SingleTap that placed the POI can't also open the "Create POI?" dialog
                if (Volatile.Read(ref _pendingMove) != null)
                {
                    PlacePendingPoi(e.GestureType, world.X, world.Y);
                    return;
                }

                MapInfo mapInfo = e.GetMapInfo(e.Map.Layers);
                var layer = mapInfo.Layer;
                IFeature? feature = mapInfo.Feature;

                //Create POI? A tap that hits nothing, or only something without data, such as a map tile
                if (e.GestureType == GestureType.DoubleTap && (feature == null || !feature.Fields.Any()))
                {
                    RunInBackground(() => CreatePoiAsync(latitude, longitude), "Create POI");
                }

                if (layer?.Name == null || layer.Tag == null)
                {
                    return;
                }

                string? tag = layer.Tag.ToString();

                if (layer.Name == AppSettings.LayerPoi && tag == AppSettings.LayerPoi)
                {
                    OnPoiTapped(e.GestureType, feature);
                }
                else if (tag == AppSettings.LayerTrack || tag == AppSettings.LayerRoute)
                {
                    ShowRouteTrackInfo(layer.Name);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Fragment_map - OnMapInfo()");
            }
        }

        private void OnPoiTapped(GestureType gestureType, IFeature? feature)
        {
            object? id = feature?["id"];
            if (id == null)
            {
                Log.Warning("Fragment_map - The tapped POI has no id");
                return;
            }

            int poiId = Convert.ToInt32(id, CultureInfo.InvariantCulture);
            Log.Debug("Fragment_map - POI {PoiId} tapped", poiId);

            if (gestureType == GestureType.SingleTap)
            {
                //Deferred, so a DoubleTap on the same POI cancels it and only "Move / Edit POI?" is shown
                RunAfterSingleTapDelay(() => DeletePoiAsync(poiId));
            }
            else if (gestureType == GestureType.DoubleTap)
            {
                RunInBackground(() => EditOrMovePoiAsync(poiId), "Move / Edit POI");
            }
        }

        private void ShowRouteTrackInfo(string layerName)
        {
            if (Platform.CurrentActivity is not FragmentActivity activity)
            {
                return;
            }

            //The panel gets 0, which is no route or track, if the layer name has no id
            Fragment_posinfo.Show(activity, ParseRouteTrackId(layerName), _tappedPosition);
        }

        private static long ParseRouteTrackId(string layerName)
        {
            //The name of the route or track can contain the separator itself, so the id is what follows the last one
            int separator = layerName.LastIndexOf(LayerNameSeparator);
            if (separator >= 0 && long.TryParse(layerName.AsSpan(separator + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out long id))
            {
                return id;
            }

            return 0;
        }

        #endregion

        #region Running the work of a tap

        /// <summary>
        /// Runs the action after <see cref="SingleTapDelay"/>, unless a DoubleTap cancels it first.
        /// </summary>
        private void RunAfterSingleTapDelay(Func<Task> action)
        {
            CancellationTokenSource cancellation = new();
            _pendingSingleTap = cancellation;
            CancellationToken cancellationToken = cancellation.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(SingleTapDelay, cancellationToken);
                    await action();
                }
                catch (System.OperationCanceledException)
                {
                    //A DoubleTap arrived, so the action of the SingleTap is skipped
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Fragment_map - Action of a SingleTap failed");
                }
            });
        }

        private void CancelPendingSingleTap()
        {
            CancellationTokenSource? pending = _pendingSingleTap;
            _pendingSingleTap = null;

            pending?.Cancel();
            pending?.Dispose();
        }

        /// <summary>
        /// Runs the work off the UI thread. The work shows dialogs and uses the database, and none of that may block a tap.
        /// </summary>
        private static void RunInBackground(Func<Task> work, string description)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await work();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Fragment_map - {Description} failed", description);
                }
            });
        }

        #endregion

        #region POIs

        private static async Task CreatePoiAsync(double latitude, double longitude)
        {
            string text = string.Format(Platform.AppContext.GetString(Resource.String.map_position_text), UTMHelpers.FormatPosition(latitude, longitude));

            PoiDialog dialog = new(Platform.CurrentActivity);
            PoiDialogResult? result = await dialog.ShowAsync(Platform.AppContext.GetString(Resource.String.poi_create_title), text, positiveText: Platform.AppContext.GetString(Resource.String.confirm_yes), negativeText: Platform.AppContext.GetString(Resource.String.confirm_no), initialName: Platform.AppContext.GetString(Resource.String.poi_default_name), initialDescription: string.Empty);
            if (result?.Confirmed != true)
            {
                return;
            }

            GPXDataPOI poi = new()
            {
                Name = result.Name,
                Description = result.Description,
                Symbol = result.Selected?.Symbol,
                Lat = (decimal)latitude,
                Lon = (decimal)longitude,
            };

            await SaveAndShowPoiAsync(poi);
        }

        private static async Task DeletePoiAsync(int poiId)
        {
            GPXDataPOI? poi = await POIDatabase.GetPOIAsync(poiId);
            if (poi == null)
            {
                Log.Warning("Fragment_map - POI {PoiId} to delete was not found", poiId);
                return;
            }

            string text = string.Format(Platform.AppContext.GetString(Resource.String.delete_poi_message), poi.Name, poi.Description, UTMHelpers.FormatPosition((double)poi.Lat, (double)poi.Lon));

            MessageDialog dialog = new(Platform.CurrentActivity);
            MessageDialog.MessageResult result = await dialog.ShowAsync(Platform.AppContext.GetString(Resource.String.poi_delete_title), text, Android.Resource.Attribute.DialogIcon, false, MessageDialog.MessageResult.Yes, MessageDialog.MessageResult.No);
            if (result != MessageDialog.MessageResult.Yes)
            {
                return;
            }

            Log.Debug("Fragment_map - Deleting POI {PoiId}", poiId);
            await POIDatabase.DeletePOIAsync(poiId);
            await DisplayMapItems.AddPOIToMapAsync();
        }

        /// <summary>
        /// Lets the user change the name, description and symbol of a POI. MOVE also lets the user choose a new location with the next tap,
        /// SAVE only changes the name, description and symbol.
        /// </summary>
        private async Task EditOrMovePoiAsync(int poiId)
        {
            //The current values, so the dialog starts on them
            GPXDataPOI? poi = await POIDatabase.GetPOIAsync(poiId);
            if (poi == null)
            {
                Log.Warning("Fragment_map - POI {PoiId} to move or edit was not found", poiId);
                return;
            }

            string text = string.Format(Platform.AppContext.GetString(Resource.String.map_position_text), UTMHelpers.FormatPosition((double)poi.Lat, (double)poi.Lon));

            PoiDialog dialog = new(Platform.CurrentActivity);
            PoiDialogResult? result = await dialog.ShowAsync(Platform.AppContext.GetString(Resource.String.poi_move_edit_title), text, poi.Symbol, editing: true, positiveText: Platform.AppContext.GetString(Resource.String.move), negativeText: Platform.AppContext.GetString(Resource.String.cancel_upper), neutralText: Platform.AppContext.GetString(Resource.String.save_upper), initialName: poi.Name, initialDescription: poi.Description);

            if (result?.Confirmed == true)
            {
                //MOVE: the symbol, name and description are applied when the next tap places the POI
                Log.Debug("Fragment_map - Moving POI {PoiId}", poiId);

                string? symbol = result.KeptCurrent || result.Selected == null ? null : result.Selected.Symbol;
                Volatile.Write(ref _pendingMove, new PendingPoiMove(poiId, symbol, ChangedOrNull(poi.Name, result.Name), ChangedOrNull(poi.Description, result.Description)));
            }
            else if (result?.Saved == true)
            {
                //SAVE: only the symbol, name and description change, the POI does not move
                if (ApplyChanges(poi, result))
                {
                    await SaveAndShowPoiAsync(poi);
                }
            }
        }

        /// <summary>
        /// Places the POI that is being moved at the tapped position, and applies what the user chose in the dialog.
        /// </summary>
        private async Task MovePoiAsync(double worldX, double worldY)
        {
            //Only one tap can place the POI
            PendingPoiMove? move = Interlocked.Exchange(ref _pendingMove, null);
            if (move == null)
            {
                return;
            }

            GPXDataPOI? poi = await POIDatabase.GetPOIAsync(move.PoiId);
            if (poi == null)
            {
                Log.Error("Fragment_map - POI {PoiId} to move was not found", move.PoiId);
                return;
            }

            (double longitude, double latitude) = SphericalMercator.ToLonLat(worldX, worldY);
            poi.Lat = (decimal)latitude;
            poi.Lon = (decimal)longitude;

            if (move.Symbol != null)
            {
                poi.Symbol = move.Symbol;
            }

            if (move.Name != null)
            {
                poi.Name = move.Name;
            }

            if (move.Description != null)
            {
                poi.Description = move.Description;
            }

            await SaveAndShowPoiAsync(poi);
        }

        private void PlacePendingPoi(GestureType gestureType, double worldX, double worldY)
        {
            if (gestureType == GestureType.SingleTap)
            {
                //A DoubleTap that follows cancels this and places the POI itself
                RunAfterSingleTapDelay(() => MovePoiAsync(worldX, worldY));
            }
            else
            {
                RunInBackground(() => MovePoiAsync(worldX, worldY), "Place POI");
            }
        }

        private static async Task SaveAndShowPoiAsync(GPXDataPOI poi)
        {
            if (await POIDatabase.SavePOIAsync(poi) > 0)
            {
                await DisplayMapItems.AddPOIToMapAsync();
            }
            else
            {
                Log.Error("Fragment_map - Failed to save the POI to the database");
            }
        }

        /// <summary>
        /// The new text if it differs from the current one, otherwise null (leave as it is).
        /// A current text that is null is the same as an empty one.
        /// </summary>
        private static string? ChangedOrNull(string? current, string entered)
        {
            return string.Equals(current ?? string.Empty, entered, StringComparison.Ordinal) ? null : entered;
        }

        /// <summary>
        /// Copies the name, description and symbol from the dialog to the POI.
        /// </summary>
        /// <returns>True if something changed</returns>
        private static bool ApplyChanges(GPXDataPOI poi, PoiDialogResult result)
        {
            bool changed = false;

            if (ChangedOrNull(poi.Name, result.Name) is string name)
            {
                poi.Name = name;
                changed = true;
            }

            if (ChangedOrNull(poi.Description, result.Description) is string description)
            {
                poi.Description = description;
                changed = true;
            }

            if (!result.KeptCurrent && result.Selected != null && !string.Equals(poi.Symbol, result.Selected.Symbol, StringComparison.OrdinalIgnoreCase))
            {
                poi.Symbol = result.Selected.Symbol;
                changed = true;
            }

            return changed;
        }

        #endregion
    }
}
