using System.Globalization;
using Android.OS;
using Android.Views;
using Android.Widget;
using Serilog;

namespace hajk.Fragments
{
    /// <summary>
    /// Dialog that adds rogaining POIs from a printed map. The position is read from the map as the UTM grid line (in km)
    /// plus the offset from that grid line (in mm on the paper). The dialog stays open after a POI has been added,
    /// so that the next POI of the same map can be entered right away.
    /// </summary>
    public class Fragment_rogaining_poi : AndroidX.Fragment.App.DialogFragment
    {
        //Preferences that hold the zone and scale of the map, used as the default for the next POI
        private const string MapScaleKey = "mapScale";
        private const string MapUtmZoneKey = "mapUTMZone";

        //UTM latitude bands. I and O are not used
        private const string LatitudeBands = "CDEFGHJKLMNPQRSTUVWX";

        private sealed record InputFields(EditText Zone, EditText Scale, EditText GridX, EditText GridY, EditText OffsetX, EditText OffsetY);

        private readonly record struct UtmInput(int ZoneNumber, string LatitudeBand, long Scale, long GridXKm, long GridYKm, long OffsetXMm, long OffsetYMm);

        public override Android.Views.View? OnCreateView(LayoutInflater? inflater, ViewGroup? container, Bundle? savedInstanceState)
        {
            Android.Views.View? view = inflater?.Inflate(Resource.Layout.fragment_rogaining_poi, container, false);
            if (view == null)
            {
                return null;
            }

            view.SetBackgroundColor(Android.Graphics.Color.White);
            Dialog?.Window?.RequestFeature(WindowFeatures.NoTitle);
            Dialog?.Window?.SetSoftInputMode(SoftInput.AdjustResize);
            Dialog?.SetCanceledOnTouchOutside(false);

            Android.Widget.Button? cancelButton = view.FindViewById<Android.Widget.Button>(Resource.Id.btnCancel);
            if (cancelButton != null)
            {
                cancelButton.Click += (_, _) => Dismiss();
            }

            Android.Widget.Button? addButton = view.FindViewById<Android.Widget.Button>(Resource.Id.btnAddPOI);
            InputFields? fields = FindFields(view);
            if (addButton == null || fields == null)
            {
                Log.Error("Fragment_rogaining_poi - A view is missing in the layout");
                return view;
            }

            fields.Zone.Text = Preferences.Get(MapUtmZoneKey, Fragment_Preferences.DefaultUTMZone);
            fields.Scale.Text = Preferences.Get(MapScaleKey, Fragment_Preferences.DefaultMapScale).ToString(CultureInfo.InvariantCulture);

            addButton.Click += async (_, _) => await AddPoiAsync(fields, addButton);

            return view;
        }

        private static InputFields? FindFields(Android.Views.View view)
        {
            EditText? zone = view.FindViewById<EditText>(Resource.Id.editUTMZone);
            EditText? scale = view.FindViewById<EditText>(Resource.Id.editMapScale);
            EditText? gridX = view.FindViewById<EditText>(Resource.Id.editUTMX);
            EditText? gridY = view.FindViewById<EditText>(Resource.Id.editUTMY);
            EditText? offsetX = view.FindViewById<EditText>(Resource.Id.editOffsetX);
            EditText? offsetY = view.FindViewById<EditText>(Resource.Id.editOffsetY);

            return zone != null && scale != null && gridX != null && gridY != null && offsetX != null && offsetY != null
                ? new InputFields(zone, scale, gridX, gridY, offsetX, offsetY)
                : null;
        }

        private async Task AddPoiAsync(InputFields fields, Android.Widget.Button addButton)
        {
            if (!TryReadInput(fields, out UtmInput input))
            {
                return;
            }

            addButton.Enabled = false;
            try
            {
                //The input is valid, so zone and scale are the defaults for the next POI
                Preferences.Set(MapScaleKey, input.Scale);
                Preferences.Set(MapUtmZoneKey, $"{input.ZoneNumber}{input.LatitudeBand}");

                //The map is printed at 1:scale, so n mm on the paper are n * scale / 1000 meters on the ground. The grid lines are in km
                double easting_m = input.GridXKm * 1000.0 + input.OffsetXMm * (double)input.Scale / 1000.0;
                double northing_m = input.GridYKm * 1000.0 + input.OffsetYMm * (double)input.Scale / 1000.0;

                int id = await GPX.UTMHelpers.AddRogainingPOIAsync(input.ZoneNumber, input.LatitudeBand, easting_m, northing_m);
                if (id <= 0)
                {
                    Log.Error("Fragment_rogaining_poi - The POI at zone {Zone}{Band}, {Easting} / {Northing} was not saved", input.ZoneNumber, input.LatitudeBand, easting_m, northing_m);
                    Utils.Misc.ShowToast(Android.App.Application.Context.GetString(Resource.String.failed_to_add_poi_database));
                    return;
                }

                Utils.Misc.ShowToast(Android.App.Application.Context.GetString(Resource.String.added_poi_database));

                //Ready for the next POI of the same map
                fields.OffsetX.Text = string.Empty;
                fields.OffsetY.Text = string.Empty;
                fields.GridX.RequestFocus();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Fragment_rogaining_poi - Failed to add the rogaining POI");
                Utils.Misc.ShowToast(Android.App.Application.Context.GetString(Resource.String.failed_to_add_poi_database));
            }
            finally
            {
                addButton.Enabled = true;
            }
        }

        /// <summary>
        /// Reads and checks all fields. Every field with a problem shows what is wrong with it, and the first of them gets the focus.
        /// </summary>
        private static bool TryReadInput(InputFields fields, out UtmInput input)
        {
            foreach (EditText editField in new[] { fields.Zone, fields.Scale, fields.GridX, fields.GridY, fields.OffsetX, fields.OffsetY })
            {
                editField.Error = null;
            }

            List<(EditText Field, string Message)> problems = new();

            if (!TryParseZone(fields.Zone.Text, out int zoneNumber, out string latitudeBand))
            {
                problems.Add((fields.Zone, Android.App.Application.Context.GetString(Resource.String.zone_number_and_letter_example)));
            }

            if (!TryParseNumber(fields.Scale.Text, out long scale) || scale <= 0)
            {
                problems.Add((fields.Scale, Android.App.Application.Context.GetString(Resource.String.map_scale_example)));
            }

            if (!TryParseNumber(fields.GridX.Text, out long gridX))
            {
                problems.Add((fields.GridX, Android.App.Application.Context.GetString(Resource.String.required)));
            }

            if (!TryParseNumber(fields.GridY.Text, out long gridY))
            {
                problems.Add((fields.GridY, Android.App.Application.Context.GetString(Resource.String.required)));
            }

            if (!TryParseNumber(fields.OffsetX.Text, out long offsetX))
            {
                problems.Add((fields.OffsetX, Android.App.Application.Context.GetString(Resource.String.required)));
            }

            if (!TryParseNumber(fields.OffsetY.Text, out long offsetY))
            {
                problems.Add((fields.OffsetY, Android.App.Application.Context.GetString(Resource.String.required)));
            }

            if (problems.Count > 0)
            {
                foreach ((EditText problemField, string message) in problems)
                {
                    problemField.Error = message;
                }

                problems[0].Field.RequestFocus();
                input = default;
                return false;
            }

            input = new UtmInput(zoneNumber, latitudeBand, scale, gridX, gridY, offsetX, offsetY);
            return true;
        }

        private static bool TryParseNumber(string? text, out long value)
        {
            return long.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>
        /// Splits a UTM zone like "54H" into the zone number (1 to 60) and the latitude band (a letter).
        /// </summary>
        private static bool TryParseZone(string? text, out int zoneNumber, out string latitudeBand)
        {
            zoneNumber = 0;
            latitudeBand = string.Empty;

            string zone = text?.Trim().ToUpperInvariant() ?? string.Empty;
            if (zone.Length < 2)
            {
                return false;
            }

            char band = zone[^1];
            if (!LatitudeBands.Contains(band))
            {
                return false;
            }

            if (!int.TryParse(zone.AsSpan(0, zone.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number is < 1 or > 60)
            {
                return false;
            }

            zoneNumber = number;
            latitudeBand = band.ToString();
            return true;
        }
    }
}
