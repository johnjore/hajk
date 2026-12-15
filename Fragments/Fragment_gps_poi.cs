using Android.OS;
using Android.Views;
using Android.Widget;
using CoordinateSharp;
using hajk.Data;
using hajk.Models;
using Serilog;

namespace hajk.Fragments
{
    /// <summary>
    /// Dialog that adds a POI at a position the user types in as Lat/Lng. Every format that CoordinateSharp can parse is accepted.
    /// The dialog stays open while the text is not a position, so the text can be corrected instead of typed again.
    /// </summary>
    public class Fragment_gps_poi : AndroidX.Fragment.App.DialogFragment
    {
        private static readonly string PoiName = Android.App.Application.Context.GetString(Resource.String.manual_entry);
        private static readonly string PoiDescription = Android.App.Application.Context.GetString(Resource.String.latitude_longitude);

        public override Android.Views.View? OnCreateView(LayoutInflater? inflater, ViewGroup? container, Bundle? savedInstanceState)
        {
            Android.Views.View? view = inflater?.Inflate(Resource.Layout.fragment_gps_poi, container, false);
            if (view == null)
            {
                return null;
            }

            view.SetBackgroundColor(Android.Graphics.Color.White);
            Dialog?.Window?.RequestFeature(WindowFeatures.NoTitle);
            Dialog?.Window?.SetSoftInputMode(SoftInput.AdjustResize);
            Dialog?.SetCanceledOnTouchOutside(false);

            EditText? positionField = view.FindViewById<EditText>(Resource.Id.editLatLonZone);
            positionField?.RequestFocus();

            Android.Widget.Button? cancelButton = view.FindViewById<Android.Widget.Button>(Resource.Id.btnCancel);
            if (cancelButton != null)
            {
                cancelButton.Click += (_, _) => Dismiss();
            }

            Android.Widget.Button? addButton = view.FindViewById<Android.Widget.Button>(Resource.Id.btnAddGPSPOI);
            if (addButton != null && positionField != null)
            {
                addButton.Click += async (_, _) => await AddPoiAsync(positionField, addButton);
            }

            return view;
        }

        private async Task AddPoiAsync(EditText positionField, Android.Widget.Button addButton)
        {
            string input = positionField.Text?.Trim() ?? string.Empty;
            if (!Coordinate.TryParse(input, out Coordinate coordinate))
            {
                //The dialog stays open, so the user can correct the text
                Log.Information("Fragment_gps_poi - '{Input}' is not a position", input);
                positionField.Error = Android.App.Application.Context.GetString(Resource.String.invalid_position);
                positionField.RequestFocus();
                return;
            }

            addButton.Enabled = false;
            try
            {
                Log.Information("Fragment_gps_poi - Converted '{Input}' to '{Coordinate}'", input, coordinate);

                GPXDataPOI poi = new()
                {
                    Name = PoiName,
                    Description = PoiDescription,
                    Symbol = null,
                    Lat = (decimal)coordinate.Latitude.DecimalDegree,
                    Lon = (decimal)coordinate.Longitude.DecimalDegree,
                };

                if (await POIDatabase.SavePOIAsync(poi) <= 0)
                {
                    Log.Error("Fragment_gps_poi - The POI at '{Coordinate}' was not saved", coordinate);
                    Utils.Misc.ShowToast(Android.App.Application.Context.GetString(Resource.String.failed_to_add_poi));
                    addButton.Enabled = true;
                    return;
                }

                //The user may have left the dialog while the POI was saved
                if (IsAdded)
                {
                    DismissAllowingStateLoss();
                }

                Utils.Misc.ShowToast(string.Format(Android.App.Application.Context.GetString(Resource.String.added_poi), coordinate));
                await DisplayMapItems.AddPOIToMapAsync();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Fragment_gps_poi - Failed to add the POI at '{Input}'", input);
                Utils.Misc.ShowToast(Android.App.Application.Context.GetString(Resource.String.failed_to_add_poi));
                addButton.Enabled = true;
            }
        }
    }
}
