//AI-REVIEWED 2026-12-26 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
namespace hajk
{
    /// <summary>
    /// Rotates the compass button so that its arrow points to true north, however the phone is held: flat, upright, or turned to landscape.
    /// The sensor only runs between <see cref="EnableCompass"/> and <see cref="DisableCompass"/>, as it uses battery.
    /// Everything here runs on the main thread: the sensor reports there, and so does <see cref="UpdateLocation"/>.
    /// </summary>
    internal static class CompassData
    {
        // Each reading takes this share of the way to the new direction, which keeps the arrow from shaking
        private const double SmoothingFactor = 0.25;

        // Changes smaller than this are not worth redrawing the button for
        private const double MinimumChangeDegrees = 0.5;

        // The declination only changes slowly with the position, so it is not worked out again for a smaller move than this
        private const double DeclinationRefreshDegrees = 0.1;

        private static HeadingListener? _listener;
        private static Android.Hardware.SensorManager? _sensorManager;

        /// <summary>
        /// Whether the device has the magnetic-field sensor needed for a reliable compass heading,
        /// as well as the rotation-vector sensor used to determine the phone's orientation.
        /// </summary>
        public static bool IsAvailable
        {
            get
            {
                try
                {
                    var sensorManager = Android.App.Application.Context.GetSystemService(Android.Content.Context.SensorService) as Android.Hardware.SensorManager;
                    return sensorManager?.GetDefaultSensor(Android.Hardware.SensorType.MagneticField) != null
                        && sensorManager.GetDefaultSensor(Android.Hardware.SensorType.RotationVector) != null;
                }
                catch (Exception ex)
                {
                    Serilog.Log.Error(ex, "Compass - Failed to check sensor availability");
                    return false;
                }
            }
        }

        // How far magnetic north is to the east of true north, in degrees. Zero until the first location, which makes the arrow point to magnetic north
        private static float _declination;
        private static bool _hasDeclination;
        private static double _declinationLatitude;
        private static double _declinationLongitude;

        /// <summary>
        /// Starts the compass sensor, which rotates the button. Does nothing if the device has none.
        /// </summary>
        public static void EnableCompass(Android.Views.View? compassButton)
        {
            try
            {
                //Also covers a button that has been replaced since
                DisableCompass();

                if (compassButton == null)
                {
                    return;
                }

                Android.Hardware.SensorManager? sensorManager = Android.App.Application.Context.GetSystemService(Android.Content.Context.SensorService) as Android.Hardware.SensorManager;

                //A rotation vector alone is not proof of a compass: require a magnetic-field sensor for north
                Android.Hardware.Sensor? magneticFieldSensor = sensorManager?.GetDefaultSensor(Android.Hardware.SensorType.MagneticField);
                Android.Hardware.Sensor? sensor = sensorManager?.GetDefaultSensor(Android.Hardware.SensorType.RotationVector);
                if (sensorManager == null || magneticFieldSensor == null || sensor == null)
                {
                    compassButton.Visibility = Android.Views.ViewStates.Gone;
                    Serilog.Log.Information("Compass - The device has no compass");
                    return;
                }

                HeadingListener listener = new(compassButton);
                if (!sensorManager.RegisterListener(listener, sensor, Android.Hardware.SensorDelay.Ui))
                {
                    listener.Dispose();
                    Serilog.Log.Information("Compass - The compass sensor could not be started");
                    return;
                }

                _sensorManager = sensorManager;
                _listener = listener;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Compass - Failed to start the compass");
            }
        }

        /// <summary>
        /// Stops the compass sensor. Does nothing if it is not running.
        /// </summary>
        public static void DisableCompass()
        {
            HeadingListener? listener = _listener;
            if (listener == null)
            {
                return;
            }

            try
            {
                _sensorManager?.UnregisterListener(listener);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Compass - Failed to stop the compass");
            }
            finally
            {
                //The listener holds on to the button, so do not keep it
                listener.Dispose();
                _listener = null;
                _sensorManager = null;
            }
        }

        /// <summary>
        /// The sensor points to magnetic north, which is not where the map's north is. Uses the location to correct for that.
        /// </summary>
        public static void UpdateLocation(Android.Locations.Location location)
        {
            try
            {
                if (_hasDeclination
                    && Math.Abs(location.Latitude - _declinationLatitude) < DeclinationRefreshDegrees
                    && Math.Abs(location.Longitude - _declinationLongitude) < DeclinationRefreshDegrees)
                {
                    return;
                }

                float altitude = location.HasAltitude ? (float)location.Altitude : 0f;
                using Android.Hardware.GeomagneticField field = new((float)location.Latitude, (float)location.Longitude, altitude, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

                _declination = field.Declination;
                _declinationLatitude = location.Latitude;
                _declinationLongitude = location.Longitude;
                _hasDeclination = true;
                Serilog.Log.Debug("Compass - Magnetic declination is {Declination:0.0} degrees", _declination);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Compass - Failed to work out the magnetic declination");
            }
        }

        private static double Normalize(double degrees)
        {
            return ((degrees % 360) + 360) % 360;
        }

        private sealed class HeadingListener : Java.Lang.Object, Android.Hardware.ISensorEventListener
        {
            private readonly Android.Views.View _button;
            private readonly float[] _vector = new float[4];
            private readonly float[] _matrix = new float[9];
            private bool _hasAngle;
            private double _angle;

            public HeadingListener(Android.Views.View button)
            {
                _button = button;
            }

            public void OnAccuracyChanged(Android.Hardware.Sensor? sensor, Android.Hardware.SensorStatus accuracy)
            {
                Serilog.Log.Debug("Compass - Accuracy is now {Accuracy}", accuracy);
            }

            public void OnSensorChanged(Android.Hardware.SensorEvent? e)
            {
                try
                {
                    IList<float>? values = e?.Values;
                    if (values == null || values.Count < 4)
                    {
                        return;
                    }

                    //Only the first four values are the rotation. Some devices add more, which getRotationMatrixFromVector() does not take
                    for (int i = 0; i < _vector.Length; i++)
                    {
                        _vector[i] = values[i];
                    }

                    //Turns a direction on the phone into east, north and up. Each row is a world axis, each column a phone axis (x: right, y: top, z: out of the screen)
                    Android.Hardware.SensorManager.GetRotationMatrixFromVector(_matrix, _vector);

                    //The arrow is drawn on the screen, so what counts is where the top of the screen is. The screen's top is the phone's x or y axis when it is turned
                    Android.Views.SurfaceOrientation screen = _button.Display?.Rotation ?? Android.Views.SurfaceOrientation.Rotation0;
                    int column = screen is Android.Views.SurfaceOrientation.Rotation90 or Android.Views.SurfaceOrientation.Rotation270 ? 0 : 1;
                    double sign = screen is Android.Views.SurfaceOrientation.Rotation180 or Android.Views.SurfaceOrientation.Rotation270 ? -1 : 1;
                    double topEast = sign * _matrix[column];
                    double topNorth = sign * _matrix[3 + column];

                    //With the phone upright the top of the screen points at the sky and has no direction, so use the way the back of the phone faces
                    double backEast = -_matrix[2];
                    double backNorth = -_matrix[5];

                    //Whichever of the two lies the most along the ground has the most reliable direction
                    bool useTop = (topEast * topEast) + (topNorth * topNorth) >= (backEast * backEast) + (backNorth * backNorth);
                    double east = useTop ? topEast : backEast;
                    double north = useTop ? topNorth : backNorth;

                    double magneticHeading = Math.Atan2(east, north) * 180 / Math.PI;
                    double trueHeading = magneticHeading + _declination;

                    //The arrow turns away from the direction the phone faces
                    double target = Normalize(-trueHeading);

                    if (!_hasAngle)
                    {
                        _angle = target;
                        _hasAngle = true;
                    }
                    else
                    {
                        //The shortest way round, -180 up to 180
                        double difference = ((target - _angle + 540) % 360) - 180;
                        if (Math.Abs(difference) < MinimumChangeDegrees)
                        {
                            return;
                        }

                        _angle = Normalize(_angle + (SmoothingFactor * difference));
                    }

                    _button.Rotation = (float)_angle;
                }
                catch (Exception ex)
                {
                    Serilog.Log.Error(ex, "Compass - OnSensorChanged()");
                }
            }
        }
    }
}
