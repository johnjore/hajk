using Android.OS;
using Android.Views;
using AndroidX.Fragment.App;
using CoordinateSharp;
using DotSpatial.Projections.Transforms;
using GPXUtils;
using hajk;
using hajk.Data;
using hajk.Fragments;
using hajk.Models;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Manipulations;
using Mapsui.Projections;
using Mapsui.UI.Android;
using Mapsui.Widgets;
using Mapsui.Widgets.InfoWidgets;
using Mapsui.Widgets.ScaleBar;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace hajk.Fragments
{
    public class Fragment_map : AndroidX.Fragment.App.Fragment
    {
        public static MapControl? mapControl = null;
        public static Mapsui.Map map = new();
        private static Position? MapPressed = null;
        private static long? Id = null;
        private static long? MovingPOI = -1;               // For MapInfo, if >=0, next tap is new location for POI #
        private string? MovingPOISymbol = null;            // Symbol chosen in the "Move / Edit POI?" dialog, applied when the POI is placed. null = leave the symbol as it is
        private string? MovingPOIName = null;              // Name chosen in the "Move / Edit POI?" dialog, applied when the POI is placed. null = leave the name as it is
        private string? MovingPOIDescription = null;       // Description chosen in the "Move / Edit POI?" dialog, applied when the POI is placed. null = leave the description as it is

        private CancellationTokenSource? _pendingSingleTap;

        // How long to wait after a SingleTap to see whether a DoubleTap follows
        private static readonly TimeSpan SingleTapDelay = TimeSpan.FromMilliseconds(300);

        private void CancelPendingSingleTap()
        {
            _pendingSingleTap?.Cancel();
            _pendingSingleTap = null;
        }

        public override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
        }

        public override Android.Views.View? OnCreateView(LayoutInflater? inflater, ViewGroup? container, Bundle? savedInstanceState)
        {
            if (inflater == null)
            {
                Serilog.Log.Fatal($"inflator can't be null here");
                return null;
            }

            try
            {
                var view = inflater.Inflate(Resource.Layout.fragment_map, container, false);
                if (view == null)
                {
                    Serilog.Log.Fatal($"View can't be null here");
                    return null;
                }
                view.SetBackgroundColor(Android.Graphics.Color.White);

                Serilog.Log.Debug($"Create mapControl");

                mapControl = view.FindViewById<MapControl>(Resource.Id.mapcontrol);
                if (mapControl == null)
                {
                    Serilog.Log.Fatal($"mapControl can't be null here");
                    return null;
                }

                map = new Mapsui.Map
                {
                    CRS = "EPSG:3857", //https://epsg.io/3857,
                };
                mapControl.Map = map;

                //Disable performance metrics (bottom right corner)
                var performanceWidget = map.Widgets.OfType<PerformanceWidget>().FirstOrDefault();
                if (performanceWidget != null)
                {
                    performanceWidget.Performance.IsActive = ActiveMode.No;
                }

                //Fix for map rotation on v5
                mapControl.Map.Navigator.UnSnapRotation = 0;
                mapControl.Map.Navigator.ReSnapRotation = 0;

                bool LockMapRotation = Preferences.Get("MapLockNorth", false);
                Serilog.Log.Information($"Set map rotation (lock or not):" + LockMapRotation.ToString());
                map.Navigator.RotationLock = LockMapRotation;

                Serilog.Log.Information($"Cache downloaded tiles");
                DownloadRasterImageMap.LoadTileLayer();

                //Wait for each layer to complete
                foreach (ILayer layer in map.Layers)
                {
                    while (layer.Busy)
                    {
                        Serilog.Log.Information("Waiting for layers to initialize before adding scalebar");
                        Thread.Sleep(1);
                    }
                }

                Serilog.Log.Information($"Add scalebar - X");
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

                Serilog.Log.Information($"Import POIs");
                if (Preferences.Get("DrawPOIOnGui", Fragment_Preferences.DrawPOIonGui_b))
                {
                    _ = DisplayMapItems.AddPOIToMapAsync();
                }

                Serilog.Log.Information($"Show All Tracks on Map");
                if (Preferences.Get("DrawTracksOnGui", Fragment_Preferences.DrawTracksOnGui_b))
                {
                    _ = DisplayMapItems.AddAllTracksToMapAsync();
                }

                mapControl.Info += MapOnInfo;

                /**///Not working. Can't overwrite the symbol that covers the current location with a circle around the location
                /*
                var a = new MyLocationLayer(Fragment_map.map)
                {
                    IsCentered = false,
                    Enabled = true,
                    Name = "XYZ",
                    Style = null, //new SymbolStyle { SymbolScale = 1.5f, Fill = null, Outline = new Pen { Color = Color.Blue, Width = 2.0 } },
                    IsMapInfoLayer = false,
                    a
                };
                map.Layers.Add(a);
                */

                return view;
            }
            catch (Exception ex)
            {
                Serilog.Log.Fatal(ex, $"Fragment_map - OnCreateView() Crashed");
            }

            return null;
        }

        // Runs the action after SingleTapDelay, unless a DoubleTap cancels it first.
        private void RunAfterSingleTapDelay(Func<Task> action)
        {
            var cts = new CancellationTokenSource();
            _pendingSingleTap = cts;

            Task.Run(async () =>
            {
            try
            {
                    await Task.Delay(SingleTapDelay, cts.Token);
                    await action();
                }
                catch (System.OperationCanceledException)
                {
                    // A DoubleTap arrived, so the single tap action is skipped.
                }
                catch (Exception ex)
                {
                    Serilog.Log.Fatal(ex, $"Fragment_map - RunAfterSingleTapDelay()");
                }
            });
        }

        // Places the POI that is being moved (MovingPOI) at the tapped world position, and applies the symbol chosen in the dialog.
        private async Task MovePOIAsync(double worldX, double worldY)
        {
            try
            {
                if (MovingPOI < 0)
                    return;

                var movingId = MovingPOI;
                var newSymbol = MovingPOISymbol;
                var newName = MovingPOIName;
                var newDescription = MovingPOIDescription;
                MovingPOI = -1;
                MovingPOISymbol = null;
                MovingPOIName = null;
                MovingPOIDescription = null;

                if (movingId == null)
                    return;

                GPXDataPOI? p = await POIDatabase.GetPOIAsync((int)movingId.Value);
                if (p == null)
                {
                    Serilog.Log.Error($"POI {movingId} to move was not found");
                    return;
                }

                var latLon = SphericalMercator.ToLonLat(worldX, worldY);
                p.Lat = (decimal)latLon.lat;
                p.Lon = (decimal)latLon.lon;

                //null = leave as it is (an empty string for Name / Description clears it)
                if (newSymbol != null)
                    p.Symbol = newSymbol;

                if (newName != null)
                    p.Name = newName;

                if (newDescription != null)
                    p.Description = newDescription;

                var r = await POIDatabase.SavePOIAsync(p);
                await DisplayMapItems.AddPOIToMapAsync();
            }
            catch (Exception ex)
            {
                Serilog.Log.Fatal(ex, $"Fragment_map - MovePOIAsync()");
            }
        }

        private void MapOnInfo(object? sender, MapInfoEventArgs? args)
        {
            try
            {
                if (args == null || args.GestureType == null || args.Map == null || args.Map.Layers == null)
                    return;

                // A DoubleTap is always preceded by a SingleTap. Cancel that SingleTap's pending action first, before any of the early returns below.
                if (args.GestureType == GestureType.DoubleTap)
                    CancelPendingSingleTap();

                var mapInfo = args.GetMapInfo(args.Map.Layers);

                if (mapInfo == null || mapInfo.WorldPosition == null)
                    return;

                //Update MapPressed
                var b = SphericalMercator.ToLonLat(mapInfo.WorldPosition.X, mapInfo.WorldPosition.Y);
                MapPressed = new Position(b.lat, b.lon, 0, false, null);
                Serilog.Log.Debug($"Route Object. GPS Position: " + b.ToString());

                //Moving POI. The next tap places the POI. This is checked before "Create POI?" so the DoubleTap that follows a placing SingleTap can't also open the "Create POI?" dialog.
                if (MovingPOI >= 0)
                {
                    var worldX = mapInfo.WorldPosition.X;
                    var worldY = mapInfo.WorldPosition.Y;

                    if (args.GestureType == GestureType.SingleTap)
                        RunAfterSingleTapDelay(() => MovePOIAsync(worldX, worldY)); // A DoubleTap cancels this and places it itself.
                    else
                        _ = Task.Run(() => MovePOIAsync(worldX, worldY));

                    return;
                }

                //Create POI?
                if (mapInfo.Feature.Fields.Count() == 0 && args.GestureType == GestureType.DoubleTap && mapInfo?.WorldPosition != null)
                {
                    Task.Run(async () =>
                    {
                        var lonLat = SphericalMercator.ToLonLat(mapInfo.WorldPosition.X, mapInfo.WorldPosition.Y);
                        var text = "Location:";

                        //GPS
                        text += $"\nGPS: {lonLat.lat.ToString("0.000000")}, {lonLat.lon.ToString("0.000000")}";

                        //UTM
                        CoordinateSharp.UniversalTransverseMercator? utm = GPX.UTMHelpers.LatLontoUTM(lonLat.lat, lonLat.lon);
                        text += ($"\nUTM: {utm?.LongZone}{utm?.LatZone} {utm?.Easting.ToString("0")} E {utm?.Northing.ToString("0")} N");

                        Show_POI_Dialog msg = new(Platform.CurrentActivity);
                        var result = await msg.ShowPoiDialog("Create POI?", text, positiveText: "YES", negativeText: "NO", initialName: "POI", initialDescription: "");
                        if (result?.Confirmed == true)
                        {
                            Serilog.Log.Debug($"{mapInfo}");

                            GPXDataPOI p = new()
                            {
                                Name = result.Name,
                                Description = result.Description,
                                Symbol = result.Selected?.Symbol,
                                Lat = (decimal)lonLat.lat,
                                Lon = (decimal)lonLat.lon,
                            };

                            var r = await POIDatabase.SavePOIAsync(p);
                            await DisplayMapItems.AddPOIToMapAsync();
                        }

                        return;
                    });
                }

                if (mapInfo.Layer?.Name == null)
                    return;

                if (mapInfo.Layer.Tag == null)
                    return;

                //Simplify
                var layer = mapInfo.Layer;
                var style = mapInfo.Style;

                //POI?
                if (layer.Name == Fragment_Preferences.Layer_Poi && layer.Tag.ToString() == Fragment_Preferences.Layer_Poi && mapInfo != null && mapInfo.WorldPosition != null)
                {
                    Serilog.Log.Debug($"POI Object");
                    
                    // Local copy, because the delayed dialog below must not use the Id field (it can change during the delay).
                    var poiId = Convert.ToInt64(mapInfo?.Feature?["id"]);
                    Id = poiId;
                    Serilog.Log.Debug($"{poiId}");

                    //Delete POI. Deferred, so a DoubleTap on the same POI cancels it and only "Move POI?" is shown.
                    if (args.GestureType == GestureType.SingleTap)
                    {
                        RunAfterSingleTapDelay(async () =>
                        {
                            var text = "Name:\n" + mapInfo?.Feature["name"] + "\n\nDescription:\n" + mapInfo?.Feature["description"] + "\n\nLocation:\n";
                            var lonLat = SphericalMercator.ToLonLat(mapInfo.WorldPosition.X, mapInfo.WorldPosition.Y);
                            text += $"GPS: {lonLat.lat.ToString("0.000000")}, {lonLat.lon.ToString("0.000000")}";
                            CoordinateSharp.UniversalTransverseMercator? utm = GPX.UTMHelpers.LatLontoUTM(lonLat.lat, lonLat.lon);
                            text += ($"\nUTM: {utm?.LongZone}{utm?.LatZone} {utm?.Easting.ToString("0")} E {utm?.Northing.ToString("0")} N");

                            MessageDialog msg = new(Platform.CurrentActivity);
                            var result = await msg.ShowAsync("Delete POI?", text, Android.Resource.Attribute.DialogIcon, false, MessageDialog.MessageResult.Yes, MessageDialog.MessageResult.No);
                            if (result == MessageDialog.MessageResult.Yes)
                            {
                                Serilog.Log.Debug($"Deleting {poiId} from POI DB and MemoryLayer");
                                var r = await POIDatabase.DeletePOIAsync((int)poiId);
                                await DisplayMapItems.AddPOIToMapAsync();
                            }
                        });
                    }
                    //Move / Edit POI
                    if (args.GestureType == GestureType.DoubleTap)
                    {
                        var lonLat = SphericalMercator.ToLonLat(mapInfo.WorldPosition.X, mapInfo.WorldPosition.Y);
                        var text = "Location:\n";
                        text += $"GPS: {lonLat.lat.ToString("0.000000")}, {lonLat.lon.ToString("0.000000")}";
                        CoordinateSharp.UniversalTransverseMercator? utm = GPX.UTMHelpers.LatLontoUTM(lonLat.lat, lonLat.lon);
                        text += ($"\nUTM: {utm?.LongZone}{utm?.LatZone} {utm?.Easting.ToString("0")} E {utm?.Northing.ToString("0")} N");

                        Task.Run(async () =>
                        {
                            try
                            {
                                //Current values, so the dialog starts on them
                                var current = await POIDatabase.GetPOIAsync((int)poiId);

                                Show_POI_Dialog msg = new(Platform.CurrentActivity);
                                var result = await msg.ShowPoiDialog("Move / Edit POI?", text, current?.Symbol, editing: true, positiveText: "MOVE", negativeText: "CANCEL", neutralText: "SAVE", initialName: current?.Name, initialDescription: current?.Description);
                                if (result?.Confirmed == true)
                                {
                                    //MOVE: symbol, Name and Description are all applied when the next tap places the POI
                                    Serilog.Log.Debug($"Moving {poiId} ing POI DB and MemoryLayer");

                                    //null = leave as it is (an empty string for Name / Description clears it)
                                    MovingPOISymbol = (result.KeptCurrent || result.Selected == null) ? null : result.Selected.Symbol;
                                    MovingPOIName = string.Equals(current?.Name ?? "", result.Name, StringComparison.Ordinal) ? null : result.Name;
                                    MovingPOIDescription = string.Equals(current?.Description ?? "", result.Description, StringComparison.Ordinal) ? null : result.Description;
                                    MovingPOI = poiId;
                                }
                                else if (result?.Saved == true)
                                {
                                    //SAVE: update symbol, Name and Description only, no Move sequence. Nothing to do if unchanged.
                                    if (current != null)
                                    {
                                        bool changed = false;

                                        if (!string.Equals(current.Name ?? "", result.Name, StringComparison.Ordinal))
                                        {
                                            current.Name = result.Name;
                                            changed = true;
                                        }

                                        if (!string.Equals(current.Description ?? "", result.Description, StringComparison.Ordinal))
                                        {
                                            current.Description = result.Description;
                                            changed = true;
                                        }

                                        if (!result.KeptCurrent && result.Selected != null
                                            && !string.Equals(current.Symbol, result.Selected.Symbol, StringComparison.OrdinalIgnoreCase))
                                        {
                                            current.Symbol = result.Selected.Symbol;
                                            changed = true;
                                        }

                                        if (changed)
                                        {
                                            _ = await POIDatabase.SavePOIAsync(current);
                                            await DisplayMapItems.AddPOIToMapAsync();
                                        }
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                Serilog.Log.Fatal(ex, $"Fragment_map - Move / Edit POI dialog");
                            }
                        });
                    }
                }

                //Track?
                if (layer.Tag.ToString() == Fragment_Preferences.Layer_Track ||
                    layer.Tag.ToString() == Fragment_Preferences.Layer_Route)
                {
                    var activity = (FragmentActivity?)Platform.CurrentActivity;
                    Id = 0;
                    long i = 0;
                    bool success = long.TryParse(layer.Name.Split('|')[1], out i);
                    if (success)
                    {
                        Id = i;
                    }

                    //Remove the old fragment, before creating a new one. Maybe replace this with update, instead of delete and create... /**/
                    var fragment = activity?.SupportFragmentManager.FindFragmentByTag("Fragment_posinfo");
                    if (fragment != null)
                    {
                        activity?.SupportFragmentManager.BeginTransaction()
                            .Remove(fragment)
                            .Commit();
                        activity?.SupportFragmentManager.ExecutePendingTransactions();
                    }

                    //Create fragment
                    activity?.SupportFragmentManager.BeginTransaction()
                        .Add(Resource.Id.fragment_container, new Fragment_posinfo(), "Fragment_posinfo")
                        .Commit();
                    activity?.SupportFragmentManager.ExecutePendingTransactions();

                    //Show fragment
                    var frag = activity?.SupportFragmentManager?.FindFragmentByTag("Fragment_posinfo");
                    if (frag != null)
                    {
                        activity?.SupportFragmentManager.BeginTransaction()
                            .Show(frag)
                            .Commit();
                        activity?.SupportFragmentManager.ExecutePendingTransactions();
                    }
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Fatal(ex, $"Fragment_map - MapInfo()");
            }
        }

        /**///Disabled on 261105 - Used?
        /*
        public Func<IFeature?, string> FeatureToText { get; set; } = (f) =>
        {
            if (f is null) return string.Empty;

            var result = new StringBuilder();
            foreach (var field in f.Fields)
            {
                result.Append($"{field}: {f[field]} - ");
            }
            result.Remove(result.Length - 2, 2);
            return result.ToString();
        };
        */

        public static Position? GetMapPressedCoordinates()
        {
            return MapPressed;
        }

        public static long? GetId()
        {
            return Id;
        }
    }
}