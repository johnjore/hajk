using Android.Content;
using Android.Text;
using Android.Text.Method;
using Android.Text.Style;
using Android.Widget;
using Mapsui.Projections;
using Serilog;

namespace hajk
{
    /// <summary>
    /// The logo and the credits that Mapbox requires on its maps. They are views over the map, because the logo is
    /// an image and the credits have more than one link, which Mapsui can't show as the credit of a layer.
    /// </summary>
    internal static class MapboxAttribution
    {
        private const string AboutMapsUrl = "https://www.mapbox.com/about/maps/";
        private const string FeedbackUrl = "https://apps.mapbox.com/feedback/";
        private const string CreditSeparator = " · ";

        //Web Mercator: the world is one 256 pixel tile at zoom 0
        private const double WorldWidthInMeters = 2 * Math.PI * 6378137;
        private const double TileSizePixels = 256;

        /// <summary>
        /// Shows the logo and the credits, or hides them. They are in the layout of the map, so nothing is
        /// shown (or hidden) while the map has no view.
        /// </summary>
        internal static void Update(bool show)
        {
            //The map control and the Mapbox views are in the same layout
            if (Fragments.Fragment_map.MapControl?.Parent is not Android.Views.View root)
            {
                return;
            }

            ImageView? logo = root.FindViewById<ImageView>(Resource.Id.mapboxLogo);
            TextView? credits = root.FindViewById<TextView>(Resource.Id.mapboxCredits);
            if (logo == null || credits == null)
            {
                Log.Error("MapboxAttribution - The layout of the map has no Mapbox logo or credits");
                return;
            }

            Android.Views.ViewStates visibility = show ? Android.Views.ViewStates.Visible : Android.Views.ViewStates.Gone;
            logo.Visibility = visibility;
            credits.Visibility = visibility;

            if (show)
            {
                credits.TextFormatted = BuildCredits();
                credits.MovementMethod = LinkMovementMethod.Instance;
            }
        }

        private static SpannableString BuildCredits()
        {
            string[] labels =
            [
                TileCache.GetString(Resource.String.credit_mapbox),
                TileCache.GetString(Resource.String.credit_openstreetmap),
                TileCache.GetString(Resource.String.credit_mapbox_improve_map),
            ];

            Java.Lang.Object[] links =
            [
                new URLSpan(AboutMapsUrl),
                new URLSpan(MapAttribution.OpenStreetMapCopyrightUrl),
                new FeedbackSpan(),
            ];

            var credits = new SpannableString(string.Join(CreditSeparator, labels));
            int start = 0;
            for (int i = 0; i < labels.Length; i++)
            {
                credits.SetSpan(links[i], start, start + labels[i].Length, SpanTypes.ExclusiveExclusive);
                start += labels[i].Length + CreditSeparator.Length;
            }

            return credits;
        }

        /// <summary>The link to Mapbox's feedback page. The page is for the place that the map shows when the link is tapped.</summary>
        private sealed class FeedbackSpan : ClickableSpan
        {
            public override void OnClick(Android.Views.View widget)
            {
                try
                {
                    using var intent = new Intent(Intent.ActionView, Android.Net.Uri.Parse(GetFeedbackUrl(Fragments.Fragment_map.Map.Navigator.Viewport)));
                    widget.Context?.StartActivity(intent);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "MapboxAttribution - Failed to open the feedback page");
                }
            }
        }

        private static string GetFeedbackUrl(Mapsui.Viewport viewport)
        {
            if (!double.IsFinite(viewport.Resolution) || viewport.Resolution <= 0)
            {
                return FeedbackUrl;
            }

            (double longitude, double latitude) = SphericalMercator.ToLonLat(viewport.CenterX, viewport.CenterY);
            double zoom = Math.Log2(WorldWidthInMeters / (TileSizePixels * viewport.Resolution));

            return FormattableString.Invariant($"{FeedbackUrl}#/{longitude:0.######}/{latitude:0.######}/{zoom:0.##}");
        }
    }
}
