using Android.App;
using Android.Content;
using Android.Text;
using Android.Views;
using Android.Widget;
using AndroidX.Fragment.App;
using GPXUtils;
using hajk.Data;
using hajk.Fragments;
using hajk.Models;
using Serilog;
using SharpGPX;
using SharpGPX.Extensions.Garmin;
using SharpGPX.GPX1_1;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace hajk
{
    /// <summary>
    /// Imports routes, tracks and POIs from GPX files, and keeps imported routes and tracks up to date
    /// (elevation, offline maps, travel time, difficulty and thumbnail).
    /// </summary>
    public static class GpxImporter
    {
        private const string GpxNamespace10 = "http://www.topografix.com/GPX/1/0";
        private const string GpxNamespace11 = "http://www.topografix.com/GPX/1/1";

        //Elevation used for positions where the elevation is not known
        private const double MissingElevation = -99999;

        /// <summary>The distance and the positions of a route or track. Positions include the extra points added for the elevation lookup.</summary>
        private sealed record ParsedRoute(float DistanceMeters, List<Position> Positions);

        #region Entry points

        /// <summary>
        /// Asks for one or more GPX files, validates them, and imports the contents the user confirms.
        /// </summary>
        public static async Task ImportFromFilePickerAsync()
        {
            try
            {
                GpxClass? gpx = await PickGpxAsync();
                if (gpx == null)
                {
                    return;
                }

                bool downloadOfflineMap = await AskDownloadOfflineMapAsync(gpx);

                //Importing is CPU heavy, so keep it off the UI thread
                await Task.Run(() => ImportAsync(gpx, downloadOfflineMap));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "GpxImporter - ImportFromFilePickerAsync()");
                ShowToast(Platform.AppContext.GetString(Resource.String.failed_to_import_gpx));
            }
        }

        /// <summary>
        /// Imports the GPX file another app has asked us to open (a VIEW intent with a content:// address).
        /// </summary>
        public static async Task ImportFromIntentAsync(Intent? intent)
        {
            try
            {
                if (intent == null || intent.Action != Intent.ActionView || intent.Scheme != ContentResolver.SchemeContent ||
                    intent.Type == null || intent.Data?.Path == null || string.IsNullOrEmpty(intent.DataString))
                {
                    return;
                }

                Android.Net.Uri uri = intent.Data;
                Log.Debug("GpxImporter - Content intent detected: {Action} : {Data} : {Type} : {Path}", intent.Action, intent.DataString, intent.Type, uri.Path);

                string? contents = await ReadContentAsync(uri);
                if (string.IsNullOrEmpty(contents))
                {
                    Log.Error("GpxImporter - The content of '{Uri}' is empty or could not be read", uri);
                    return;
                }

                string fileName = uri.LastPathSegment ?? Platform.AppContext.GetString(Resource.String.gpx_file);
                GpxClass? gpx = await Task.Run(() => ParseGpx(contents));
                if (gpx == null)
                {
                    await ShowMessageAsync($"'{fileName}'", Platform.AppContext.GetString(Resource.String.invalid_gpx_file));
                    return;
                }

                GpxClass? selected = await ConfirmImportAsync(fileName, gpx);
                if (selected == null)
                {
                    return;
                }

                bool downloadOfflineMap = await AskDownloadOfflineMapAsync(selected);
                await Task.Run(() => ImportAsync(selected, downloadOfflineMap));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "GpxImporter - ImportFromIntentAsync()");
                ShowToast(Platform.AppContext.GetString(Resource.String.failed_to_import_gpx));
            }
        }

        #endregion

        #region Reading and validating files

        /// <summary>
        /// Lets the user pick GPX files, and asks for each valid one whether to import it.
        /// </summary>
        /// <returns>The confirmed routes, tracks and POIs of all files, or <c>null</c> if there is nothing to import.</returns>
        private static async Task<GpxClass?> PickGpxAsync()
        {
            var options = new PickOptions()
            {
                PickerTitle = Platform.AppContext.GetString(Resource.String.select_gpx_file_to_import),
                FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
                {
                    { DevicePlatform.Android, new[] { "application/gpx", "application/gpx+xml", "application/octet-stream" } }
                })
            };

            IEnumerable<FileResult>? files = await FilePicker.PickMultipleAsync(options);
            if (files == null || !files.Any())
            {
                Log.Information("GpxImporter - No files selected");
                return null;
            }

            var selected = new GpxClass();

            foreach (FileResult file in files)
            {
                GpxClass? gpx = await ReadGpxAsync(file);
                if (gpx == null)
                {
                    await ShowMessageAsync($"'{file.FileName}'", Platform.AppContext.GetString(Resource.String.invalid_gpx_file));
                    continue;
                }

                GpxClass? confirmed = await ConfirmImportAsync(file.FileName, gpx);
                if (confirmed != null)
                {
                    Merge(selected, confirmed);
                }
            }

            //The user could have declined everything
            return HasContent(selected) ? selected : null;
        }

        private static async Task<GpxClass?> ReadGpxAsync(FileResult file)
        {
            try
            {
                using Stream stream = await file.OpenReadAsync();
                using var reader = new StreamReader(stream);
                string contents = await reader.ReadToEndAsync();

                //Parsing a large file takes seconds, so keep it off the UI thread
                return await Task.Run(() => ParseGpx(contents));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "GpxImporter - Failed to read '{FileName}'", file.FileName);
                return null;
            }
        }

        private static async Task<string?> ReadContentAsync(Android.Net.Uri uri)
        {
            Context context = Platform.CurrentActivity ?? Platform.AppContext;

            using Stream? stream = context.ContentResolver?.OpenInputStream(uri);
            if (stream == null)
            {
                return null;
            }

            using var reader = new StreamReader(stream);
            return await reader.ReadToEndAsync();
        }

        /// <summary>
        /// Parses the contents of a GPX file.
        /// </summary>
        /// <returns>The parsed file, or <c>null</c> if the contents are not a valid GPX file.</returns>
        private static GpxClass? ParseGpx(string? contents)
        {
            if (string.IsNullOrWhiteSpace(contents) || !HasGpxNamespace(contents))
            {
                return null;
            }

            try
            {
                return GpxClass.FromXml(contents);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "GpxImporter - The contents have a GPX namespace, but could not be parsed");
                return null;
            }
        }

        /// <summary>
        /// Checks that the contents are XML with a GPX 1.0 or 1.1 root element, without building a document.
        /// </summary>
        private static bool HasGpxNamespace(string contents)
        {
            try
            {
                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                };

                using var stringReader = new StringReader(contents);
                using XmlReader reader = XmlReader.Create(stringReader, settings);

                return reader.MoveToContent() == XmlNodeType.Element && reader.NamespaceURI is GpxNamespace10 or GpxNamespace11;
            }
            catch (XmlException ex)
            {
                Log.Debug(ex, "GpxImporter - The contents are not valid XML");
                return false;
            }
        }

        private static void Merge(GpxClass target, GpxClass source)
        {
            foreach (rteType route in source.Routes)
            {
                target.Routes.Add(route);
            }

            foreach (trkType track in source.Tracks)
            {
                target.Tracks.Add(track);
            }

            foreach (wptType waypoint in source.Waypoints)
            {
                target.Waypoints.Add(waypoint);
            }
        }

        private static bool HasContent(GpxClass gpx)
        {
            return gpx.Routes.Count > 0 || gpx.Tracks.Count > 0 || gpx.Waypoints.Count > 0;
        }



        #endregion

        #region Dialogs and messages

        /// <summary>
        /// Lets the user choose which routes and tracks to import. POIs are selected as one group.
        /// Every item is selected by default.
        /// </summary>
        private static async Task<GpxClass?> ConfirmImportAsync(string fileName, GpxClass gpx)
        {
            Activity? activity = await MessageDialog.GetUsableActivityAsync(Platform.CurrentActivity);
            if (activity == null)
            {
                Log.Error("GpxImporter - No usable activity to show the import selection for '{FileName}'", fileName);
                return null;
            }

            var completion = new TaskCompletionSource<GpxClass?>(TaskCreationOptions.RunContinuationsAsynchronously);

            MainThread.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    var content = new LinearLayout(activity)
                    {
                        Orientation = Orientation.Vertical,
                    };
                    int padding = ToPixels(activity, 20);
                    content.SetPadding(padding, ToPixels(activity, 12), padding, ToPixels(activity, 8));

                    var scrollView = new Android.Widget.ScrollView(activity);
                    scrollView.AddView(content, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

                    var routeSelections = new List<(rteType Item, RadioGroup Selection)>();
                    var trackSelections = new List<(trkType Item, RadioGroup Selection)>();
                    RadioGroup? poiSelection = null;

                    AddDescription(content, activity, Platform.AppContext.GetString(Resource.String.choose_routes_tracks_to_import));

                    foreach (rteType route in gpx.Routes)
                    {
                        RadioGroup selection = AddSelectionRow(content, activity, string.Format(Platform.AppContext.GetString(Resource.String.route_label), DisplayName(route.name)));
                        routeSelections.Add((route, selection));
                    }

                    foreach (trkType track in gpx.Tracks)
                    {
                        RadioGroup selection = AddSelectionRow(content, activity, string.Format(Platform.AppContext.GetString(Resource.String.track_label), DisplayName(track.name)));
                        trackSelections.Add((track, selection));
                    }

                    if (gpx.Waypoints.Count > 0)
                    {
                        string label = gpx.Waypoints.Count == 1 ? Platform.AppContext.GetString(Resource.String.one_poi) : string.Format(Platform.AppContext.GetString(Resource.String.many_pois), gpx.Waypoints.Count);
                        poiSelection = AddSelectionRow(content, activity, string.Format(Platform.AppContext.GetString(Resource.String.all_items), label));
                    }

                    var builder = new AlertDialog.Builder(activity);
                    builder.SetTitle($"'{fileName}'");
                    builder.SetView(scrollView);
                    builder.SetCancelable(false);
                    builder.SetPositiveButton(Platform.AppContext.GetString(Resource.String.import_gpx), (_, _) =>
                    {
                        var selected = new GpxClass();

                        foreach ((rteType item, RadioGroup selection) in routeSelections)
                        {
                            if (selection.CheckedRadioButtonId == 1)
                            {
                                selected.Routes.Add(item);
                            }
                        }

                        foreach ((trkType item, RadioGroup selection) in trackSelections)
                        {
                            if (selection.CheckedRadioButtonId == 1)
                            {
                                selected.Tracks.Add(item);
                            }
                        }

                        if (poiSelection?.CheckedRadioButtonId == 1)
                        {
                            foreach (wptType waypoint in gpx.Waypoints)
                            {
                                selected.Waypoints.Add(waypoint);
                            }
                        }

                        completion.TrySetResult(HasContent(selected) ? selected : null);
                    });
                    builder.SetNegativeButton(Platform.AppContext.GetString(Resource.String.Cancel), (_, _) => completion.TrySetResult(null));

                    AlertDialog? dialog = builder.Create();
                    if (dialog == null)
                    {
                        completion.TrySetResult(null);
                        return;
                    }

                    dialog.DismissEvent += (_, _) => completion.TrySetResult(null);
                    dialog.Show();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "GpxImporter - Failed to show the import selection for '{FileName}'", fileName);
                    completion.TrySetResult(null);
                }
            });

            return await completion.Task;
        }

        private static void AddDescription(LinearLayout content, Context context, string message)
        {
            var description = new TextView(context)
            {
                Text = message,
            };
            content.AddView(description, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                BottomMargin = ToPixels(context, 8),
            });
        }

        private static RadioGroup AddSelectionRow(LinearLayout content, Context context, string label)
        {
            var row = new LinearLayout(context)
            {
                Orientation = Orientation.Horizontal,
            };
            row.SetGravity(GravityFlags.CenterVertical);

            var name = new TextView(context)
            {
                Text = label,
                Ellipsize = TextUtils.TruncateAt.End,
            };
            name.SetMaxLines(1);
            row.AddView(name, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));

            var selection = new RadioGroup(context)
            {
                Orientation = Orientation.Horizontal,
            };
            selection.AddView(new Android.Widget.RadioButton(context) { Text = Platform.AppContext.GetString(Resource.String.yes), Id = 1 });
            selection.AddView(new Android.Widget.RadioButton(context) { Text = Platform.AppContext.GetString(Resource.String.no), Id = 2 });
            selection.Check(1);
            row.AddView(selection, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

            content.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                BottomMargin = ToPixels(context, 4),
            });

            return selection;
        }

        private static string DisplayName(string? name)
        {
            return string.IsNullOrWhiteSpace(name) ? Platform.AppContext.GetString(Resource.String.unnamed) : name;
        }

        private static int ToPixels(Context context, int dp)
        {
            return (int)Android.Util.TypedValue.ApplyDimension(Android.Util.ComplexUnitType.Dip, dp, context.Resources!.DisplayMetrics);
        }

        /// <summary>
        /// Asks if the maps should be downloaded for offline usage. If they should, but the selected map source can't be used for
        /// downloading, the user is told why (once, not for every imported item) and the answer is no.
        /// </summary>
        private static async Task<bool> AskDownloadOfflineMapAsync(GpxClass gpx)
        {
            if (!await AskAsync(Platform.AppContext.GetString(Resource.String.offline_map), Platform.AppContext.GetString(Resource.String.download_map_for_offline_usage_question)))
                return false;

            bool satelliteEnabled = Preferences.Get(SatelliteTileCache.DownloadPreferenceKey, false);
            bool hasRouteOrTrack = gpx.Routes.Any(route => route.rtept.Count >= 2) ||
                gpx.Tracks.Any(track => track.trkseg.Any(segment => segment.trkpt.Count >= 2));
            bool satelliteAvailable = satelliteEnabled && hasRouteOrTrack && SatelliteTileCache.HasMapboxToken;
            bool openStreetMapSelected = TileCache.GetBrowseSourceName().Equals(
                TileCache.OpenStreetMapSourceName, StringComparison.OrdinalIgnoreCase);

            if (openStreetMapSelected)
            {
                if (satelliteAvailable)
                    return true;

                if (satelliteEnabled && hasRouteOrTrack && !SatelliteTileCache.HasMapboxToken)
                {
                    await ShowMessageAsync(
                        Platform.AppContext.GetString(Resource.String.token_required_title),
                        Platform.AppContext.GetString(Resource.String.mapbox_satellite_requires_token));
                    return false;
                }
            }

            // A supported rendered-map source can be downloaded as before. Satellite is an
            // additional route/track source and remains usable when the rendered source is OSM.
            return await TileCache.GetBulkDownloadUrlTemplateAsync() != null || satelliteAvailable;
        }

        private static async Task<bool> AskAsync(string title, string message)
        {
            //Always use the current activity, a cached one could be finishing
            var dialog = new MessageDialog(Platform.CurrentActivity);
            MessageDialog.MessageResult result = await dialog.ShowAsync(title, message, Android.Resource.Attribute.DialogIcon, false, MessageDialog.MessageResult.Yes, MessageDialog.MessageResult.No);

            return result == MessageDialog.MessageResult.Yes;
        }

        private static Task<MessageDialog.MessageResult> ShowMessageAsync(string title, string message)
        {
            var dialog = new MessageDialog(Platform.CurrentActivity);
            return dialog.ShowAsync(title, message, Android.Resource.Attribute.DialogIcon, false, MessageDialog.MessageResult.Ok);
        }

        //Can be called from any thread
        private static void ShowToast(string message)
        {
            Utils.Misc.ShowToast(message, ToastLength.Short);
        }

        #endregion

        #region Importing

        /// <summary>
        /// Imports every route, track and POI in the GPX.
        /// </summary>
        private static async Task ImportAsync(GpxClass gpx, bool downloadOfflineMap)
        {
            try
            {
                foreach (rteType route in gpx.Routes)
                {
                    await ImportItemAsync(route.name, () => AddRouteAsync(route, downloadOfflineMap));
                }

                foreach (trkType track in gpx.Tracks)
                {
                    await ImportItemAsync(track.name, () => AddTrackAsync(track, downloadOfflineMap));
                }

                int failedPois = 0;
                foreach (wptType waypoint in gpx.Waypoints)
                {
                    if (!await AddWayPointAsync(waypoint, downloadOfflineMap))
                    {
                        failedPois++;
                    }
                }

                if (failedPois > 0)
                {
                    ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.failed_to_import_pois), failedPois, gpx.Waypoints.Count));
                }

                //Display imported POIs, regardless of settings. Importing with nothing visible will confuse users
                if (gpx.Waypoints.Count > failedPois)
                {
                    await DisplayMapItems.AddPOIToMapAsync();
                }

                Log.Information("GpxImporter - Done importing all items in the GPX file");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "GpxImporter - ImportAsync()");
                ShowToast(Platform.AppContext.GetString(Resource.String.failed_to_import_gpx));
            }
        }

        private static async Task ImportItemAsync(string? name, Func<Task<bool>> import)
        {
            Log.Information("GpxImporter - Importing '{Name}'", name);

            if (await import())
            {
                Log.Information("GpxImporter - Done importing '{Name}'", name);
                ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.imported_item), name));
            }
            else
            {
                ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.failed_to_import_item), name));
            }
        }

        private static async Task<bool> AddWayPointAsync(wptType waypoint, bool downloadOfflineMap)
        {
            try
            {
                var poi = new GPXDataPOI()
                {
                    Name = waypoint.name,
                    Description = Utilities.HtmlUtils.StripHtml(waypoint.desc),
                    Symbol = waypoint.sym,
                    Lat = waypoint.lat,
                    Lon = waypoint.lon,
                };
                await POIDatabase.SavePOIAsync(poi);

                bool satelliteOnly = SatelliteTileCache.IsSatelliteOnlyOfflineSource;
                if (downloadOfflineMap && !satelliteOnly)
                {
                    var bounds = new boundsType()
                    {
                        minlat = poi.Lat,
                        maxlat = poi.Lat,
                        minlon = poi.Lon,
                        maxlon = poi.Lon,
                    };
                    await DownloadRasterImageMap.DownloadMapAsync(bounds, DownloadRasterImageMap.PoiReferenceId);
                }
                else if (downloadOfflineMap)
                {
                    Log.Information("GpxImporter - Skipping offline POI tile download: OpenStreetMap does not permit bulk downloads and satellite imagery is route/track-only");
                }

                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "GpxImporter - Failed to import POI '{Name}'", waypoint.name);
                return false;
            }
        }

        private static async Task<bool> AddRouteAsync(rteType route, bool downloadOfflineMap)
        {
            try
            {
                //Extract the positions, and add more where the distance between two is too great for the elevation lookup
                ParsedRoute? parsed = Measure(GetRoutePositions(route), densify: true);
                if (parsed == null)
                {
                    return false;
                }

                //Rebuild the route from the positions, as it might contain extensions
                route.rtept.Clear();
                foreach (Position position in parsed.Positions)
                {
                    route.rtept.Add(ToWaypoint(position));
                }

                GpxClass gpx = CreateGpx(route.name, route.desc);
                gpx.Routes.Add(route);

                return await SaveNewAsync(GPXType.Route, route.name, route.desc, gpx, parsed, downloadOfflineMap);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "GpxImporter - Failed to import route '{Name}'", route.name);
                return false;
            }
        }

        private static async Task<bool> AddTrackAsync(trkType track, bool downloadOfflineMap)
        {
            try
            {
                // Measure each segment separately. Joining segments would introduce artificial
                // distance and destroy the gaps that distinguish separate recording sections.
                var allPositions = new List<Position>();
                float totalDistanceMeters = 0;

                foreach (trksegType segment in track.trkseg)
                {
                    List<Position> positions = segment.trkpt.Select(ToPosition).ToList();
                    if (positions.Count == 0)
                    {
                        continue;
                    }

                    bool hasElevation = positions.All(position => position.ElevationSpecified);
                    ParsedRoute? parsed = positions.Count > 1
                        ? Measure(positions, densify: !hasElevation)
                        : null;

                    if (parsed != null)
                    {
                        segment.trkpt.Clear();
                        foreach (Position position in parsed.Positions)
                        {
                            segment.trkpt.Add(ToWaypoint(position));
                        }

                        totalDistanceMeters += parsed.DistanceMeters;
                        allPositions.AddRange(parsed.Positions);
                    }
                    else
                    {
                        // Retain single-point or zero-distance segments without using them
                        // to calculate the track's travelled distance.
                        allPositions.AddRange(positions);
                    }
                }

                if (totalDistanceMeters <= 0 || allPositions.Count <= 1)
                {
                    Log.Information("GpxImporter - Track '{Name}' has no measurable segments", track.name);
                    return false;
                }

                var parsedTrack = new ParsedRoute(totalDistanceMeters, allPositions);
                GpxClass gpx = CreateGpx(track.name, track.desc);
                gpx.Tracks.Add(track);

                return await SaveNewAsync(GPXType.Track, track.name, track.desc, gpx, parsedTrack, downloadOfflineMap);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "GpxImporter - Failed to import track '{Name}'", track.name);
                return false;
            }
        }

        /// <summary>
        /// Saves a new route or track. Ascent/descent, map and thumbnail are added by <see cref="UpdateRouteTrackAsync"/>.
        /// </summary>
        private static async Task<bool> SaveNewAsync(GPXType type, string? name, string? description, GpxClass gpx, ParsedRoute parsed, bool downloadOfflineMap)
        {
            string gpxXml = gpx.ToXml();

            var record = new GPXDataRouteTrack()
            {
                GPXType = type,
                Name = name,
                Distance = parsed.DistanceMeters / 1000,
                Ascent = 0,
                Descent = 0,
                Description = description,
                GPX = gpxXml,
                GPXStartLocation = FormatLocation(parsed.Positions[0]),
                LineColor = GetLineColor(gpxXml, type),
            };
            record.Id = await RouteDatabase.SaveRouteTrackAsync(record);

            //The route or track is saved, so a failed download does not fail the import. The user is told about it there
            if (downloadOfflineMap)
            {
                await UpdateRouteTrackAsync(record.Id);
            }

            RefreshList(type);

            return true;
        }

        /// <summary>
        /// Reads the Garmin GPX extension colour for the route or track. GPX itself has no standard line-colour field.
        /// </summary>
        private static string? GetLineColor(string gpxXml, GPXType type)
        {
            const string GarminExtensionsNamespace = "http://www.garmin.com/xmlschemas/GpxExtensions/v3";

            try
            {
                XDocument document = XDocument.Parse(gpxXml);
                XNamespace garmin = GarminExtensionsNamespace;
                string itemName = type == GPXType.Route ? "rte" : "trk";
                string extensionName = type == GPXType.Route ? "RouteExtension" : "TrackExtension";

                XElement? item = document.Descendants().FirstOrDefault(element => element.Name.LocalName == itemName);
                string? color = item?.Elements()
                    .Where(element => element.Name.LocalName == "extensions")
                    .SelectMany(element => element.Elements(garmin + extensionName))
                    .SelectMany(element => element.Elements(garmin + "DisplayColor"))
                    .Select(element => element.Value.Trim())
                    .FirstOrDefault();

                return RouteTrackColors.Values.FirstOrDefault(value =>
                    string.Equals(value, color, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "GpxImporter - Unable to read the imported {GpxType} line colour", type);
                return null;
            }
        }

        private static GpxClass CreateGpx(string? name, string? description)
        {
            return new GpxClass()
            {
                Metadata = new metadataType()
                {
                    name = name,
                    desc = description,
                },
            };
        }

        #endregion

        #region Updating

        /// <summary>
        /// Downloads the elevation data and map tiles for a route or track, and updates its ascent, descent, travel time,
        /// difficulty and thumbnail. The elevation of a track is only looked up if the track does not have it already.
        /// </summary>
        /// <returns><c>true</c> if the route or track was updated.</returns>
        public static async Task<bool> UpdateRouteTrackAsync(int id)
        {
            GPXDataRouteTrack? record = null;

            try
            {
                record = await RouteDatabase.GetRouteTrackAsync(id);
                if (record?.GPX == null)
                {
                    Log.Error("GpxImporter - Route or track {Id} does not exist, or has no GPX data", id);
                    ShowToast(Platform.AppContext.GetString(Resource.String.unable_to_update_route_track_not_found));
                    return false;
                }

                GpxClass gpx = GpxClass.FromXml(record.GPX);

                boundsType? routeBounds = gpx.GetBounds();
                if (routeBounds == null)
                {
                    Log.Error("GpxImporter - Unable to get the bounds of route or track {Id}", id);
                    ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.unable_to_update_item), record.Name));
                    return false;
                }

                //Download a 10 km buffer around the route/track for the 3D terrain view.
                boundsType tileBounds = ExpandTileBounds(routeBounds);

                //Terrain elevation is required by the 3D viewer even when the GPX already
                //contains recorded elevations. Download DEM coverage independently from
                //the optional lookup used to fill missing GPX point elevations.
                bool lookupElevation = NeedsElevationLookup(record.GPXType, gpx);
                if (!await Elevation.DownloadElevationData(gpx, tileBounds))
                {
                    Log.Warning("GpxImporter - Not all terrain elevation data was downloaded for route or track {Id}", id);
                }

                bool satelliteRequested = Preferences.Get(SatelliteTileCache.DownloadPreferenceKey, false);
                bool satelliteOnly = SatelliteTileCache.IsSatelliteOnlyOfflineSource;
                bool mapDownloaded = true;
                if (satelliteOnly)
                {
                    // OSM's usage policy does not permit bulk downloads. The selected
                    // offline source is therefore Mapbox Satellite for this route/track.
                    Log.Information("GpxImporter - Skipping OpenStreetMap bulk download; Mapbox Satellite is the offline imagery source");
                }
                else
                {
                    mapDownloaded = await DownloadRasterImageMap.DownloadMapAsync(tileBounds, id);
                }

                bool satelliteDownloaded = true;
                if (satelliteRequested)
                {
                    if (!SatelliteTileCache.HasMapboxToken)
                    {
                        satelliteDownloaded = false;
                        Log.Warning("GpxImporter - Mapbox satellite imagery was requested, but the shared Mapbox token is not configured");
                    }
                    else
                    {
                        _ = Progressbar.UpdateProgressBar.CreateGUIAsync(
                            Platform.AppContext.GetString(Resource.String.downloading_satellite_tiles));
                        Progressbar.UpdateProgressBar.MessageBody = string.Format(
                            Platform.AppContext.GetString(Resource.String.satellite_tile_download_progress), 0);
                        try
                        {
                            satelliteDownloaded = await SatelliteTileCache.EnsureRouteTilesAsync(gpx, percent =>
                            {
                                Progressbar.UpdateProgressBar.Progress = percent;
                                Progressbar.UpdateProgressBar.MessageBody = string.Format(
                                    Platform.AppContext.GetString(Resource.String.satellite_tile_download_progress), percent);
                            });
                        }
                        finally
                        {
                            Progressbar.UpdateProgressBar.Dismiss();
                        }
                    }

                    if (!satelliteDownloaded)
                        Log.Warning("GpxImporter - Mapbox satellite imagery is incomplete for route or track {Id}", id);
                }

                //Update with elevation data
                GPXDataRouteTrack current = record;
                if (!await Task.Run(() => UpdateElevation(current, gpx, lookupElevation)))
                {
                    ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.unable_to_update_item), record.Name));
                    return false;
                }

                //Records saved before the start location was stored
                if (string.IsNullOrEmpty(record.GPXStartLocation))
                {
                    wptType? firstPoint = record.GPXType == GPXType.Track
                        ? gpx.Tracks.SelectMany(track => track.trkseg).SelectMany(segment => segment.trkpt).FirstOrDefault()
                        : gpx.Routes.SelectMany(route => route.rtept).FirstOrDefault();
                    if (firstPoint != null)
                    {
                        record.GPXStartLocation = FormatLocation(ToPosition(firstPoint));
                    }
                }

                //Naismith travel time
                (int travelHours, int travelMinutes) = Naismith.CalculateTime(record.Distance, Fragment_Preferences.naismith_speed_kmh, record.Ascent, record.Descent);
                record.NaismithTravelTime = $"{travelHours:D2}:{travelMinutes:D2}";

                //Shenandoah's hiking difficulty
                record.ShenandoahsScale = ShenandoahsHikingDifficulty.CalculateScale(record.Distance, record.Ascent);

                record.GPX = gpx.ToXml();

                //Save now, creating the thumbnail is the part most likely to fail
                await RouteDatabase.SaveRouteTrackAsync(record);

                ShowToast(Platform.AppContext.GetString(Resource.String.creating_new_overview_image));
                string? thumbnail = await DisplayMapItems.CreateThumbnailAsync(record.GPXType, gpx, record.LineColor);
                if (thumbnail != null)
                {
                    record.ImageBase64String = thumbnail;
                    await RouteDatabase.SaveRouteTrackAsync(record);
                }

                if (satelliteOnly && !satelliteDownloaded)
                    ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.finished_item_incomplete_satellite_only), record.Name));
                else if (satelliteOnly)
                    ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.finished_satellite_only_item), record.Name));
                else if (!mapDownloaded)
                    ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.finished_item_incomplete_tiles), record.Name));
                else if (!satelliteDownloaded)
                    ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.finished_item_incomplete_satellite_tiles), record.Name));
                else
                    ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.finished_downloads_for_item), record.Name));
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "GpxImporter - Failed to update route or track {Id}", id);
                ShowToast(string.Format(Platform.AppContext.GetString(Resource.String.failed_to_update_item), record?.Name));
                return false;
            }
        }

        /// <summary>
        /// Expands route/track bounds to cover the 3 km 3D map corridor and the
        /// surrounding zoom-15 map-tile footprints used by the terrain sampler.
        /// The same conservative bounds are used for all normal map zoom levels
        /// and the DEM download; map zoom-level behaviour is otherwise unchanged.
        /// </summary>
        private static boundsType ExpandTileBounds(boundsType bounds)
        {
            const double terrainCorridorRadiusMeters = 3_000;
            const double zoom15TileFootprintPaddingMeters = 1_730;
            const double bufferMeters = terrainCorridorRadiusMeters + zoom15TileFootprintPaddingMeters;
            const double metersPerDegreeLatitude = 111_320;
            const double maxMercatorLatitude = 85.05112878;

            double minLatitude = (double)bounds.minlat;
            double maxLatitude = (double)bounds.maxlat;
            double latitudeBuffer = bufferMeters / metersPerDegreeLatitude;

            minLatitude = Math.Max(-maxMercatorLatitude, minLatitude - latitudeBuffer);
            maxLatitude = Math.Min(maxMercatorLatitude, maxLatitude + latitudeBuffer);

            //Use the latitude nearest the pole for a conservative longitude buffer.
            double limitingLatitude = Math.Max(Math.Abs(minLatitude), Math.Abs(maxLatitude));
            double longitudeScale = Math.Max(0.01, Math.Cos(limitingLatitude * Math.PI / 180));
            double longitudeBuffer = latitudeBuffer / longitudeScale;

            return new boundsType
            {
                minlat = (decimal)minLatitude,
                maxlat = (decimal)maxLatitude,
                minlon = (decimal)Math.Max(-180, (double)bounds.minlon - longitudeBuffer),
                maxlon = (decimal)Math.Min(180, (double)bounds.maxlon + longitudeBuffer)
            };
        }

        /// <summary>
        /// Routes never have elevation data, so it is always looked up. A track is only looked up if one or more points have no elevation.
        /// </summary>
        private static bool NeedsElevationLookup(GPXType type, GpxClass gpx)
        {
            if (type != GPXType.Track)
            {
                return true;
            }

            List<wptType> points = gpx.Tracks.SelectMany(track => track.trkseg).SelectMany(segment => segment.trkpt).ToList();
            return points.Count == 0 || points.Any(point => !point.eleSpecified);
        }

        /// <summary>
        /// Looks up the elevation data (if needed), and calculates the ascent and descent from the result.
        /// </summary>
        private static bool UpdateElevation(GPXDataRouteTrack record, GpxClass gpx, bool lookupElevation)
        {
            switch (record.GPXType)
            {
                case GPXType.Route:
                    {
                        rteType? route = gpx.Routes.FirstOrDefault();
                        rteType? updated = lookupElevation ? Elevation.LookupElevationData(route) : route;
                        if (updated == null)
                        {
                            Log.Error("GpxImporter - Route {Id} has no route to update", record.Id);
                            return false;
                        }

                        gpx.Routes.Clear();
                        gpx.Routes.Add(updated);
                        (record.Ascent, record.Descent) = Elevation.CalculateAscentDescent(updated);
                        return true;
                    }

                case GPXType.Track:
                    {
                        trkType? track = gpx.Tracks.FirstOrDefault();
                        trkType? updated = lookupElevation ? Elevation.LookupElevationData(track) : track;
                        if (updated == null)
                        {
                            Log.Error("GpxImporter - Track {Id} has no track to update", record.Id);
                            return false;
                        }

                        gpx.Tracks.Clear();
                        gpx.Tracks.Add(updated);
                        (record.Ascent, record.Descent) = Elevation.CalculateAscentDescent(updated);
                        return true;
                    }

                default:
                    Log.Error("GpxImporter - Unknown and unhandled GPXType {GpxType}", record.GPXType);
                    return false;
            }
        }

        /// <summary>
        /// Shows the new route or track in the list, if it is displayed.
        /// </summary>
        private static void RefreshList(GPXType type)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                var activity = Platform.CurrentActivity as FragmentActivity;
                if (activity?.SupportFragmentManager?.FindFragmentByTag(Fragment_Preferences.Fragment_GPX) != null && Fragment_gpx.GPXDisplay == type)
                {
                    Fragment_gpx.mAdapter?.UpdateItems(type);
                }
            });
        }

        #endregion

        #region Positions

        /// <summary>
        /// Calculates the distance of the positions, and optionally adds extra positions to legs that are longer than the elevation lookup distance.
        /// </summary>
        /// <returns>The result, or <c>null</c> if there are too few positions or they have no distance.</returns>
        private static ParsedRoute? Measure(List<Position>? positions, bool densify)
        {
            if (positions == null || positions.Count <= 1)
            {
                Log.Information("GpxImporter - Unable to extract positions, there are none or only one");
                return null;
            }

            var positionHandler = new PositionHandler();
            double maxDistance = Fragment_Preferences.ElevationDistanceLookup; //Divvy up the leg in sections
            float distanceMeters = 0.0f;
            var result = new List<Position>(positions.Count);

            for (int i = 1; i < positions.Count; i++)
            {
                Position p1 = positions[i - 1];
                Position p2 = positions[i];

                //Add elements 0 to n-1
                result.Add(p1);

                float legMeters = (float)positionHandler.CalculateDistance(p1, p2, DistanceType.Meters);
                distanceMeters += legMeters;

                if (densify && maxDistance > 0 && legMeters > maxDistance)
                {
                    int chunks = (int)Math.Ceiling(legMeters / maxDistance);

                    for (int j = 1; j < chunks; j++)
                    {
                        var p3 = Utils.Misc.CalculateNofM(p1, p2, legMeters, (double)legMeters / chunks * j);
                        result.Add(new Position(p3.X, p3.Y, MissingElevation, false, null));
                    }
                }
            }

            //Add last item
            result.Add(positions[^1]);

            if (distanceMeters <= 0.0f)
            {
                Log.Information("GpxImporter - The distance is 0m");
                return null;
            }

            return new ParsedRoute(distanceMeters, result);
        }

        /// <summary>
        /// Gets the positions of a route, including the shaping points in Garmin extensions.
        /// </summary>
        private static List<Position> GetRoutePositions(rteType route)
        {
            var positions = new List<Position>();

            foreach (wptType point in route.rtept)
            {
                positions.Add(ToPosition(point));

                RoutePointExtension? extension = point.extensions?.Get<RoutePointExtension>();
                if (extension?.rpt == null)
                {
                    continue;
                }

                Log.Debug("GpxImporter - Route '{Name}' has Garmin extension. Adding additional route points", route.name);

                foreach (var shapingPoint in extension.rpt)
                {
                    positions.Add(new Position((double)shapingPoint.lat, (double)shapingPoint.lon, 0, false, null));
                }
            }

            return positions;
        }

        private static Position ToPosition(wptType point)
        {
            return new Position((double)point.lat, (double)point.lon, (double)point.ele, point.eleSpecified, null);
        }

        private static wptType ToWaypoint(Position position)
        {
            return new wptType()
            {
                lat = (decimal)position.Latitude,
                lon = (decimal)position.Longitude,
                ele = (decimal)position.Elevation,
                eleSpecified = position.ElevationSpecified,
            };
        }

        private static string FormatLocation(Position position)
        {
            return $"{position.Latitude.ToString(CultureInfo.InvariantCulture)},{position.Longitude.ToString(CultureInfo.InvariantCulture)}";
        }

        #endregion
    }
}
