//AI-OVERHAULED (Claude, 2026-12-06): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
namespace hajk
{
    /// <summary>
    /// Keeps the rotation the compass button must have to point to north. The sensor only runs between <see cref="EnableCompass"/> and
    /// <see cref="DisableCompass"/>, as it uses battery.
    /// </summary>
    internal static class CompassData
    {
        private static double _rotationAngle;

        /// <summary>
        /// The angle in degrees, 0 up to (not including) 360, to rotate the compass button by. 0 until the first reading.
        /// </summary>
        public static double GetRotationAngle()
        {
            //Written by the sensor thread, read by the UI thread
            return Volatile.Read(ref _rotationAngle);
        }

        /// <summary>
        /// Starts the compass sensor. Does nothing if the device has none, or if it is already running.
        /// </summary>
        public static void EnableCompass()
        {
            try
            {
                if (!Compass.Default.IsSupported)
                {
                    Serilog.Log.Information("Compass - The device has no compass");
                    return;
                }

                if (Compass.Default.IsMonitoring)
                {
                    return;
                }

                Compass.Default.ReadingChanged += OnCompassReadingChanged;
                Compass.Default.Start(SensorSpeed.UI, applyLowPassFilter: true);
            }
            catch (Exception ex)
            {
                //Do not leave the handler behind when the sensor did not start
                Compass.Default.ReadingChanged -= OnCompassReadingChanged;
                Serilog.Log.Error(ex, "Compass - Failed to start the compass");
            }
        }

        /// <summary>
        /// Stops the compass sensor. Does nothing if it is not running.
        /// </summary>
        public static void DisableCompass()
        {
            try
            {
                Compass.Default.ReadingChanged -= OnCompassReadingChanged;

                if (Compass.Default.IsSupported && Compass.Default.IsMonitoring)
                {
                    Compass.Default.Stop();
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Compass - Failed to stop the compass");
            }
        }

        private static void OnCompassReadingChanged(object? sender, CompassChangedEventArgs e)
        {
            Volatile.Write(ref _rotationAngle, (360 - e.Reading.HeadingMagneticNorth) % 360);
        }
    }
}
