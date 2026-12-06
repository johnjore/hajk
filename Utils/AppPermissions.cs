//AI-OVERHAULED (Claude, 2026-12-06): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using Serilog;

namespace hajk.Utilities
{
    /// <summary>
    /// Requesting permissions, and telling the user about the permissions the app is missing.
    /// </summary>
    internal static class AppPermissions
    {
        /// <summary>
        /// Checks if <typeparamref name="TPermission"/> is granted, and asks the user for it when it is not.
        /// </summary>
        /// <returns>The status after the request. <see cref="PermissionStatus.Unknown"/> if the permission could not be checked or requested.</returns>
        public static async Task<PermissionStatus> CheckAndRequestPermissionAsync<TPermission>() where TPermission : Permissions.BasePermission, new()
        {
            string name = typeof(TPermission).Name;

            try
            {
                //The permission dialog belongs on the UI thread
                return await MainThread.InvokeOnMainThreadAsync(async () =>
                {
                    TPermission permission = new();

                    PermissionStatus status = await permission.CheckStatusAsync();
                    if (status == PermissionStatus.Granted)
                    {
                        Log.Debug("AppPermissions - Permission {Permission} is already granted", name);
                        return status;
                    }

                    Log.Debug("AppPermissions - Requesting permission {Permission}, it is {Status}", name, status);
                    status = await permission.RequestAsync();

                    if (status == PermissionStatus.Granted)
                    {
                        Log.Debug("AppPermissions - Permission {Permission} was granted", name);
                    }
                    else
                    {
                        Log.Information("AppPermissions - Permission {Permission} was not granted, it is {Status}", name, status);
                    }

                    return status;
                });
            }
            catch (Exception ex)
            {
                //For example a permission that is missing from the manifest. The app must keep starting
                Log.Error(ex, "AppPermissions - Failed to check or request permission {Permission}", name);
                return PermissionStatus.Unknown;
            }
        }

        /// <summary>
        /// Tells the user when the location permission does not allow location updates in the background. Completes when the user has closed the message.
        /// </summary>
        public static async Task NotifyIfBackgroundLocationNotGrantedAsync()
        {
            try
            {
                PermissionStatus status = await Permissions.CheckStatusAsync<Permissions.LocationAlways>();
                if (status == PermissionStatus.Granted)
                {
                    return;
                }

                Log.Debug("AppPermissions - 'LocationAlways' is {Status}, telling the user", status);

                MessageDialog dialog = new(Platform.CurrentActivity);
                await dialog.ShowAsync(
                    Platform.AppContext.GetString(Resource.String.LocationPermissionTitle),
                    Platform.AppContext.GetString(Resource.String.LocationPermissionDescription));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "AppPermissions - Failed to notify the user about the location permission");
            }
        }
    }
}
