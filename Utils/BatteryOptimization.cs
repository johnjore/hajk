using Android.App;
using Android.Content;
using Android.OS;
using hajk.Location.WakeLock;
using Serilog;

namespace hajk.Utilities
{
    /// <summary>
    /// Battery optimization (Doze) and battery saver (energy saver), both of which stop the app from getting location updates in the background.
    /// </summary>
    internal static class BatteryOptimization
    {
        private static bool _energySaverWatched;

        /// <summary>
        /// Asks the user to exempt the app from battery optimization, unless it already is.
        /// </summary>
        /// <returns>True if the app is exempt, or the request was shown to the user. False if the request could not be made.</returns>
        public static bool RequestIgnoreBatteryOptimizations(Activity? activity)
        {
            if (activity == null)
            {
                return false;
            }

            try
            {
                string? packageName = activity.PackageName;
                PowerManager? powerManager = activity.GetSystemService(Context.PowerService) as PowerManager;
                if (packageName == null || powerManager == null)
                {
                    Log.Warning("BatteryOptimization - Can not check battery optimization, there is no package name or power manager");
                    return false;
                }

                if (powerManager.IsIgnoringBatteryOptimizations(packageName))
                {
                    Log.Debug("BatteryOptimization - The app is already exempt from battery optimization");
                    return true;
                }

                Log.Debug("BatteryOptimization - Asking the user to exempt the app from battery optimization");
                Intent intent = new(Android.Provider.Settings.ActionRequestIgnoreBatteryOptimizations);
                intent.SetData(Android.Net.Uri.Parse("package:" + packageName));
                intent.AddFlags(ActivityFlags.NewTask);
                activity.StartActivity(intent);

                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "BatteryOptimization - Failed to ask for an exemption from battery optimization");
                return false;
            }
        }

        /// <summary>
        /// Warns the user when battery saver is on, now and every time it is turned on. Calling it again does nothing.
        /// </summary>
        public static void NotifyWhenEnergySaverIsOn()
        {
            if (_energySaverWatched)
            {
                return;
            }

            _energySaverWatched = true;

            Log.Debug("BatteryOptimization - Watching battery saver");
            Battery.EnergySaverStatusChanged += OnEnergySaverStatusChanged;

            _ = WarnIfEnergySaverIsOnAsync();
        }

        /// <summary>
        /// Called when a setting is changed. Switching the wake-up off while battery saver is on gives the same warning as at startup,
        /// instead of waiting for the next restart or for battery saver to be turned off and on again. Other settings are ignored.
        /// </summary>
        public static void OnSettingChanged(string? key)
        {
            //Until the watching has started, the first warning reads the switch itself
            if (key != Alarms.EnableWakeLockKey || !_energySaverWatched)
            {
                return;
            }

            _ = WarnIfEnergySaverIsOnAsync();
        }

        private static void OnEnergySaverStatusChanged(object? sender, EnergySaverStatusChangedEventArgs? e)
        {
            _ = WarnIfEnergySaverIsOnAsync();
        }

        private static async Task WarnIfEnergySaverIsOnAsync()
        {
            try
            {
                if (Battery.EnergySaverStatus != EnergySaverStatus.On)
                {
                    return;
                }

                //The wake lock is how the app gets location updates while battery saver is on, so there is nothing to warn about
                if (Alarms.IsEnabled)
                {
                    return;
                }

                MessageDialog dialog = new(Platform.CurrentActivity);
                await dialog.ShowAsync(
                    Platform.AppContext.GetString(Resource.String.BatterySaveModeEnabledTitle),
                    Platform.AppContext.GetString(Resource.String.BatterySaveModeEnabledDescription));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "BatteryOptimization - Failed to warn the user about battery saver");
            }
        }
    }
}
