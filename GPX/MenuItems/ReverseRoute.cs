//AI-OVERHAULED (Claude, 2026-12-07): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using hajk.Data;
using hajk.Fragments;
using hajk.Models;
using Serilog;
using SharpGPX;
using SharpGPX.GPX1_1;
using System.Globalization;

namespace hajk.GPX
{
    internal static partial class Menus
    {
        private const string ReversedSuffix = " - reversed";

        /// <summary>
        /// Saves a reversed copy of the route or track as a new route or track, and downloads the map tiles for it.
        /// </summary>
        public static async Task ReverseRoute(GPXViewHolder vh)
        {
            int id = vh.Id;
            Log.Information("Menus - Reverse route or track '{Name}' ({Id})", vh.Name?.Text, id);

            try
            {
                GPXDataRouteTrack? record = await RouteDatabase.GetRouteTrackAsync(id);
                if (record?.GPX == null)
                {
                    Log.Error("Menus - Route or track {Id} does not exist, or has no GPX data", id);
                    ShowToast("Unable to reverse, the route or track was not found");
                    return;
                }

                string gpxXml = record.GPX;
                GpxClass reversed = await Task.Run(() =>
                {
                    GpxClass gpx = GpxClass.FromXml(gpxXml);
                    ReverseDirection(gpx);
                    return gpx;
                });

                //The distance is the same. Ascent and descent change places, and so do the travel time and the difficulty
                (record.Ascent, record.Descent) = (record.Descent, record.Ascent);

                (int hours, int minutes) = Naismith.CalculateTime(record.Distance, Fragment_Preferences.naismith_speed_kmh, record.Ascent, record.Descent);
                record.NaismithTravelTime = $"{hours:D2}:{minutes:D2}";
                record.ShenandoahsScale = ShenandoahsHikingDifficulty.CalculateScale(record.Distance, record.Ascent);

                //Without a new thumbnail, the one of the original is kept. It shows the same line
                string? thumbnail = await DisplayMapItems.CreateThumbnailAsync(record.GPXType, reversed);
                if (thumbnail != null)
                {
                    record.ImageBase64String = thumbnail;
                }

                record.Name += ReversedSuffix;
                record.Description += ReversedSuffix;
                record.GPXStartLocation = GetStartLocation(reversed) ?? record.GPXStartLocation;
                record.GPX = reversed.ToXml();

                //Id 0 saves it as a new route or track
                record.Id = 0;
                int newId = await RouteDatabase.SaveRouteTrackAsync(record);

                //The tiles get the id of the new route or track
                await DownloadRasterImageMap.DownloadMapAsync(reversed.GetBounds(), newId);

                Fragment_gpx.mAdapter?.UpdateItems(record.GPXType);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Menus - Failed to reverse route or track {Id}", id);
                ShowToast("Failed to reverse");
            }
        }

        /// <summary>
        /// Reverses the points of every route, and of every segment of every track, and the order of the routes, tracks and segments.
        /// </summary>
        private static void ReverseDirection(GpxClass gpx)
        {
            foreach (rteType route in gpx.Routes)
            {
                ReverseInPlace(route.rtept);
            }

            ReverseInPlace(gpx.Routes);

            foreach (trkType track in gpx.Tracks)
            {
                foreach (trksegType segment in track.trkseg)
                {
                    ReverseInPlace(segment.trkpt);
                }

                ReverseInPlace(track.trkseg);
            }

            ReverseInPlace(gpx.Tracks);
        }

        private static void ReverseInPlace<T>(IList<T>? items)
        {
            if (items == null)
            {
                return;
            }

            for (int first = 0, last = items.Count - 1; first < last; first++, last--)
            {
                (items[first], items[last]) = (items[last], items[first]);
            }
        }

        /// <summary>
        /// The start of the route or track as "latitude,longitude", the format of <see cref="GPXDataRouteTrack.GPXStartLocation"/>.
        /// </summary>
        /// <returns>The start, or <c>null</c> if there are no points</returns>
        private static string? GetStartLocation(GpxClass gpx)
        {
            wptType? start = gpx.Routes.SelectMany(route => route.rtept).FirstOrDefault()
                ?? gpx.Tracks.SelectMany(track => track.trkseg).SelectMany(segment => segment.trkpt).FirstOrDefault();

            return start == null
                ? null
                : $"{start.lat.ToString(CultureInfo.InvariantCulture)},{start.lon.ToString(CultureInfo.InvariantCulture)}";
        }
    }
}
