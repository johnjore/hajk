using GPXUtils;
using hajk.Data;
using hajk.Fragments;
using hajk.GPX;
using hajk.Models;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Nts.Extensions;
using Mapsui.Projections;
using Mapsui.Rendering.Skia;
using Mapsui.Styles;
using Mapsui.Tiling.Layers;
using NetTopologySuite.Geometries;
using SharpGPX;
using SharpGPX.GPX1_1;

namespace hajk
{
    /// <summary>
    /// Static utility class for displaying POIs, routes, and tracks on the map.
    /// </summary>
    internal static class DisplayMapItems
    {
        //Workaround for https://github.com/Mapsui/Mapsui/issues/3048: the extent must be at least this big
        private const double MinimumExtentMeters = 1500;
        /// <summary>
        /// The height in pixels of a thumbnail. It follows the shorter screen dimension so the thumbnail fits in both orientations.
        /// The route and track lists reserve this height, so a row does not change size when its thumbnail has loaded.
        /// </summary>
        internal static int ThumbnailViewportHeight => GetThumbnailHeightPixels();
        private const int LayerBusyPollMilliseconds = 10;
        private static readonly TimeSpan LayerBusyTimeout = TimeSpan.FromSeconds(10);

        //The POIs are replaced as a whole. Two replacements at the same time would leave two POI layers on the map
        private static readonly SemaphoreSlim PoiLayerLock = new(1, 1);

        //The width of a thumbnail if the width of the screen is not known
        private const int DefaultThumbnailWidthPixels = 1080;
        private const string ThumbnailCrs = "EPSG:3857";

        //Map resolution limits for when the route and track symbols are visible
        private const float MarkerMaxVisible = 2.0f;
        private const float WaypointMaxVisible = 1.5f;

        /// <summary>
        /// Shows the POIs in the database on the map, as a MemoryLayer that replaces the one that is on the map.
        /// </summary>
        public static async Task AddPOIToMapAsync()
        {
            try
            {
                //One at a time, or each one would add its own layer
                await PoiLayerLock.WaitAsync();
                try
                {
                    List<GPXDataPOI> pois = await POIDatabase.GetAllPOIsAsync();

                    //Wait first and replace last, so the POIs are on the map until the new ones are ready
                    await WaitForLayersAsync(Fragment_map.Map);

                    //Remove the old layer, or deleted POIs stay on the map when there are none left
                    foreach (ILayer layer in Fragment_map.Map.Layers.FindLayer(Fragment_Preferences.Layer_Poi).ToList())
                    {
                        Fragment_map.Map.Layers.Remove(layer);
                    }

                    if (pois.Count == 0)
                    {
                        return;
                    }

                    Fragment_map.Map.Layers.Add(new MemoryLayer
                    {
                        Name = Fragment_Preferences.Layer_Poi,
                        Tag = Fragment_Preferences.Layer_Poi,
                        Enabled = true,
                        Features = ConvertListToFeatures(pois),
                        Style = new SymbolStyle { Enabled = false },
                    });
                }
                finally
                {
                    PoiLayerLock.Release();
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "DisplayMapItems - AddPOIToMapAsync");
            }
        }

        /// <summary>
        /// Adds a GPX route or track to the map, optionally updating the menu and zooming to it.
        /// </summary>
        /// <param name="name">The name of the layer, "name|id". A route or track that has a layer with this name on the map is not added again</param>
        public static void AddRouteTrackToMap(GPXDataRouteTrack routeTrack, bool updateMenu, string name, bool zoomAndCenter)
        {
            try
            {
                bool alreadyOnMap = Fragment_map.Map.Layers.Any(layer => layer.Name == name);

                //The GPX is also needed to zoom, even if the layer is on the map already
                if (!alreadyOnMap || zoomAndCenter)
                {
                    GpxClass? gpx = LoadOptimizedGpx(routeTrack);

                    if (gpx != null && !alreadyOnMap)
                    {
                        MemoryLayer? layer = CreateLayer(gpx, routeTrack.GPXType, routeTrack.LineColor);
                        if (layer == null)
                        {
                            return;
                        }

                        layer.Enabled = true;
                        layer.Tag = routeTrack.GPXType == GPXType.Route ? Fragment_Preferences.Layer_Route : Fragment_Preferences.Layer_Track;
                        layer.Name = name;
                        Fragment_map.Map.Layers.Add(layer);
                    }

                    if (gpx != null && zoomAndCenter)
                    {
                        ZoomToGpx(gpx);
                    }
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "DisplayMapItems - AddRouteTrackToMap()");
            }

            try
            {
                if (updateMenu && Platform.CurrentActivity != null)
                {
                    var toolbar = Platform.CurrentActivity.FindViewById<AndroidX.AppCompat.Widget.Toolbar>(Resource.Id.toolbar);
                    toolbar?.Menu?.FindItem(Resource.Id.action_clearmap)?.SetEnabled(true);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "DisplayMapItems - AddRouteTrackToMap() - Menu Update");
            }
        }

        /// <summary>
        /// Loads and displays all saved tracks on the map.
        /// </summary>
        public static async Task AddAllTracksToMapAsync()
        {
            try
            {
                List<GPXDataRouteTrack> tracks = await RouteDatabase.GetTracksAsync();

                foreach (GPXDataRouteTrack track in tracks)
                {
                    AddRouteTrackToMap(track, false, $"{track.Name}|{track.Id}", false);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "DisplayMapItems - AddAllTracksToMapAsync()");
            }
        }

        /// <summary>
        /// Creates a map thumbnail for a given route or track.
        /// The thumbnail is rendered by a map of its own, with only the tiles and the route or track on it. It uses the tile source of the
        /// map on the screen, so it has the same tiles and the same offline cache, and the map on the screen is never touched.
        /// </summary>
        /// <returns>The thumbnail as a Base64 string, or <c>null</c> if it could not be created.</returns>
        public static async Task<string?> CreateThumbnailAsync(GPXType? gpxType, GpxClass? gpx, string? lineColor = null)
        {
            if (gpx == null)
            {
                return null;
            }

            boundsType? bounds = gpx.GetBounds();
            if (bounds == null)
            {
                Serilog.Log.Information("DisplayMapItems - The GPX has no bounds, no thumbnail created");
                return null;
            }

            Mapsui.Map? map = null;
            TileLayer? tileLayer = null;
            MemoryLayer? routeLayer = null;

            try
            {
                routeLayer = CreateLayer(GPXOptimize.Optimize(gpx), gpxType, lineColor);
                if (routeLayer == null)
                {
                    return null;
                }

                routeLayer.Enabled = true;

                map = new Mapsui.Map { CRS = ThumbnailCrs };

                //No scale bar and no performance widget in the thumbnail
                map.Widgets.Clear();

                //The tiles first, so the route or track is drawn on top of them
                tileLayer = CreateThumbnailTileLayer();
                if (tileLayer != null)
                {
                    map.Layers.Add(tileLayer);
                }

                map.Layers.Add(routeLayer);

                string credits = tileLayer == null ? string.Empty : MapAttribution.GetCreditsText(TileCache.ResolveBrowseTileServer().SourceName);
                return AddCredits(await RenderThumbnailAsync(map, bounds), credits);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "DisplayMapItems - CreateThumbnailAsync");
                return null;
            }
            finally
            {
                //The map first, as it still uses the layers. The tile source belongs to the map on the screen and stays
                map?.Dispose();
                tileLayer?.Dispose();
                routeLayer?.Dispose();
            }
        }

        /// <summary>Writes the credits of the map in the bottom right corner of the image, as the tile providers require.</summary>
        /// <returns>The image as a Base64 string.</returns>
        private static string AddCredits(byte[] image, string credits)
        {
            if (credits.Length == 0)
            {
                return Convert.ToBase64String(image);
            }

            using var options = new Android.Graphics.BitmapFactory.Options { InMutable = true };
            using var bitmap = Android.Graphics.BitmapFactory.DecodeByteArray(image, 0, image.Length, options)
                ?? throw new InvalidOperationException("The thumbnail could not be decoded");
            using var canvas = new Android.Graphics.Canvas(bitmap);
            using var paint = new Android.Graphics.Paint(Android.Graphics.PaintFlags.AntiAlias)
            {
                Color = Android.Graphics.Color.Black,
                TextAlign = Android.Graphics.Paint.Align.Right,
            };

            float density = Platform.AppContext.Resources?.DisplayMetrics?.Density ?? 1;
            float margin = 4 * density;
            paint.TextSize = 9 * density;

            //Smaller if the credits are wider than the image
            float width = paint.MeasureText(credits);
            if (width > bitmap.Width - 2 * margin)
            {
                paint.TextSize *= (bitmap.Width - 2 * margin) / width;
            }

            //A white glow, so the text can be read on a dark map
            paint.SetShadowLayer(2 * density, 0, 0, Android.Graphics.Color.White);
            canvas.DrawText(credits, bitmap.Width - margin, bitmap.Height - margin, paint);

            using var output = new MemoryStream();
            bitmap.Compress(Android.Graphics.Bitmap.CompressFormat.Png!, 100, output);
            return Convert.ToBase64String(output.ToArray());
        }

        /// <summary>
        /// A tile layer for the thumbnail map, that uses the tile source of the map on the screen.
        /// </summary>
        /// <returns>The tile layer, or <c>null</c> if the map on the screen has none</returns>
        private static TileLayer? CreateThumbnailTileLayer()
        {
            TileLayer? visibleTileLayer = Fragment_map.Map.Layers.FindLayer(Fragment_Preferences.TileLayerName).OfType<TileLayer>().FirstOrDefault();
            if (visibleTileLayer == null)
            {
                Serilog.Log.Warning("DisplayMapItems - The map has no tile layer, the thumbnail only has the route or track");
                return null;
            }

            return new TileLayer(visibleTileLayer.TileSource)
            {
                Name = Fragment_Preferences.TileLayerName,
            };
        }

        public static IStyle? CreateStyle(string? colour)
        {
            if (colour == null)
            {
                Serilog.Log.Error("DisplayMapItems - Do not call CreateStyle without a 'colour'");
                return null;
            }

            return new VectorStyle
            {
                Fill = null,
                Outline = null,
                Line = new Pen
                {
                    Color = ToMapColor(colour),
                    Width = 4,
                    PenStyle = PenStyle.Solid
                }
            };
        }

        /// <summary>
        /// Converts a line colour name (see <see cref="RouteTrackColors"/>) to a Mapsui colour.
        /// </summary>
        private static Mapsui.Styles.Color ToMapColor(string colour)
        {
            //Mapsui does not know two of the Garmin names, and throws for a name it does not know
            return colour switch
            {
                "DarkYellow" => Mapsui.Styles.Color.DarkGoldenRod,
                "Transparent" => Mapsui.Styles.Color.Transparent,
                _ => Mapsui.Styles.Color.FromString(colour),
            };
        }

        /// <summary>
        /// Zooms the thumbnail map to the extent of the GPX, waits for the tiles and the symbols, then renders the map to an image.
        /// </summary>
        private static async Task<byte[]> RenderThumbnailAsync(Mapsui.Map map, boundsType bounds)
        {
            map.Navigator.SetSize(GetThumbnailWidthPixels(), ThumbnailViewportHeight);

            var (minX, minY) = SphericalMercator.FromLonLat((double)bounds.minlon, (double)bounds.minlat);
            var (maxX, maxY) = SphericalMercator.FromLonLat((double)bounds.maxlon, (double)bounds.maxlat);
            (minX, maxX) = ExpandToMinimumExtent(minX, maxX);
            (minY, maxY) = ExpandToMinimumExtent(minY, maxY);

            map.Navigator.ZoomToBox(new MRect(minX, minY, maxX, maxY), MBoxFit.Fit);

            //A map of its own has not loaded the images of the symbols (the arrows and the end markers) yet
            await map.RenderService.ImageSourceCache.FetchAllImageDataAsync(Mapsui.Styles.Image.SourceToSourceId);

            //The tiles. The tile server can be slow or not reachable, so how long to wait is limited
            try
            {
                await map.RefreshDataAsync().WaitAsync(LayerBusyTimeout);
            }
            catch (TimeoutException)
            {
                Serilog.Log.Information("DisplayMapItems - Not all tiles arrived in time for the thumbnail");
            }

            await WaitForLayersAsync(map);

            var renderer = new MapRenderer();
            using var bitmap = renderer.RenderToBitmapStream(map);
            bitmap.Position = 0;

            return bitmap.ToArray();
        }

        /// <summary>
        /// The width of the screen in pixels, which is the width of a thumbnail.
        /// </summary>
        private static int GetThumbnailWidthPixels()
        {
            Android.Content.Res.Resources? resources = Platform.CurrentActivity?.Resources ?? Android.App.Application.Context.Resources;

            return resources?.DisplayMetrics?.WidthPixels ?? DefaultThumbnailWidthPixels;
        }

        /// <summary>
        /// Uses the shorter screen dimension as the thumbnail height, keeping the image within the available screen height in landscape.
        /// </summary>
        private static int GetThumbnailHeightPixels()
        {
            Android.Content.Res.Resources? resources = Platform.CurrentActivity?.Resources ?? Android.App.Application.Context.Resources;
            Android.Util.DisplayMetrics? metrics = resources?.DisplayMetrics;

            return metrics == null ? DefaultThumbnailWidthPixels : Math.Min(metrics.WidthPixels, metrics.HeightPixels);
        }

        /// <summary>
        /// Calculates the display height for a thumbnail at the measured view width, preserving the rendered image's aspect ratio.
        /// </summary>
        internal static int ThumbnailHeightForWidth(int widthPixels)
        {
            if (widthPixels <= 0)
            {
                return ThumbnailViewportHeight;
            }

            return Math.Max(1, (int)Math.Round(widthPixels * (double)ThumbnailViewportHeight / GetThumbnailWidthPixels()));
        }

        private static (double Min, double Max) ExpandToMinimumExtent(double min, double max)
        {
            double extent = Math.Abs(max - min);
            if (extent >= MinimumExtentMeters)
            {
                return (min, max);
            }

            double adjustment = (MinimumExtentMeters - extent) / 2.0;

            return min > max ? (min + adjustment, max - adjustment) : (min - adjustment, max + adjustment);
        }

        /// <summary>
        /// Zooms the map to the extent of a GPX, so that all of it is shown.
        /// </summary>
        public static void ZoomToGpx(GpxClass gpx)
        {
            boundsType? bounds = gpx.GetBounds();
            if (bounds == null)
            {
                return;
            }

            var (minX, minY) = SphericalMercator.FromLonLat((double)bounds.minlon, (double)bounds.minlat);
            var (maxX, maxY) = SphericalMercator.FromLonLat((double)bounds.maxlon, (double)bounds.maxlat);
            Fragment_map.MapControl?.Map.Navigator.ZoomToBox(new MRect(minX, minY, maxX, maxY), MBoxFit.Fit);
        }

        /// <summary>
        /// Centers the map on a position, at the highest zoom level of the map.
        /// </summary>
        public static void ZoomToMaximum(double latitude, double longitude)
        {
            var navigator = Fragment_map.MapControl?.Map.Navigator;
            if (navigator == null || navigator.Resolutions.Count == 0)
            {
                return;
            }

            //The resolutions are the zoom levels of the tile layer. The smallest is the highest zoom level
            var (x, y) = SphericalMercator.FromLonLat(longitude, latitude);
            navigator.CenterOnAndZoomTo(new MPoint(x, y), navigator.Resolutions.Min());
        }

        /// <summary>
        /// Waits until no layer of the map is busy, for at most <see cref="LayerBusyTimeout"/>. The UI thread is not blocked.
        /// </summary>
        /// <exception cref="OperationCanceledException">If <paramref name="cancellationToken"/> is cancelled while waiting</exception>
        internal static async Task WaitForLayersAsync(Mapsui.Map map, CancellationToken cancellationToken = default)
        {
            DateTime deadline = DateTime.UtcNow + LayerBusyTimeout;

            foreach (ILayer layer in map.Layers.ToList())
            {
                while (layer.Busy)
                {
                    if (DateTime.UtcNow > deadline)
                    {
                        Serilog.Log.Information("DisplayMapItems - Layer '{Layer}' is still busy after {Timeout}, continuing anyway", layer.Name, LayerBusyTimeout);
                        return;
                    }

                    await Task.Delay(LayerBusyPollMilliseconds, cancellationToken);
                }
            }
        }

        private static GpxClass? LoadOptimizedGpx(GPXDataRouteTrack routeTrack)
        {
            if (string.IsNullOrEmpty(routeTrack.GPX))
            {
                Serilog.Log.Error("DisplayMapItems - Route or track {Id} has no GPX data", routeTrack.Id);
                return null;
            }

            //Parsed here, so nothing else uses it and it can be optimized without making a copy
            GpxClass gpx = GpxClass.FromXml(routeTrack.GPX);
            GPXOptimize.OptimizeInPlace(gpx);

            return gpx;
        }

        internal static MemoryLayer? CreateEditorLayer(GPXDataRouteTrack routeTrack, string? lineColor = null)
        {
            return CreateLayer(LoadOptimizedGpx(routeTrack), routeTrack.GPXType, lineColor ?? routeTrack.LineColor);
        }

        /// <summary>Replaces the displayed map layer for an edited route or track, if it is currently on the map.</summary>
        internal static void RefreshRouteTrackOnMap(GPXDataRouteTrack routeTrack)
        {
            string idSuffix = "|" + routeTrack.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            List<ILayer> existingLayers = Fragment_map.Map.Layers
                .Where(layer => layer.Name?.EndsWith(idSuffix, StringComparison.Ordinal) == true).ToList();

            if (existingLayers.Count == 0)
            {
                return;
            }

            foreach (ILayer layer in existingLayers)
            {
                Fragment_map.Map.Layers.Remove(layer);
            }

            AddRouteTrackToMap(routeTrack, false, $"{routeTrack.Name}|{routeTrack.Id}", false);
        }

        private static MemoryLayer? CreateLayer(GpxClass? gpx, GPXType? gpxType, string? lineColor)
        {
            switch (gpxType)
            {
                case GPXType.Track:
                    //All segments are drawn as one line
                    Coordinate[]? trackCoordinates = gpx?.Tracks.FirstOrDefault()?.trkseg.SelectMany(segment => segment.trkpt).Select(ToMercator).ToArray();
                    string trackColor = lineColor ?? RouteTrackColors.DefaultFor(GPXType.Track);
                    return CreateRouteTrackLayer(trackCoordinates, ToMapColor(trackColor), CreateStyle(trackColor));
                case GPXType.Route:
                    Coordinate[]? routeCoordinates = gpx?.Routes.FirstOrDefault()?.rtept.Select(ToMercator).ToArray();
                    string routeColor = lineColor ?? RouteTrackColors.DefaultFor(GPXType.Route);
                    return CreateRouteTrackLayer(routeCoordinates, ToMapColor(routeColor), CreateStyle(routeColor));
                default:
                    Serilog.Log.Error("DisplayMapItems - GPXType not supported: {GpxType}", gpxType);
                    return null;
            }
        }

        private static Coordinate ToMercator(wptType point)
        {
            return new Coordinate(SphericalMercator.FromLonLat((double)point.lon, (double)point.lat).ToCoordinate());
        }

        private static MemoryLayer? CreateRouteTrackLayer(Coordinate[]? coords, Mapsui.Styles.Color color, IStyle? style = null)
        {
            if (coords == null || coords.Length < 1)
            {
                return null;
            }

            var features = new List<IFeature>();

            try
            {
                //Lines between each waypoint
                var geometryFactory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(srid: 4326);
                LineString lineString = geometryFactory.CreateLineString(coords);

                features.Add(new GeometryFeature { Geometry = lineString });
                features.Add(CreateEndMarker(lineString.EndPoint, Mapsui.Styles.Color.Red));
                features.Add(CreateEndMarker(lineString.StartPoint, Mapsui.Styles.Color.Green));

                //Add arrow halfway between waypoints and highlight routing points
                var positionHandler = new PositionHandler();

                for (int i = 0; i < coords.Length - 1; i++)
                {
                    Coordinate current = coords[i];
                    Coordinate next = coords[i + 1];

                    //Quarter point on line for arrow
                    MPoint quarter = Utils.Misc.CalculateQuarter(current.Y, current.X, next.Y, next.X);

                    var arrow = new PointFeature(new MPoint(quarter));
                    arrow.Styles.Add(new ImageStyle
                    {
                        Image = "embedded://hajk.Images.Arrow-up.png",
                        SymbolScale = 0.3f,
                        MaxVisible = MarkerMaxVisible,
                        MinVisible = 0.0f,
                        RotateWithMap = true,
                        SymbolRotation = positionHandler.CalculateProjectedBearing(current.X, current.Y, next.X, next.Y),
                        Offset = new Offset(0, 0),
                    });
                    features.Add(arrow);

                    //Waypoints
                    var waypoint = new GeometryFeature { Geometry = current.ToPoint() };
                    waypoint.Styles.Add(new SymbolStyle
                    {
                        SymbolScale = 0.7f,
                        MaxVisible = WaypointMaxVisible,
                        MinVisible = 0.0f,
                        RotateWithMap = true,
                        SymbolRotation = 0,
                        SymbolType = SymbolType.Ellipse,
                        Fill = new Mapsui.Styles.Brush { FillStyle = FillStyle.Hollow, Color = Mapsui.Styles.Color.Transparent, Background = Mapsui.Styles.Color.Transparent },
                        Outline = new Pen { Color = color, Width = 1.5f },
                    });
                    features.Add(waypoint);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "DisplayMapItems - CreateRouteTrackLayer()");
            }

            return new MemoryLayer
            {
                Features = features,
                Style = style
            };
        }

        private static GeometryFeature CreateEndMarker(Geometry geometry, Mapsui.Styles.Color color)
        {
            var feature = new GeometryFeature { Geometry = geometry };
            feature.Styles.Add(new SymbolStyle
            {
                SymbolScale = 1.5f,
                MaxVisible = MarkerMaxVisible,
                MinVisible = 0.0f,
                RotateWithMap = true,
                SymbolType = SymbolType.Ellipse,
                Fill = new Mapsui.Styles.Brush { FillStyle = FillStyle.Cross, Color = color, Background = Mapsui.Styles.Color.Transparent },
                Outline = new Pen { Color = color, Width = 1.5f }
            });

            return feature;
        }

        private static List<IFeature> ConvertListToFeatures(List<GPXDataPOI>? pois)
        {
            if (pois == null || pois.Count == 0)
            {
                return [];
            }

            var features = new List<IFeature>();

            foreach (GPXDataPOI poi in pois)
            {
                var mpoint = SphericalMercator.FromLonLat((double)poi.Lon, (double)poi.Lat).ToMPoint();
                var feature = new PointFeature(mpoint);
                feature["name"] = poi.Name;
                feature["description"] = poi.Description;
                feature["id"] = poi.Id;

                //Icon and style
                feature.Styles.Add(new ImageStyle
                {
                    SymbolScale = 1.0f,
                    RotateWithMap = true,
                    Image = "embedded://" + POISymbols.GetIcon(poi.Symbol),
                    MaxVisible = 30.0f,
                    MinVisible = 0.0f,
                });

                features.Add(feature);
            }

            return features;
        }
    }
}
