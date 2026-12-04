//AI-OVERHAULED (Claude, 2026-12-03): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.

using Google.Android.Material.FloatingActionButton;
using hajk.Fragments;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Nts.Extensions;
using Mapsui.Projections;
using Mapsui.Styles;
using Serilog;

namespace hajk
{
    /// <summary>
    /// Shows the current location on the map: a circle that is red while a track is being recorded and blue otherwise.
    /// Everything here touches the map and the views, so it must be called on the main thread.
    /// </summary>
    internal static class LocationUpdater
    {
        private const string LocationLayerName = "Location";

        /// <summary>Moves the location marker to the location, and optionally centers the map on it.</summary>
        /// <param name="navigate">True to center the map on the location. The map is then locked to it if "TrackLocation" is on.</param>
        public static void UpdateLocationMarker(bool navigate, Android.Locations.Location location)
        {
            try
            {
                MPoint? position = SphericalMercator.FromLonLat(location.Longitude, location.Latitude).ToMPoint();
                if (position == null)
                {
                    return;
                }

                if (Fragment_map.map.Layers.FindLayer(LocationLayerName).FirstOrDefault() is WritableLayer layer)
                {
                    layer.Clear();
                    layer.Add(CreateLocationMarker(position));
                    layer.DataHasChanged();
                }
                else
                {
                    Fragment_map.map.Layers.Add(CreateLocationLayer(position));
                }

                if (navigate)
                {
                    var navigator = Fragment_map.map.Navigator;
                    navigator.PanLock = false;
                    navigator.RotationLock = false;
                    navigator.CenterOn(position);

                    if (Preferences.Get("TrackLocation", false))
                    {
                        navigator.PanLock = true;
                        navigator.RotationLock = true;
                    }
                }

                FloatingActionButton? compass = Platform.CurrentActivity?.FindViewById<FloatingActionButton>(Microsoft.Maui.Resource.Id.fabCompass);
                if (compass != null)
                {
                    compass.Rotation = (float)CompassData.GetRotationAngle();
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "LocationUpdater - UpdateLocationMarker()");
            }
        }

        private static WritableLayer CreateLocationLayer(MPoint position)
        {
            WritableLayer layer = new()
            {
                Name = LocationLayerName,
                Style = null,
            };

            layer.Add(CreateLocationMarker(position));
            return layer;
        }

        private static PointFeature CreateLocationMarker(MPoint position)
        {
            PointFeature feature = new(position);

            Mapsui.Styles.Color colour = RecordTrack.IsRecording ? Mapsui.Styles.Color.Red : Mapsui.Styles.Color.Blue;
            feature.Styles.Add(new SymbolStyle
            {
                SymbolScale = 1.5f,
                Fill = null,
                Outline = new Pen { Color = colour, Width = 2.0 }
            });

            return feature;
        }
    }
}
