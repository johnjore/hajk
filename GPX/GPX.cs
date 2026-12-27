using Android.Widget;
using GPXUtils;
using hajk.Data;
using hajk.Models;
using OxyPlot.Xamarin.Android;
using System.Globalization;

namespace hajk
{
    /// <summary>
    /// The routes or tracks shown in the list, sorted according to the user's preferences.
    /// </summary>
    public class GpxData
    {
        public const string SortingChoiceKey = "GPXSortingChoice";
        public const string SortingOrderKey = "GPXSortingOrder";

        /// <summary>
        /// Must match the order of <see cref="Fragment_Preferences.SortByOptions"/>.
        /// </summary>
        private enum SortOption
        {
            DistanceFromHere = 0,
            DateAdded = 1,
            Name = 2,
            Length = 3,
            Difficulty = 4,
            Ascent = 5,
            NaismithTime = 6,
        }

        public class GPXDataRouteTrackExtended : GPXDataRouteTrack
        {
            public double? DistanceToStart { get; set; }
        }

        private readonly List<GPXDataRouteTrackExtended> _items;

        /// <summary>
        /// Gets all routes or all tracks, without the GPX and thumbnail columns, sorted by the user's choice.
        /// </summary>
        public GpxData(GPXType gpxType)
        {
            //Runs on SQLite's own threads, so blocking here can't deadlock
            List<GPXDataRouteTrack> records = RouteDatabase.GetSummariesAsync(gpxType).GetAwaiter().GetResult();

            var option = (SortOption)Preferences.Get(SortingChoiceKey, Fragment_Preferences.GPXSortingChoice);
            List<GPXDataRouteTrackExtended> items = Sort(records, option);

            //Reverse order?
            if ((SortOrder)Preferences.Get(SortingOrderKey, (int)Fragment_Preferences.GPXSortingOrder) == SortOrder.Descending)
            {
                if (option == SortOption.DistanceFromHere)
                {
                    //Reverse the known distances, but keep records without a start location at the end.
                    items = items.Where(item => item.DistanceToStart.HasValue).Reverse()
                        .Concat(items.Where(item => !item.DistanceToStart.HasValue))
                        .ToList();
                }
                else
                {
                    items.Reverse();
                }
            }

            _items = items;
        }

        //Returns # of items in list
        public int NumGpx => _items.Count;

        // Returns specific item
        public GPXDataRouteTrack this[int i] => _items[i];

        /// <summary>
        /// Removes the route or track with the id from the list.
        /// </summary>
        /// <returns>The position it had in the list, or -1 if it is not in the list</returns>
        internal int RemoveById(int id)
        {
            int index = _items.FindIndex(item => item.Id == id);
            if (index >= 0)
            {
                _items.RemoveAt(index);
            }

            return index;
        }

        public static TimeSpan ParseNaismith(string? time)
        {
            if (string.IsNullOrWhiteSpace(time))
            {
                return TimeSpan.MaxValue; // Sort null/blank to end
            }

            //Written as hours:minutes, where hours can be more than 24 for long routes
            string[] parts = time.Split(':');
            if (parts.Length == 2 &&
                int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int hours) &&
                int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int minutes))
            {
                return new TimeSpan(hours, minutes, 0);
            }

            return TimeSpan.MaxValue;
        }

        private static List<GPXDataRouteTrackExtended> Sort(List<GPXDataRouteTrack> records, SortOption option)
        {
            switch (option)
            {
                case SortOption.DistanceFromHere:
                    List<GPXDataRouteTrackExtended>? byLocation = SortByLocation(records);
                    if (byLocation != null)
                    {
                        return byLocation;
                    }

                    //No location, fall back to the name
                    break;
                case SortOption.DateAdded:
                    //The ID increases with each record. Newest first
                    return Extend(records.OrderByDescending(item => item.Id));
                case SortOption.Name:
                    break;
                case SortOption.Length:
                    return Extend(records.OrderBy(item => item.Distance));
                case SortOption.Difficulty:
                    return Extend(records.OrderBy(item => item.ShenandoahsScale));
                case SortOption.Ascent:
                    return Extend(records.OrderBy(item => item.Ascent));
                case SortOption.NaismithTime:
                    return Extend(records.OrderBy(item => ParseNaismith(item.NaismithTravelTime)));
                default:
                    Serilog.Log.Warning("GpxData - Unknown sorting choice {Option}", option);
                    break;
            }

            return Extend(records.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase));
        }

        /// <summary>
        /// Sorts by the distance from the current location, nearest first.
        /// </summary>
        /// <returns>The sorted list, or <c>null</c> if the current location is not known.</returns>
        private static List<GPXDataRouteTrackExtended>? SortByLocation(List<GPXDataRouteTrack> records)
        {
            //If we don't have a current location, we can't calculate the distances
            var currentLocation = LocationForegroundService.GetLocation();
            if (currentLocation == null)
            {
                Serilog.Log.Information("GpxData - No location data to calculate the distance from here");
                Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.no_gps_position));
                return null;
            }

            var positionHandler = new PositionHandler();

            //Records without a start location cannot be compared by distance. Keep them at the end,
            //in their existing order, without passing null coordinates to PositionHandler.
            var withLocation = records.Where(item => !string.IsNullOrWhiteSpace(item.GPXStartLocation));
            var withoutLocation = records.Where(item => string.IsNullOrWhiteSpace(item.GPXStartLocation));

            return withLocation
                .Select(item => ToExtended(item, positionHandler.CalculateDistance(item.GPXStartLocation, currentLocation, DistanceType.Meters)))
                .OrderBy(item => item.DistanceToStart)
                .Concat(withoutLocation.Select(item => ToExtended(item)))
                .ToList();
        }

        private static List<GPXDataRouteTrackExtended> Extend(IEnumerable<GPXDataRouteTrack> items)
        {
            return items.Select(item => ToExtended(item)).ToList();
        }

        //Adds the distance to the start, for sorting
        private static GPXDataRouteTrackExtended ToExtended(GPXDataRouteTrack item, double? distanceToStart = null)
        {
            return new GPXDataRouteTrackExtended
            {
                Id = item.Id,
                GPXType = item.GPXType,
                Name = item.Name,
                Distance = item.Distance,
                Ascent = item.Ascent,
                Descent = item.Descent,
                Description = item.Description,
                GPX = item.GPX,
                ImageBase64String = item.ImageBase64String,
                NaismithTravelTime = item.NaismithTravelTime,
                ShenandoahsScale = item.ShenandoahsScale,
                GPXStartLocation = item.GPXStartLocation,
                LineColor = item.LineColor,
                DistanceToStart = distanceToStart,
            };
        }
    }

    public class GPXViewHolder : AndroidX.RecyclerView.Widget.RecyclerView.ViewHolder
    {
        public int Id { get; set; }
        public GPXType? GPXType { get; set; }
        public ImageView? GPXTypeLogo { get; set; }
        public TextView? Name { get; set; }
        public TextView? Distance { get; set; }
        public TextView? Ascent { get; set; }
        public TextView? Descent { get; set; }
        public TextView? NaismithTravelTime { get; set; }
        public TextView? ShenandoahsHikingDifficulty { get; set; }
        public TextView? Img_more { get; set; }
        public ImageView? TrackRouteMap { get; set; }
        public PlotView? TrackRouteElevation { get; set; }

        /// <summary>
        /// True while <see cref="TrackRouteElevation"/> shows the plot of the route or track this holder is bound to.
        /// PlotView.Model can not be set to null, so this tells whether the plot has been built.
        /// </summary>
        public bool HasElevationPlot { get; set; }

        /// <summary>
        /// Cancelled when this holder is bound to another route or track, to stop loading the thumbnail and elevation plot of the previous one.
        /// </summary>
        public CancellationTokenSource? DetailsLoad { get; set; }

        public GPXViewHolder(Android.Views.View itemview) : base(itemview)
        {
            GPXTypeLogo = itemview.FindViewById<ImageView>(Resource.Id.GPXTypeLogo);
            Name = itemview.FindViewById<TextView>(Resource.Id.Name);
            Distance = itemview.FindViewById<TextView>(Resource.Id.Distance);
            Ascent = itemview.FindViewById<TextView>(Resource.Id.Ascent);
            Descent = itemview.FindViewById<TextView>(Resource.Id.Descent);
            NaismithTravelTime = itemview.FindViewById<TextView>(Resource.Id.NaismithTravelTime);
            ShenandoahsHikingDifficulty = itemview.FindViewById<TextView>(Resource.Id.ShenandoahsHikingDifficulty);
            Img_more = itemview.FindViewById<TextView>(Resource.Id.textViewOptions);
            TrackRouteMap = itemview.FindViewById<ImageView>(Resource.Id.TrackRouteMap);
            TrackRouteElevation = itemview.FindViewById<PlotView>(Resource.Id.TrackRouteElevation);
        }
    }
}
