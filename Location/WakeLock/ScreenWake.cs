//AI-OVERHAULED (Claude, 2026-12-10): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using System.Runtime.Versioning;
using Android.App;
using Android.Content;
using Serilog;

namespace hajk.Location.WakeLock;

/// <summary>
/// Turns the screen on from the background by posting a full-screen intent notification that
/// starts <see cref="WakeScreenActivity"/>. Needs the USE_FULL_SCREEN_INTENT permission in the manifest.
/// </summary>
internal static class ScreenWake
{
    private const string ChannelId = "hajk_alarm_wake";
    private const int NotificationId = 4711;

    /// <summary>Turns the screen on and keeps it on until <see cref="Hide"/> is called. Never throws.</summary>
    internal static void Show(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            Log.Warning("Turning the screen on needs Android 8 or newer, skipped");
            return;
        }

        try
        {
            ShowInternal(context);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not turn the screen on");
        }
    }

    /// <summary>Removes the notification and closes the wake-up screen. Never throws.</summary>
    internal static void Hide(Context context)
    {
        try
        {
            (context.GetSystemService(Context.NotificationService) as NotificationManager)?.Cancel(NotificationId);
            WakeScreenActivity.FinishCurrent();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not close the wake-up screen");
        }
    }

    [SupportedOSPlatform("android26.0")]
    private static void ShowInternal(Context context)
    {
        if (context.GetSystemService(Context.NotificationService) is not NotificationManager notificationManager)
        {
            Log.Warning("NotificationManager not available, screen not turned on");
            return;
        }

        if (notificationManager.GetNotificationChannel(ChannelId) is null)
        {
            NotificationChannel channel = new(ChannelId, "Track recording wake-up", NotificationImportance.High);
            channel.SetSound(null, null);
            channel.EnableVibration(false);
            channel.SetShowBadge(false);
            notificationManager.CreateNotificationChannel(channel);
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(34) && !notificationManager.CanUseFullScreenIntent())
        {
            Log.Warning("Full-screen intents are not allowed for hajk, the screen will not turn on");
        }

        Intent intent = new(context, typeof(WakeScreenActivity));
        intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop);

        PendingIntent? pendingIntent = PendingIntent.GetActivity(
            context,
            0,
            intent,
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        if (pendingIntent is null)
        {
            Log.Warning("Could not create the wake-up PendingIntent, screen not turned on");
            return;
        }

        Notification.Builder builder = new(context, ChannelId);
        builder.SetSmallIcon(Resource.Drawable.track);
        builder.SetContentTitle("Recording track");
        builder.SetContentText("Getting a GPS fix");
        builder.SetCategory(Notification.CategoryAlarm);
        builder.SetTimeoutAfter((long)Alarms.SafetyTimeout.TotalMilliseconds);
        builder.SetFullScreenIntent(pendingIntent, true);

        Notification? notification = builder.Build();
        if (notification is null)
        {
            Log.Warning("Could not build the wake-up notification, screen not turned on");
            return;
        }

        notificationManager.Notify(NotificationId, notification);
    }
}
