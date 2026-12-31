//AI-REVIEWED 2026-12-29 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using Android.Graphics;
using Android.Views;
using Android.Widget;
using AndroidX.RecyclerView.Widget;
using hajk.Data;
using hajk.GPX;
using hajk.Models;
using SharpGPX;

namespace hajk.Adapter
{
    public class GpxAdapter : RecyclerView.Adapter
    {
        private const string TravelTimeSymbol = "\u23f1";

        //The Ids of the routes and tracks that show the elevation plot instead of the map.
        //The views are reused while scrolling, so what each item shows is kept here. Only used on the UI thread
        private readonly HashSet<int> _showingElevation = new();

        /// <summary>
        /// The routes or tracks currently listed.
        /// </summary>
        public GpxData Data { get; private set; }

        public GpxAdapter(GpxData data)
        {
            Data = data;
        }

        public override int ItemCount => Data.NumGpx;

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            try
            {
                if (holder is not GPXViewHolder vh || vh.Name == null || vh.Distance == null || vh.Ascent == null || vh.Descent == null ||
                    vh.GPXTypeLogo == null || vh.TrackRouteMap == null || vh.TrackRouteElevation == null || vh.NaismithTravelTime == null)
                {
                    return;
                }

                GPXDataRouteTrack item = Data[position];
                Android.Content.Context itemContext = holder.ItemView.Context ?? Platform.AppContext;
                string notAvailable = itemContext.GetString(Resource.String.NA);

                vh.Id = item.Id;
                vh.GPXType = item.GPXType;
                vh.Name.Text = item.Name;
                bool landscape = vh.ItemView.Resources?.Configuration?.Orientation == Android.Content.Res.Orientation.Landscape;
                string distance = $"{item.Distance:N1}km";
                vh.Distance.Text = landscape ? $"{itemContext.GetString(Resource.String.length_short)} {distance}" : string.Format(itemContext.GetString(Resource.String.length), distance);

                //Ascent / Descent fields. Both are 0 when the elevation is not known
                bool noElevation = item.Ascent == 0 && item.Descent == 0;
                vh.Ascent.Text = string.Format(itemContext.GetString(landscape ? Resource.String.ascent_short : Resource.String.ascent_value), noElevation ? notAvailable : item.Ascent + "m");
                vh.Descent.Text = string.Format(itemContext.GetString(landscape ? Resource.String.descent_short : Resource.String.descent_value), noElevation ? notAvailable : item.Descent + "m");

                if (item.GPXType == GPXType.Route)
                {
                    vh.GPXTypeLogo.SetImageResource(Resource.Drawable.route);
                }
                else if (item.GPXType == GPXType.Track)
                {
                    vh.GPXTypeLogo.SetImageResource(Resource.Drawable.track);
                }
                else
                {
                    Serilog.Log.Error("GpxAdapter - GPXType must be a route or track, not {GpxType}", item.GPXType);
                }

                //Naismith Travel Time
                vh.NaismithTravelTime.Text = landscape
                    ? $"{itemContext.GetString(Resource.String.naismith_short)} {item.NaismithTravelTime ?? notAvailable}"
                    : $"{TravelTimeSymbol} {item.NaismithTravelTime ?? notAvailable}";

                //Shenandoah's Hiking Difficulty
                ShenandoahsHikingDifficulty.UpdateTextField(vh.ShenandoahsHikingDifficulty, item.ShenandoahsScale, compact: landscape);

                //Show the map or the elevation plot, whichever this item was showing. The views are reused, so clear what the previous item left in them
                bool showElevation = _showingElevation.Contains(item.Id);
                vh.TrackRouteMap.Visibility = showElevation ? ViewStates.Gone : ViewStates.Visible;
                vh.TrackRouteElevation.Visibility = showElevation ? ViewStates.Visible : ViewStates.Gone;
                vh.TrackRouteMap.SetImageResource(0);
                if (vh.HasElevationPlot)
                {
                    //PlotView.Model can not be null, so an empty plot replaces the one of the previous item
                    vh.TrackRouteElevation.Model = new OxyPlot.PlotModel();
                    vh.HasElevationPlot = false;
                }

                SetMapAndElevationHeight(vh);

                //Stop loading for the route or track this holder showed before. Then load what is shown for this one:
                //the other one is loaded when it is first shown
                vh.DetailsLoad?.Cancel();
                vh.DetailsLoad = new CancellationTokenSource();
                vh.ThumbnailLoad = null;
                vh.ElevationLoad = null;

                if (showElevation)
                {
                    vh.ElevationLoad = BindElevationAsync(vh, item.Id, vh.DetailsLoad.Token);
                }
                else
                {
                    vh.ThumbnailLoad = BindThumbnailAsync(vh, item.Id, vh.DetailsLoad.Token);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "GpxAdapter - OnBindViewHolder()");
            }
        }

        /// <summary>
        /// Loads the thumbnail without blocking the UI thread. Cancelled when the holder is bound to another route or track.
        /// </summary>
        private static async Task BindThumbnailAsync(GPXViewHolder vh, int id, CancellationToken cancellationToken)
        {
            try
            {
                //Only the thumbnail column: the GPX column is much larger and takes much longer to read
                string? imageBase64 = await NewestFirstReader.ReadAsync(() => RouteDatabase.GetThumbnailAsync(id), cancellationToken);
                if (string.IsNullOrEmpty(imageBase64))
                {
                    return;
                }

                Bitmap? thumbnail = await Task.Run(() => Utils.Misc.ConvertStringToBitmap(imageBase64), cancellationToken);

                //The holder could have been bound to another route or track while loading
                if (thumbnail == null || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                vh.TrackRouteMap?.SetImageBitmap(thumbnail);
                ScheduleMapAndElevationHeight(vh);
            }
            catch (OperationCanceledException)
            {
                //The holder was bound to another route or track, so this thumbnail is no longer needed
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "GpxAdapter - BindThumbnailAsync() for {Id}", id);
            }
        }

        /// <summary>
        /// Loads the elevation plot without blocking the UI thread. Cancelled when the holder is bound to another route or track.
        /// </summary>
        private static async Task BindElevationAsync(GPXViewHolder vh, int id, CancellationToken cancellationToken)
        {
            try
            {
                string? gpx = await NewestFirstReader.ReadAsync(() => RouteDatabase.GetGpxAsync(id), cancellationToken);
                if (string.IsNullOrEmpty(gpx))
                {
                    return;
                }

                var elevationModel = await Task.Run(() => GPX.Helpers.CreatePlotModel(GpxClass.FromXml(gpx)), cancellationToken);

                //The holder could have been bound to another route or track while loading
                if (elevationModel == null || cancellationToken.IsCancellationRequested || vh.TrackRouteElevation == null)
                {
                    return;
                }

                vh.TrackRouteElevation.Model = elevationModel;
                vh.HasElevationPlot = true;
            }
            catch (OperationCanceledException)
            {
                //The holder was bound to another route or track, so this elevation plot is no longer needed
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "GpxAdapter - BindElevationAsync() for {Id}", id);
            }
        }

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup? parent, int viewType)
        {
            //RecyclerView must get a view holder and always passes the list as the parent, so there is nothing to continue with if it has no context
            if (parent?.Context == null)
            {
                throw new ArgumentException("GpxAdapter - The list has no context", nameof(parent));
            }

            try
            {
                Android.Views.View? itemView = LayoutInflater.From(parent.Context)?.Inflate(Resource.Layout.activity_gpx, parent, false);
                if (itemView != null)
                {
                    GPXViewHolder vh = new(itemView);

                    //Toggle between map and elevation profile
                    if (vh.TrackRouteMap != null && vh.TrackRouteElevation != null)
                    {
                        //Keep the map and elevation plot at the same aspect-preserving dimensions as the available row width.
                        vh.ItemView.LayoutChange += (_, _) => ScheduleMapAndElevationHeight(vh);
                        vh.TrackRouteMap.LayoutChange += (_, _) => ScheduleMapAndElevationHeight(vh);
                        vh.TrackRouteElevation.LayoutChange += (_, _) => ScheduleMapAndElevationHeight(vh);

                        vh.TrackRouteMap.Click += (_, _) => ToggleMapElevationProfile(vh);
                        vh.TrackRouteElevation.Click += (_, _) => ToggleMapElevationProfile(vh);
                    }

                    //Popup menu
                    if (vh.Img_more != null)
                    {
                        vh.Img_more.Click += (_, _) => ShowPopupMenu(vh, parent);
                    }

                    return vh;
                }

                Serilog.Log.Error("GpxAdapter - The layout of a row could not be inflated");
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "GpxAdapter - OnCreateViewHolder()");
            }

            //An empty row. OnBindViewHolder() skips a holder that does not have the views of the layout
            return new GPXViewHolder(new Android.Views.View(parent.Context));
        }

        private static void ShowPopupMenu(GPXViewHolder vh, ViewGroup parent)
        {
            try
            {
                PopupMenu popup = new(parent.Context, vh.Img_more);
                popup.Inflate(Resource.Menu.menu_gpx);

                if (popup.Menu == null)
                {
                    return;
                }

                //Fix menu text
                if (vh.GPXType == GPXType.Track)
                {
                    popup.Menu.FindItem(Resource.Id.gpx_menu_followroute)?.SetTitle(Resource.String.follow_track);
                    popup.Menu.FindItem(Resource.Id.gpx_menu_deleteroute)?.SetTitle(Resource.String.delete_track);
                    popup.Menu.FindItem(Resource.Id.gpx_menu_reverseroute)?.SetTitle(Resource.String.Reverse_track);
                    popup.Menu.FindItem(Resource.Id.gpx_menu_editroute)?.SetTitle(Resource.String.edit_track);
                }

                if (vh.GPXType == GPXType.Route)
                {
                    popup.Menu.FindItem(Resource.Id.gpx_menu_editroute)?.SetTitle(Resource.String.edit_route);
                }

                //The view is reused: the list can be reloaded while the menu is open, and the row then shows another route or track
                int id = vh.Id;
                popup.MenuItemClick += async (_, args) =>
                {
                    if (vh.Id != id)
                    {
                        Serilog.Log.Information("GpxAdapter - The row of {Id} was reused while its menu was open, nothing is done", id);
                        return;
                    }

                    await HandleMenuItemAsync(args?.Item?.ItemId, vh, parent);
                };
                popup.Show();
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "GpxAdapter - ShowPopupMenu()");
            }
        }

        //Runs on the UI thread. The handlers must be awaited and must not block on the database (.Result / .Wait()):
        //the awaited database call continues on the UI thread, so blocking it would deadlock and the app would hang
        private static async Task HandleMenuItemAsync(int? itemId, GPXViewHolder vh, ViewGroup parent)
        {
            try
            {
                switch (itemId)
                {
                    case var id when id == Resource.Id.gpx_menu_followroute:
                        await Menus.FollowRoute(vh, parent);
                        break;
                    case var id when id == Resource.Id.gpx_menu_showonmap:
                        await Menus.ShowOnMap(vh, parent);
                        break;
                    case var id when id == Resource.Id.gpx_menu_deleteroute:
                        await Menus.DeleteRoute(vh);
                        break;
                    case var id when id == Resource.Id.gpx_menu_reverseroute:
                        await Menus.ReverseRoute(vh);
                        break;
                    case var id when id == Resource.Id.gpx_menu_exportgpx:
                        Menus.ExportGPX(vh, parent);
                        break;
                    case var id when id == Resource.Id.gpx_menu_exportmap:
                        Menus.ExportMap(vh, parent);
                        break;
                    case var id when id == Resource.Id.gpx_menu_saveofflinemap:
                        await Menus.DownloadAndSaveOfflineMap(vh.Id);
                        break;
                    case var id when id == Resource.Id.gpx_menu_showin3d:
                        Menus.ShowIn3D(vh, parent);
                        break;
                    case var id when id == Resource.Id.gpx_menu_editroute:
                        Menus.EditRouteTrack(vh, parent);
                        break;
                    case var id when id == Resource.Id.gpx_menu_print:
                        await Menus.PrintRouteTrack(vh, parent);
                        break;
                }
            }
            catch (Exception ex)
            {
                //This is an event handler: an exception here would crash the app
                Serilog.Log.Error(ex, "GpxAdapter - HandleMenuItemAsync() for item {ItemId}", itemId);
            }
        }

        //Run after the current layout pass so Width reflects the new orientation, not the previous layout.
        private static void ScheduleMapAndElevationHeight(GPXViewHolder vh)
        {
            vh.ItemView.Post(() => SetMapAndElevationHeight(vh));
        }

        //The map and elevation plot occupy identical bounds. The thumbnail aspect ratio determines their shared height.
        private static void SetMapAndElevationHeight(GPXViewHolder vh)
        {
            if (vh.TrackRouteMap == null || vh.TrackRouteElevation == null)
            {
                return;
            }

            // A GONE view can retain its previous orientation's measured width.
            // Use the currently visible view so rotation recalculates from the new available width.
            int width = vh.TrackRouteMap.Visibility == ViewStates.Visible
                ? vh.TrackRouteMap.Width
                : vh.TrackRouteElevation.Width;
            if (width <= 0)
            {
                width = vh.TrackRouteMap.Width > 0 ? vh.TrackRouteMap.Width : vh.TrackRouteElevation.Width;
            }

            int imageWidth = vh.TrackRouteMap.Drawable?.IntrinsicWidth ?? 0;
            int imageHeight = vh.TrackRouteMap.Drawable?.IntrinsicHeight ?? 0;
            int height = width > 0 && imageWidth > 0 && imageHeight > 0
                ? Math.Max(1, (int)Math.Round(width * (double)imageHeight / imageWidth))
                : DisplayMapItems.ThumbnailHeightForWidth(width);

            SetViewHeight(vh.TrackRouteMap, height);
            SetViewHeight(vh.TrackRouteElevation, height);
        }

        private static void SetViewHeight(Android.Views.View view, int height)
        {
            ViewGroup.LayoutParams? layoutParams = view.LayoutParameters;
            if (layoutParams != null && layoutParams.Height != height)
            {
                layoutParams.Height = height;
                view.LayoutParameters = layoutParams;
            }
        }

        private static int MapHeight(GPXViewHolder vh)
        {
            if (vh.TrackRouteMap != null && vh.TrackRouteMap.Height > 0)
            {
                return vh.TrackRouteMap.Height;
            }

            int width = vh.TrackRouteMap != null && vh.TrackRouteMap.Width > 0
                ? vh.TrackRouteMap.Width
                : vh.TrackRouteElevation?.Width ?? 0;
            return DisplayMapItems.ThumbnailHeightForWidth(width);
        }

        private void ToggleMapElevationProfile(GPXViewHolder vh)
        {
            if (vh.TrackRouteMap == null || vh.TrackRouteElevation == null)
            {
                return;
            }

            CancellationToken cancellationToken = vh.DetailsLoad?.Token ?? CancellationToken.None;

            if (vh.TrackRouteMap.Visibility == ViewStates.Visible)
            {
                SetViewHeight(vh.TrackRouteElevation, MapHeight(vh));
                vh.TrackRouteMap.Visibility = ViewStates.Gone;
                vh.TrackRouteElevation.Visibility = ViewStates.Visible;
                _showingElevation.Add(vh.Id);

                //The plot needs the full GPX, so it is built the first time it is shown
                if (!vh.HasElevationPlot && vh.ElevationLoad is not { IsCompleted: false })
                {
                    vh.ElevationLoad = BindElevationAsync(vh, vh.Id, cancellationToken);
                }
            }
            else
            {
                SetViewHeight(vh.TrackRouteMap, vh.TrackRouteElevation.Height > 0 ? vh.TrackRouteElevation.Height : MapHeight(vh));
                vh.TrackRouteMap.Visibility = ViewStates.Visible;
                vh.TrackRouteElevation.Visibility = ViewStates.Gone;
                _showingElevation.Remove(vh.Id);

                //The thumbnail is not loaded for a row that was bound while it showed the elevation plot
                if (vh.TrackRouteMap.Drawable == null && vh.ThumbnailLoad is not { IsCompleted: false })
                {
                    vh.ThumbnailLoad = BindThumbnailAsync(vh, vh.Id, cancellationToken);
                }
            }
        }

        /// <summary>
        /// Removes the route or track from the list. It is looked up by its id, as the position of a view holder changes while the list is scrolled
        /// or changed. Call on the UI thread.
        /// </summary>
        public void RemoveItem(int id)
        {
            _showingElevation.Remove(id);

            int index = Data.RemoveById(id);
            if (index >= 0)
            {
                NotifyItemRemoved(index);
            }
        }

        /// <summary>
        /// Reloads the list from the database. Call on the UI thread.
        /// </summary>
        public void UpdateItems(GPXType gpxType)
        {
            Data = new GpxData(gpxType);

            NotifyDataSetChanged();
        }
    }
}
