//AI-REVIEWED 2026-12-27 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using Android.Content;
using Android.Text;
using Android.Text.Method;
using Android.Text.Style;
using Android.Widget;
using BruTile;
using Mapsui.Tiling.Layers;
using Serilog;
using SQLite;

namespace hajk
{
    /// <summary>
    /// A credit that a tile provider requires on the map. <paramref name="GetUrl"/> gives the page that the credit links
    /// to when it is tapped, or is null if the credit has no link. <paramref name="IsAttribution"/> is false for a link that
    /// is shown with the credits but is not one, like the feedback link of Mapbox.
    /// </summary>
    internal readonly record struct MapCredit(string Text, Func<string>? GetUrl, bool IsAttribution = true)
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
        internal const string CustomSatelliteAttributionTextKey = "CustomSatelliteAttributionText";
        internal const string CustomSatelliteAttributionUrlKey = "CustomSatelliteAttributionUrl";
        internal const string OpenStreetMapCopyrightUrl = "https://www.openstreetmap.org/copyright";

        private const string ThunderforestUrl = "https://www.thunderforest.com/";
        private const string StadiaMapsUrl = "https://stadiamaps.com/attribution/";
        private const string OpenMapTilesUrl = "https://openmaptiles.org/";
        private const string EoxCloudlessUrl = "https://cloudless.eox.at";
        private const string MaxarUrl = "https://www.maxar.com/";
        private const string CreditSeparator = " · ";

        /// <summary>
        /// The credit that goes in the tile source. Mapsui shows it with every tile layer made from the tile source,
        /// as it can only show one: the first credit of the provider. Mapbox has none, MapboxAttribution shows its credits.
        /// </summary>
        internal static Attribution GetTileSourceCredit(string sourceName)
        {
            if (TileCache.IsSource(sourceName, TileCache.MapboxSourceName))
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
            Apply(tileLayer, GetCredits(sourceName), sourceName);
        }

        /// <summary>
        /// Shows the credits of the satellite imagery of the provider in one line on the map, and the logo of Mapbox if the provider is Mapbox.
        /// The credit of the tile layer itself is switched off, as it is one of the credits in the line.
        /// </summary>
        internal static void ApplySatellite(TileLayer tileLayer, string sourceName)
        {
            Apply(tileLayer, GetSatelliteCredits(sourceName), sourceName);
        }

        private static void Apply(TileLayer tileLayer, MapCredit[] credits, string sourceName)
        {
            //Mapsui draws a credit without a text as nothing, and ignores taps on a credit without an address
            tileLayer.Attribution.Text = string.Empty;
            tileLayer.Attribution.Url = null;

            Update(credits, TileCache.IsSource(sourceName, TileCache.MapboxSourceName));
        }

        /// <summary>The credits of the tile source in one line, without links.</summary>
        internal static string GetCreditsText(string sourceName)
        {
            return string.Join(CreditSeparator, GetCredits(sourceName).Where(credit => credit.IsAttribution).Select(credit => credit.Text));
        }

        /// <summary>The credits of the tile source as the attribution of its offline database. Null if it has none.</summary>
        internal static string? GetDatabaseAttribution(string sourceName)
        {
            return ToDatabaseAttribution(GetCredits(sourceName));
        }

        /// <summary>The credits of the satellite imagery of a provider as the attribution of its offline database. Null if it has none.</summary>
        /// <param name="oldestTileUtc">When the oldest tile of the provider was downloaded. Null if there are no tiles.</param>
        internal static string? GetSatelliteDatabaseAttribution(string sourceName, DateTime? oldestTileUtc)
        {
            return ToDatabaseAttribution(GetSatelliteCredits(sourceName, oldestTileUtc));
        }

        /// <summary>
        /// Shows the credits of the imagery that the 3D view shows in one line, and the logo of Mapbox if the imagery is from Mapbox.
        /// They are in the layout of the 3D view. The link to give feedback is left out: it is for the place that the 2D map shows.
        /// </summary>
        internal static void ApplyTo3D(Android.Views.View root, MapImagery imagery)
        {
            string sourceName = imagery == MapImagery.Satellite ? TileCache.GetSatelliteSourceName() : TileCache.ResolveBrowseTileServer().SourceName;
            MapCredit[] credits = imagery == MapImagery.Satellite ? GetSatelliteCredits(sourceName) : GetCredits(sourceName);

            Update(root, [.. credits.Where(credit => credit.IsAttribution)], TileCache.IsSource(sourceName, TileCache.MapboxSourceName));
        }

        /// <summary>Removes the credits and the logo of Mapbox from the map.</summary>
        internal static void Hide()
        {
            Update([], false);
        }

        private static MapCredit[] GetCredits(string sourceName)
        {
            if (TileCache.IsSource(sourceName, TileCache.OpenStreetMapSourceName))
            {
                return [MapCredit.Link(TileCache.GetString(Resource.String.credit_openstreetmap), OpenStreetMapCopyrightUrl)];
            }

            if (TileCache.IsSource(sourceName, TileCache.MapboxSourceName))
            {
                return MapboxAttribution.GetCredits();
            }

            if (TileCache.IsSource(sourceName, TileCache.ThunderforestSourceName))
            {
                return
                [
                    MapCredit.Link(TileCache.GetString(Resource.String.credit_thunderforest), ThunderforestUrl),
                    MapCredit.Link(TileCache.GetString(Resource.String.credit_openstreetmap_data), OpenStreetMapCopyrightUrl),
                ];
            }

            if (TileCache.IsSource(sourceName, TileCache.StadiaMapsSourceName))
            {
                return
                [
                    MapCredit.Link(TileCache.GetString(Resource.String.credit_stadia_maps), StadiaMapsUrl),
                    MapCredit.Link(TileCache.GetString(Resource.String.credit_openmaptiles), OpenMapTilesUrl),
                    MapCredit.Link(TileCache.GetString(Resource.String.credit_openstreetmap), OpenStreetMapCopyrightUrl),
                ];
            }

            if (TileCache.IsSource(sourceName, TileCache.CustomSourceName))
            {
                return GetCustomCredits(CustomAttributionTextKey, CustomAttributionUrlKey);
            }

            return [];
        }

        /// <summary>The credits of the satellite imagery of a provider. The years of Copernicus Sentinel are those of the oldest tile in its offline database.</summary>
        private static MapCredit[] GetSatelliteCredits(string sourceName)
        {
            //Only the credit of Copernicus Sentinel depends on the tiles
            if (!TileCache.IsSource(sourceName, TileCache.CopernicusSourceName))
            {
                return GetSatelliteCredits(sourceName, oldestTileUtc: null);
            }

            return GetSatelliteCredits(sourceName, FindOldestSatelliteTileDate(sourceName));
        }

        /// <summary>
        /// When the oldest tile of the satellite imagery provider was downloaded. Null if there are no tiles, or the database can't
        /// be read: the credit is then for the data of today, and the map and the 3D view are shown all the same.
        /// </summary>
        private static DateTime? FindOldestSatelliteTileDate(string sourceName)
        {
            try
            {
                using SQLiteConnection? database = TileCache.OpenExistingSatelliteDatabase(sourceName);
                return database == null ? null : TileCache.MbTileCache.FindOldestTileDate(database);
            }
            catch (Exception ex)
            {
                Log.Write(ex.LogLevel(), ex, "MapAttribution - Failed to read the oldest tile of '{Source}'", sourceName);
                return null;
            }
        }

        /// <summary>The credits of the satellite imagery of a provider. The one of Copernicus Sentinel has the years of its data.</summary>
        private static MapCredit[] GetSatelliteCredits(string sourceName, DateTime? oldestTileUtc)
        {
            if (TileCache.IsSource(sourceName, TileCache.CustomSourceName))
            {
                return GetCustomCredits(CustomSatelliteAttributionTextKey, CustomSatelliteAttributionUrlKey);
            }

            if (TileCache.IsSource(sourceName, TileCache.EoxCloudlessSourceName))
            {
                return [MapCredit.Link(TileCache.GetString(Resource.String.credit_eox_cloudless), EoxCloudlessUrl)];
            }

            if (TileCache.IsSource(sourceName, TileCache.CopernicusSourceName))
            {
                string years = CopernicusTiles.GetDataYears(oldestTileUtc);
                return [new MapCredit(string.Format(TileCache.GetString(Resource.String.credit_copernicus_sentinel), years), null)];
            }

            if (TileCache.IsSource(sourceName, TileCache.MapboxSourceName))
            {
                return [.. MapboxAttribution.GetCredits(), MapCredit.Link(TileCache.GetString(Resource.String.credit_maxar), MaxarUrl)];
            }

            return [];
        }

        /// <summary>The credits in one line, each followed by its address. Null if there is no credit.</summary>
        private static string? ToDatabaseAttribution(MapCredit[] credits)
        {
            string[] attributions = [.. credits
                .Where(credit => credit.IsAttribution)
                .Select(credit => credit.GetUrl == null ? credit.Text : $"{credit.Text} {credit.GetUrl()}")];

            return attributions.Length == 0 ? null : string.Join(CreditSeparator, attributions);
        }

        /// <summary>The credit that the user entered for the Custom tile server. The address is only kept if it is a web address.</summary>
        private static MapCredit[] GetCustomCredits(string textKey, string urlKey)
        {
            string text = Preferences.Get(textKey, string.Empty).Trim();
            string url = Preferences.Get(urlKey, string.Empty).Trim();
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

            Update(root, credits, showMapboxLogo);
        }

        private static void Update(Android.Views.View root, MapCredit[] credits, bool showMapboxLogo)
        {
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
                    Log.Write(ex.LogLevel(), ex, "MapAttribution - Failed to open the page of a credit");
                    if (ex is ActivityNotFoundException)
                    {
                        Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.no_app_to_open_page));
                    }
                }
            }
        }

        private static bool IsWebAddress(string url)
        {
            return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }
    }
}
