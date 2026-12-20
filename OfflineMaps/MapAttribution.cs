using Android.Content;
using Android.Text;
using Android.Text.Method;
using Android.Text.Style;
using Android.Widget;
using BruTile;
using Mapsui.Tiling.Layers;
using Serilog;

namespace hajk
{
    /// <summary>
    /// A credit that a tile provider requires on the map. <paramref name="GetUrl"/> gives the page that the credit links
    /// to when it is tapped, or is null if the credit has no link.
    /// </summary>
    internal readonly record struct MapCredit(string Text, Func<string>? GetUrl)
    {
        internal static MapCredit Link(string text, string url)
        {
            return new MapCredit(text, () => url);
        }
    }

    /// <summary>
    /// The credits that the tile providers require on the map. They are shown in one line in the bottom right corner,
    /// for every provider. Mapsui can't do that: it shows one credit with a tile layer, and a credit has one link only.
    /// So the credits are a view over the map, and the credit of the tile layer is switched off. Mapbox also requires
    /// its logo, an image, which MapboxAttribution shows.
    /// </summary>
    internal static class MapAttribution
    {
        internal const string CustomAttributionTextKey = "CustomAttributionText";
        internal const string CustomAttributionUrlKey = "CustomAttributionUrl";
        internal const string OpenStreetMapCopyrightUrl = "https://www.openstreetmap.org/copyright";

        private const string ThunderforestUrl = "https://www.thunderforest.com/";
        private const string StadiaMapsUrl = "https://stadiamaps.com/attribution/";
        private const string OpenMapTilesUrl = "https://openmaptiles.org/";
        private const string CreditSeparator = " · ";

        /// <summary>
        /// The credit that goes in the tile source. Mapsui shows it with every tile layer made from the tile source,
        /// as it can only show one: the first credit of the provider. Mapbox has none, MapboxAttribution shows its credits.
        /// </summary>
        internal static Attribution GetTileSourceCredit(string sourceName)
        {
            if (IsSource(sourceName, TileCache.MapboxSourceName))
            {
                return new Attribution();
            }

            MapCredit[] credits = GetCredits(sourceName);
            if (credits.Length == 0)
            {
                return new Attribution();
            }

            return new Attribution(credits[0].Text, credits[0].GetUrl?.Invoke() ?? string.Empty);
        }

        /// <summary>
        /// Shows the credits of the tile source in one line on the map, and the logo of Mapbox if the map uses Mapbox.
        /// The credit of the tile layer itself is switched off, as it is one of the credits in the line.
        /// </summary>
        internal static void Apply(TileLayer tileLayer, string sourceName)
        {
            //Mapsui draws a credit without a text as nothing, and ignores taps on a credit without an address
            tileLayer.Attribution.Text = string.Empty;
            tileLayer.Attribution.Url = null;

            Update(GetCredits(sourceName), IsSource(sourceName, TileCache.MapboxSourceName));
        }

        /// <summary>Removes the credits and the logo of Mapbox from the map.</summary>
        internal static void Hide()
        {
            Update([], false);
        }

        private static MapCredit[] GetCredits(string sourceName)
        {
            if (IsSource(sourceName, TileCache.OpenStreetMapSourceName))
            {
                return [MapCredit.Link(TileCache.GetString(Resource.String.credit_openstreetmap), OpenStreetMapCopyrightUrl)];
            }

            if (IsSource(sourceName, TileCache.MapboxSourceName))
            {
                return MapboxAttribution.GetCredits();
            }

            if (IsSource(sourceName, TileCache.ThunderforestSourceName))
            {
                return
                [
                    MapCredit.Link(TileCache.GetString(Resource.String.credit_thunderforest), ThunderforestUrl),
                    MapCredit.Link(TileCache.GetString(Resource.String.credit_openstreetmap_data), OpenStreetMapCopyrightUrl),
                ];
            }

            if (IsSource(sourceName, TileCache.StadiaMapsSourceName))
            {
                return
                [
                    MapCredit.Link(TileCache.GetString(Resource.String.credit_stadia_maps), StadiaMapsUrl),
                    MapCredit.Link(TileCache.GetString(Resource.String.credit_openmaptiles), OpenMapTilesUrl),
                    MapCredit.Link(TileCache.GetString(Resource.String.credit_openstreetmap), OpenStreetMapCopyrightUrl),
                ];
            }

            if (IsSource(sourceName, TileCache.CustomSourceName))
            {
                return GetCustomCredits();
            }

            return [];
        }

        /// <summary>The credit that the user entered for the Custom tile server. The address is only kept if it is a web address.</summary>
        private static MapCredit[] GetCustomCredits()
        {
            string text = Preferences.Get(CustomAttributionTextKey, string.Empty).Trim();
            string url = Preferences.Get(CustomAttributionUrlKey, string.Empty).Trim();
            if (text.Length == 0)
            {
                return [];
            }

            return [IsWebAddress(url) ? MapCredit.Link(text, url) : new MapCredit(text, null)];
        }

        /// <summary>
        /// Shows the credits and the logo, or hides them. They are in the layout of the map, so nothing is
        /// shown (or hidden) while the map has no view.
        /// </summary>
        private static void Update(MapCredit[] credits, bool showMapboxLogo)
        {
            //The map control and the credits are in the same layout
            if (Fragments.Fragment_map.MapControl?.Parent is not Android.Views.View root)
            {
                return;
            }

            TextView? creditsView = root.FindViewById<TextView>(Resource.Id.mapCredits);
            if (creditsView == null)
            {
                Log.Error("MapAttribution - The layout of the map has no credits");
                return;
            }

            MapboxAttribution.ShowLogo(root, showMapboxLogo);

            creditsView.Visibility = credits.Length > 0 ? Android.Views.ViewStates.Visible : Android.Views.ViewStates.Gone;
            creditsView.TextFormatted = BuildCredits(credits);
            creditsView.MovementMethod = LinkMovementMethod.Instance;
        }

        private static SpannableString BuildCredits(MapCredit[] credits)
        {
            var text = new SpannableString(string.Join(CreditSeparator, credits.Select(x => x.Text)));
            int start = 0;
            foreach (MapCredit credit in credits)
            {
                if (credit.GetUrl != null)
                {
                    text.SetSpan(new CreditSpan(credit.GetUrl), start, start + credit.Text.Length, SpanTypes.ExclusiveExclusive);
                }

                start += credit.Text.Length + CreditSeparator.Length;
            }

            return text;
        }

        /// <summary>A credit that opens its page when it is tapped. The page is asked for then, it can depend on what the map shows.</summary>
        private sealed class CreditSpan : ClickableSpan
        {
            private readonly Func<string> _getUrl;

            internal CreditSpan(Func<string> getUrl)
            {
                _getUrl = getUrl;
            }

            public override void OnClick(Android.Views.View widget)
            {
                try
                {
                    using var intent = new Intent(Intent.ActionView, Android.Net.Uri.Parse(_getUrl()));
                    widget.Context?.StartActivity(intent);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "MapAttribution - Failed to open the page of a credit");
                }
            }
        }

        private static bool IsWebAddress(string url)
        {
            return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        private static bool IsSource(string sourceName, string expected)
        {
            return sourceName.Equals(expected, StringComparison.OrdinalIgnoreCase);
        }
    }
}
