//AI-OVERHAULED (Claude, 2026-12-06): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using Android.Widget;
using GPXUtils;

//https://www.nps.gov/shen/planyourvisit/how-to-determine-hiking-difficulty.htm

namespace hajk
{
    /// <summary>
    /// Shenandoah National Park's hiking difficulty: the square root of (ascent in feet * 2 * distance in miles).
    /// A scale of 0 or less means it is not available. Stored routes and tracks that were never calculated have 0.
    /// </summary>
    internal static class ShenandoahsHikingDifficulty
    {
        //Color of the text when there is no scale to show. Rows of the route list are reused, so it has to be set again every time
        private static readonly Android.Graphics.Color NotAvailableColor = Android.Graphics.Color.ParseColor("#757575");

        /// <summary>
        /// The ratings, from easiest. A scale is in the first rating whose upper limit it does not exceed.
        /// </summary>
        private static readonly (float UpperLimit, int RatingResource, Android.Graphics.Color Color)[] Ratings =
        [
            (50, Resource.String.ShenandoahEasy, Android.Graphics.Color.ParseColor("#2E7D32")),
            (100, Resource.String.ShenandoahModerate, Android.Graphics.Color.ParseColor("#689F38")),
            (150, Resource.String.ShenandoahModerateStrenous, Android.Graphics.Color.ParseColor("#FBC02D")),
            (200, Resource.String.ShenandoahStrenuous, Android.Graphics.Color.ParseColor("#EF6C00")),
            (float.PositiveInfinity, Resource.String.ShenandoahVeryStrenuous, Android.Graphics.Color.ParseColor("#C62828")),
        ];

        /// <summary>
        /// Calculates the scale.
        /// </summary>
        /// <param name="distanceKm">Distance in km</param>
        /// <param name="ascentM">Total ascent in meters</param>
        /// <returns>The scale. -1 if it can not be calculated.</returns>
        public static float CalculateScale(float distanceKm, int ascentM)
        {
            try
            {
                if (!float.IsFinite(distanceKm))
                {
                    return -1;
                }

                double ascentFeet = DistanceConverter.ConvertMetersToFeet(Math.Max(ascentM, 0));
                double distanceMiles = DistanceConverter.ConvertKilometersToMiles(Math.Max(distanceKm, 0f));

                return (float)Math.Sqrt(ascentFeet * 2 * distanceMiles);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Shenandoah - Failed to calculate the scale");
            }

            return -1;
        }

        /// <summary>
        /// The text of the rating of a scale, such as "Moderate". "N/A" if the scale is not available.
        /// </summary>
        public static string CalculateRating(float shenandoahScale)
        {
            try
            {
                if (shenandoahScale <= 0 || float.IsNaN(shenandoahScale))
                {
                    return NotAvailable();
                }

                //The application context, so there is no need for an activity
                return Platform.AppContext.GetString(FindRating(shenandoahScale).RatingResource);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Shenandoah - Failed to find the rating of {Scale}", shenandoahScale);
            }

            return NotAvailable();
        }

        /// <summary>
        /// Shows the scale and the rating in a text field, in the color of the rating.
        /// </summary>
        public static void UpdateTextField(TextView? field, float shenandoahScale, string shenandoahRating)
        {
            if (field == null)
            {
                Serilog.Log.Error("Shenandoah - There is no text field to show the scale and rating in");
                return;
            }

            if (shenandoahScale <= 0 || float.IsNaN(shenandoahScale))
            {
                field.Text = $"Shenandoah: {NotAvailable()}";
                field.SetTextColor(NotAvailableColor);
                return;
            }

            field.Text = $"{char.ConvertFromUtf32(0x1f39a)} {shenandoahScale:0} / {shenandoahRating}";
            field.SetTextColor(FindRating(shenandoahScale).Color);
        }

        private static (float UpperLimit, int RatingResource, Android.Graphics.Color Color) FindRating(float shenandoahScale)
        {
            //The last rating has no upper limit, so there is always one
            return Ratings.First(rating => shenandoahScale <= rating.UpperLimit);
        }

        private static string NotAvailable()
        {
            return Platform.AppContext.GetString(Resource.String.NA);
        }
    }
}
