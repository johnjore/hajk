
using Android.App;
using Android.Content;
using Android.Locations;
using Android.OS;
using Android.Runtime;
using AndroidX.Core.App;
using hajk.Fragments;

namespace hajk
{
    /// <summary>
    /// Foreground service that keeps the app alive and delivers location updates while the app is in use or a track is
    /// being recorded. Each update goes to <see cref="RecordTrack"/> and moves the marker on the map.
    /// <para>
    /// The updates are delivered on the main thread (the listener is registered with the main looper), so the callbacks
    /// can touch the map and the views directly.
    /// </para>
    /// </summary>
    [Service(ForegroundServiceType = Android.Content.PM.ForegroundService.TypeLocation)]
    public class LocationForegroundService : Service, ILocationListener
    {
        private static volatile Android.Locations.Location? _currentLocation;
        private static volatile bool _isStarted;

        private string? _activeProvider;

        /// <summary>Raised on the main thread when a new location has arrived.</summary>
        public static event Action<Android.Locations.Location>? LocationUpdated;

        /// <summary>True while the service is running.</summary>
        public static bool IsStarted => _isStarted;

        /// <summary>
        /// The latest location the service has received. Without one, the last known location of the device is used.
        /// This never waits for a fix, so it is safe to call from any thread, including the main thread.
        /// </summary>
        /// <returns>The location, or null if the device does not know where it is.</returns>
        public static Android.Locations.Location? GetLocation()
        {
            _currentLocation ??= GetLastKnownLocation();
            return _currentLocation;
        }

        /// <summary>The most recent location that any enabled provider of the device knows about.</summary>
        private static Android.Locations.Location? GetLastKnownLocation()
        {
            try
            {
                if (Android.App.Application.Context.GetSystemService(LocationService) is not LocationManager locationManager)
                {
                    return null;
                }

                Android.Locations.Location? newest = null;
                IList<string>? enabledProviders = locationManager.GetProviders(true);
                if (enabledProviders == null)
                {
                    return null;
                }

                foreach (string provider in enabledProviders)
                {
                    Android.Locations.Location? candidate = locationManager.GetLastKnownLocation(provider);
                    if (candidate != null && (newest == null || candidate.Time > newest.Time))
                    {
                        newest = candidate;
                    }
                }

                return newest;
            }
            catch (Exception ex)
            {
                //For example, when the location permission has not been granted
                Serilog.Log.Write(ex.LogLevel(Serilog.Events.LogEventLevel.Warning), ex, "LocationForegroundService - Failed to get the last known location");
                return null;
            }
        }

        #region Service

        public override IBinder? OnBind(Intent? intent)
        {
            //Started, never bound
            return null;
        }

        public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
        {
            string? action = intent?.Action;
            if (action == null)
            {
                Serilog.Log.Information("LocationForegroundService - OnStartCommand() - The intent or its action is null");
                return StartCommandResult.Sticky;
            }

            if (action == Fragment_Preferences.ACTION_START_SERVICE)
            {
                StartTracking();
            }
            else if (action == Fragment_Preferences.ACTION_STOP_SERVICE)
            {
                StopTracking();
            }
            else
            {
                Serilog.Log.Warning("LocationForegroundService - OnStartCommand() - Unknown action '{Action}'", action);
            }

            return StartCommandResult.Sticky;
        }

        public override void OnDestroy()
        {
            Serilog.Log.Information("LocationForegroundService - OnDestroy() - The service is shutting down");

            _isStarted = false;
            StopLocationUpdates();

            base.OnDestroy();
        }

        private void StartTracking()
        {
            if (_isStarted)
            {
                Serilog.Log.Information("LocationForegroundService - The service is already running");
                return;
            }

            Serilog.Log.Information("LocationForegroundService - The service is starting");

            //First, as the system gives a service that was started with StartForegroundService a few seconds to show its notification
            RegisterForegroundService();
            StartLocationUpdates();
            _isStarted = true;

            ShowLastKnownLocation();
        }

        private void StopTracking()
        {
            Serilog.Log.Information("LocationForegroundService - The service is stopping");

            StopLocationUpdates();

            if (OperatingSystem.IsAndroidVersionAtLeast(24))
            {
                StopForeground(StopForegroundFlags.Remove);
            }
            else
            {
                StopForeground(true);
            }

            StopSelf();
            _isStarted = false;
        }

        #endregion

        #region Location updates

        /// <summary>Picks the best provider that is enabled. The passive provider is left out, it only passes on what other apps request.</summary>
        private static string SelectProvider(LocationManager locationManager)
        {
            IList<string>? enabledProviders = locationManager.GetProviders(true);
            if (enabledProviders == null)
            {
                return string.Empty;
            }

            string[] inOrderOfPreference = [LocationManager.GpsProvider, "fused", LocationManager.NetworkProvider];
            foreach (string provider in inOrderOfPreference)
            {
                if (enabledProviders.Contains(provider))
                {
                    return provider;
                }
            }

            return string.Empty;
        }

        /// <summary>(Re)starts the location updates from the best provider that is enabled.</summary>
        private void StartLocationUpdates()
        {
            if (GetSystemService(LocationService) is not LocationManager locationManager)
            {
                Serilog.Log.Error("LocationForegroundService - The location manager is not available, there will be no location updates");
                return;
            }

            try
            {
                locationManager.RemoveUpdates(this);
                _activeProvider = null;

                string provider = SelectProvider(locationManager);
                if (provider.Length == 0)
                {
                    Serilog.Log.Information("LocationForegroundService - There is no enabled location provider, there will be no location updates");
                    Utils.Misc.ShowToast(Platform.AppContext.GetString(Resource.String.location_turned_off));
                    return;
                }

                Serilog.Log.Debug("LocationForegroundService - Requesting location updates from '{Provider}', at most every {Interval}ms and {Distance}m", provider, Fragment_Preferences.LocationTimer, Fragment_Preferences.LocationDistance);
                locationManager.RequestLocationUpdates(provider, Fragment_Preferences.LocationTimer, Fragment_Preferences.LocationDistance, this, Looper.MainLooper);
                _activeProvider = provider;
            }
            catch (Exception ex)
            {
                //For example, a SecurityException when the location permission has not been granted
                Serilog.Log.Write(ex.LogLevel(), ex, "LocationForegroundService - Failed to request location updates");
            }
        }

        private void StopLocationUpdates()
        {
            try
            {
                (GetSystemService(LocationService) as LocationManager)?.RemoveUpdates(this);
                _activeProvider = null;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "LocationForegroundService - Failed to stop the location updates");
            }
        }

        /// <summary>
        /// A provider was enabled or disabled. Switches provider if there now is a better one, for example back to GPS when
        /// it is turned on again. It does nothing if the provider is the one already in use, so it cannot loop.
        /// </summary>
        private void OnProviderStateChanged()
        {
            if (!_isStarted || GetSystemService(LocationService) is not LocationManager locationManager)
            {
                return;
            }

            if (SelectProvider(locationManager) != (_activeProvider ?? string.Empty))
            {
                StartLocationUpdates();
            }
        }

        /// <summary>Centers the map on the last known location, so there is something to see until the first fix arrives.</summary>
        private static void ShowLastKnownLocation()
        {
            try
            {
                Android.Locations.Location? lastKnown = GetLocation();
                if (lastKnown == null)
                {
                    return;
                }

                LocationUpdater.UpdateLocationMarker(true, lastKnown);
                Fragment_map.Map.Navigator.ZoomToLevel(Fragment_Preferences.MaxZoom);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "LocationForegroundService - Failed to show the last known location");
            }
        }

        #endregion

        #region ILocationListener

        public void OnLocationChanged(Android.Locations.Location location)
        {
            if (location == null)
            {
                return;
            }

            Serilog.Log.Debug("LocationForegroundService - Location: {Latitude:0.00000}, {Longitude:0.00000}", location.Latitude, location.Longitude);
            _currentLocation = location;

            RecordTrack.OnLocationChanged(location);
            LocationUpdater.UpdateLocationMarker(Preferences.Get(Fragment_Preferences.TrackLocationKey, false), location);

            //A subscriber that fails must not stop the updates
            try
            {
                LocationUpdated?.Invoke(location);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "LocationForegroundService - A subscriber of LocationUpdated failed");
            }
        }

        public void OnProviderDisabled(string provider)
        {
            Serilog.Log.Information("LocationForegroundService - Provider '{Provider}' was disabled", provider);
            OnProviderStateChanged();
        }

        public void OnProviderEnabled(string provider)
        {
            Serilog.Log.Information("LocationForegroundService - Provider '{Provider}' was enabled", provider);
            OnProviderStateChanged();
        }

        public void OnStatusChanged(string? provider, [GeneratedEnum] Availability status, Bundle? extras)
        {
            //Deprecated, and never called on Android 10 and later. Provider changes are handled in OnProviderEnabled and OnProviderDisabled
        }

        #endregion

        #region Notification

        /// <summary>Shows the notification that Android requires from a foreground service, and makes the service a foreground service.</summary>
        private void RegisterForegroundService()
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(26) && GetSystemService(NotificationService) is NotificationManager notificationManager)
            {
                NotificationChannel channel = new(Fragment_Preferences.NOTIFICATION_CHANNEL_ID, Fragment_Preferences.channelName, NotificationImportance.Low)
                {
                    LockscreenVisibility = NotificationVisibility.Private
                };

                notificationManager.CreateNotificationChannel(channel);
            }

            //The methods of the builder return the builder, but the binding declares that as nullable. So they are not chained
            NotificationCompat.Builder builder = new(this, Fragment_Preferences.NOTIFICATION_CHANNEL_ID);
            builder.SetOngoing(true);
            builder.SetSmallIcon(Resource.Drawable.track);
            builder.SetContentText(Resources?.GetString(Resource.String.notification_text));
            builder.SetAutoCancel(true);
            builder.SetPriority((int)NotificationPriority.Low);

            //The navigation category needs Android 9
            if (OperatingSystem.IsAndroidVersionAtLeast(28))
            {
                builder.SetCategory(Notification.CategoryNavigation);
            }

            builder.SetContentIntent(BuildIntentToShowMainActivity());

            Notification? notification = builder.Build();

            if (notification == null)
            {
                Serilog.Log.Error("LocationForegroundService - The notification could not be created");
                return;
            }

            StartForeground(Fragment_Preferences.SERVICE_RUNNING_NOTIFICATION_ID, notification);
        }

        /// <summary>The intent that brings the app to the front when the notification is tapped.</summary>
        private PendingIntent? BuildIntentToShowMainActivity()
        {
            Intent notificationIntent = new(this, typeof(MainActivity));
            notificationIntent.SetAction(Fragment_Preferences.ACTION_MAIN_ACTIVITY);
            notificationIntent.SetFlags(ActivityFlags.ReorderToFront);
            notificationIntent.PutExtra(Fragment_Preferences.SERVICE_STARTED_KEY, true);

            return PendingIntent.GetActivity(this, 0, notificationIntent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        }

        #endregion
    }
}
