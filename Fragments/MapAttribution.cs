using Android.Text;
using Android.Text.Method;
using Android.Views;
using Android.Widget;
using Mapsui.Projections;
using System.Globalization;

namespace hajk.Fragments
{
    /// <summary>
    /// Displays Mapbox's required logo and three separately linked credits.
    /// Other providers use Mapsui's native layer attribution widgets.
    /// </summary>
    internal static class MapAttribution
    {
        internal static void ApplyMap(View root, Mapsui.Viewport? viewport = null)
        {
            string html =
                "© <a href=\"https://www.mapbox.com/about/maps/\">Mapbox</a> · " +
                "© <a href=\"https://www.openstreetmap.org/copyright\">OpenStreetMap</a> · " +
                $"<a href=\"{GetMapboxFeedbackUrl(viewport)}\">Improve this map</a>";

            Apply(root, Resource.Id.mapAttribution, Resource.Id.mapboxLogo, html);
        }

        private static string GetMapboxFeedbackUrl(Mapsui.Viewport? viewport)
        {
            if (viewport == null || viewport.Resolution <= 0 || !double.IsFinite(viewport.Resolution))
                return "https://apps.mapbox.com/feedback/";

            (double longitude, double latitude) = SphericalMercator.ToLonLat(viewport.CenterX, viewport.CenterY);
            double zoom = Math.Log(2 * Math.PI * 6378137 / (256 * viewport.Resolution), 2);
            return "https://apps.mapbox.com/feedback/#/" +
                longitude.ToString("0.######", CultureInfo.InvariantCulture) + "/" +
                latitude.ToString("0.######", CultureInfo.InvariantCulture) + "/" +
                zoom.ToString("0.##", CultureInfo.InvariantCulture);
        }

        private static void Apply(View root, int textViewId, int logoId, string html)
        {
            TextView? attribution = root.FindViewById<TextView>(textViewId);
            if (attribution != null)
            {
                attribution.TextFormatted = Html.FromHtml(html, FromHtmlOptions.ModeLegacy);
                attribution.MovementMethod = LinkMovementMethod.Instance;
                attribution.LinksClickable = true;
                attribution.Visibility = string.IsNullOrWhiteSpace(html) ? ViewStates.Gone : ViewStates.Visible;
            }

            ImageView? logo = root.FindViewById<ImageView>(logoId);
            if (logo != null)
                logo.Visibility = string.IsNullOrWhiteSpace(html) ? ViewStates.Gone : ViewStates.Visible;
        }
    }
}
