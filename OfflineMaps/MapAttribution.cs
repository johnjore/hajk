using BruTile;
using hajk.Fragments;
using Mapsui.Extensions;
using Mapsui.Tiling.Layers;
using Mapsui.Widgets.ButtonWidgets;

namespace hajk
{
    /// <summary>A credit that a tile provider requires on the map, and the page it links to.</summary>
    internal readonly record struct MapCredit(string Text, string Url);

    /// <summary>
    /// The credits that the tile providers require on the map. Mapsui shows one linked credit with a tile layer,
    /// the one in the tile source. Anything else a provider requires is a hyperlink widget on the map, except for
    /// Mapbox: its logo is an image, which Mapsui can't show, so Mapbox has views of its own (see MapboxAttribution).
    /// </summary>
    internal static class MapAttribution
    {
        internal const string CustomAttributionTextKey = "CustomAttributionText";
        internal const string CustomAttributionUrlKey = "CustomAttributionUrl";
        internal const string OpenStreetMapCopyrightUrl = "https://www.openstreetmap.org/copyright";

        private const string ThunderforestUrl = "https://www.thunderforest.com/";
        private const string StadiaMapsUrl = "https://stadiamaps.com/attribution/";
        private const string OpenMapTilesUrl = "https://openmaptiles.org/";

        //Distance between the credits and the edge of the map, and the height one credit takes (text, padding and a gap)
        private const double CreditMargin = 8;
        private const double CreditHeight = 22;

        /// <summary>
        /// A credit of the provider besides the one of the tile layer. The map has as many of these as the provider
        /// with the most credits needs, and they are reused when the tile layer is loaded again.
        /// </summary>
        private sealed class SupplementaryCreditWidget : HyperlinkWidget
        {
        }

        /// <summary>The credit that goes in the tile source, which Mapsui shows with the tile layer.</summary>
        internal static Attribution GetTileSourceCredit(string sourceName)
        {
            if (IsSource(sourceName, TileCache.OpenStreetMapSourceName))
            {
                return new Attribution(TileCache.GetString(Resource.String.credit_openstreetmap), OpenStreetMapCopyrightUrl);
            }

            if (IsSource(sourceName, TileCache.ThunderforestSourceName))
            {
                return new Attribution(TileCache.GetString(Resource.String.credit_thunderforest), ThunderforestUrl);
            }

            if (IsSource(sourceName, TileCache.StadiaMapsSourceName))
            {
                return new Attribution(TileCache.GetString(Resource.String.credit_stadia_maps), StadiaMapsUrl);
            }

            if (IsSource(sourceName, TileCache.CustomSourceName))
            {
                return GetCustomCredit();
            }

            //Mapbox has no credit in the tile source: MapboxAttribution shows its logo and credits
            return new Attribution();
        }

        /// <summary>
        /// Shows the credits of the tile source on the map: the credit of the tile layer, the other credits of the
        /// provider, and the logo and credits of Mapbox, or none of Mapbox's if the map doesn't use Mapbox.
        /// </summary>
        internal static void Apply(Mapsui.Map map, TileLayer tileLayer, string sourceName)
        {
            tileLayer.Attribution.Margin = new Mapsui.MRect(CreditMargin);

            if (string.IsNullOrEmpty(tileLayer.Attribution.Url))
            {
                //Mapsui opens the address of a credit when it is tapped. An empty one opens an empty "Open with" dialog, none is ignored
                tileLayer.Attribution.Url = null;
            }

            ShowSupplementaryCredits(map, GetSupplementaryCredits(sourceName));
            MapboxAttribution.Update(IsSource(sourceName, TileCache.MapboxSourceName));
        }

        private static MapCredit[] GetSupplementaryCredits(string sourceName)
        {
            if (IsSource(sourceName, TileCache.ThunderforestSourceName))
            {
                return [new MapCredit(TileCache.GetString(Resource.String.credit_openstreetmap_data), OpenStreetMapCopyrightUrl)];
            }

            if (IsSource(sourceName, TileCache.StadiaMapsSourceName))
            {
                return
                [
                    new MapCredit(TileCache.GetString(Resource.String.credit_openmaptiles), OpenMapTilesUrl),
                    new MapCredit(TileCache.GetString(Resource.String.credit_openstreetmap), OpenStreetMapCopyrightUrl),
                ];
            }

            return [];
        }

        /// <summary>
        /// Mapsui keeps the widgets of a map in a queue, nothing can be taken out of it. So the widgets stay on the
        /// map, and the ones that are not needed are emptied and switched off. Both are needed: Mapsui draws a
        /// widget that is switched off, and only ignores its taps.
        /// </summary>
        private static void ShowSupplementaryCredits(Mapsui.Map map, MapCredit[] credits)
        {
            List<SupplementaryCreditWidget> widgets = map.Widgets.OfType<SupplementaryCreditWidget>().ToList();
            while (widgets.Count < credits.Length)
            {
                var widget = new SupplementaryCreditWidget();
                map.Widgets.Add(widget);
                widgets.Add(widget);
            }

            for (int i = 0; i < widgets.Count; i++)
            {
                bool used = i < credits.Length;

                //Right and bottom is where Mapsui puts a widget unless told otherwise, as it does with the credit of the tile layer. Stacked above it
                widgets[i].Enabled = used;
                widgets[i].Text = used ? credits[i].Text : string.Empty;
                widgets[i].Url = used ? credits[i].Url : null;
                widgets[i].Margin = new Mapsui.MRect(CreditMargin, CreditMargin + (i + 1) * CreditHeight);
            }
        }

        /// <summary>The credit that the user entered for the Custom tile server. The address is only kept if it is a web address.</summary>
        private static Attribution GetCustomCredit()
        {
            string text = Preferences.Get(CustomAttributionTextKey, string.Empty).Trim();
            string url = Preferences.Get(CustomAttributionUrlKey, string.Empty).Trim();

            return new Attribution(text, IsWebAddress(url) ? url : string.Empty);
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
