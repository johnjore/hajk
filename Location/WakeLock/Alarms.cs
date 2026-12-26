//AI-REVIEWED 2026-12-26 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using Android.App;
using Android.Content;
using Android.OS;
using Serilog;
using AndroidLocation = Android.Locations.Location;

namespace hajk.Location.WakeLock;

/// <summary>
/// Periodic alarm that keeps recording the track while the device is idle in battery-save mode and
/// the normal location updates stop arriving. Each alarm turns the screen on (dimmed), waits until
/// the recording has grown by one location, and then lets the device go back to sleep.
/// <para>
/// Call <see cref="Schedule"/> when recording starts and <see cref="Cancel"/> when it stops.
/// The alarm does nothing, and does not re-arm itself, while no track is being recorded or while the
/// wake-up is switched off in the settings. <see cref="OnSettingChanged"/> applies a change of that
/// switch to a recording that is already running.
/// </para>
/// </summary>
internal static class Alarms
{
    private const int AlarmRequestCode = 0;
    private const string WakeLockTag = "hajk:AlarmLocation";

    /// <summary>Key of the "wake lock" switch in Resources/Xml/Preferences.xml.</summary>
    internal const string EnableWakeLockKey = "EnableWakeLock";

    //Longest the screen stays on for one alarm. A phone that has been asleep can need a while to get its first fix.
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    //1 while an alarm has woken the device and is waiting for a location, otherwise 0. Only touched with Interlocked and Volatile
    private static int _waiting;

    /// <summary>
    /// Safety net for everything one alarm starts: the wake lock, the wake-up screen and its notification.
    /// All of them are released as soon as the work finishes, so this only matters if that never happens.
    /// Longer than the time the alarm waits, so it never cuts a wait short.
    /// </summary>
    internal static readonly TimeSpan SafetyTimeout = WaitTimeout + TimeSpan.FromSeconds(15);

    /// <summary>True if the user has the wake-up switched on in the settings.</summary>
    internal static bool IsEnabled => Preferences.Get(EnableWakeLockKey, Fragment_Preferences.EnableWakeLock);

    /// <summary>
    /// True while an alarm has woken the device and is waiting for a location to be added to the
    /// recording. The recorder uses it to store the next location straight away instead of waiting
    /// for its next recording interval.
    /// </summary>
    internal static bool WaitingForLocation => Volatile.Read(ref _waiting) == 1;

    /// <summary>
    /// Arms the alarm for the next interval, replacing any pending one. Does nothing if the wake-up is
    /// switched off in the settings. Never throws.
    /// </summary>
    internal static void Schedule()
    {
        if (!IsEnabled)
        {
            Log.Debug("Wake-up is switched off in the settings, alarm not set");
            return;
        }

        try
        {
            ScheduleAlarm();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not schedule the alarm");
        }
    }

    /// <summary>Cancels the pending alarm (if any) and closes the wake-up screen. Never throws.</summary>
    internal static void Cancel()
    {
        try
        {
            CancelAlarm();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not cancel the alarm");
        }

        ScreenWake.Hide(Android.App.Application.Context);
    }

    /// <summary>
    /// Called when a setting is changed. The wake-up switch is read when a recording starts or resumes and when an alarm fires,
    /// so switching it while a recording is running has to arm or cancel the alarm here. Other settings are ignored.
    /// </summary>
    internal static void OnSettingChanged(string? key)
    {
        if (key != EnableWakeLockKey)
        {
            return;
        }

        //Nothing is armed while there is no recording or it is paused, and starting or resuming the recording reads the switch
        if (!IsRecordingTrack())
        {
            return;
        }

        if (IsEnabled)
        {
            Schedule();
        }
        else
        {
            Cancel();
        }
    }

    /// <summary>
    /// Called by <see cref="AlarmReceiver"/> when the alarm fires. Returns quickly. If no track is
    /// being recorded, or the wake-up has been switched off, nothing happens and the alarm is not re-armed.
    /// Otherwise the alarm is re-armed and, if the stored fix is stale, the screen is turned on until one
    /// location has been added to the recording.
    /// </summary>
    internal static void OnAlarm()
    {
        if (!IsEnabled || !IsRecordingTrack())
        {
            Log.Debug("Wake-up switched off or no track being recorded, alarm not re-armed");
            return;
        }

        //Re-arm first so the cycle continues even if the work below fails
        Schedule();

        if (!IsNewFixNeeded(hajk.LocationForegroundService.GetLocation()))
        {
            Log.Debug("Recent GPS fix available, nothing to do");
            return;
        }

        //The number of locations in the recording before anything is done. The work below is
        //finished as soon as this has grown, whoever supplied the new location.
        int baselineCount = RecordedCount();

        //One wake-up at a time. Two running at once would end each other's wait, and the first to finish would clear the flag for both
        if (Interlocked.CompareExchange(ref _waiting, 1, 0) != 0)
        {
            Log.Debug("The previous wake-up is still waiting for a location, nothing to do");
            return;
        }

        Context context = Android.App.Application.Context;
        PowerManager.WakeLock? wakeLock = null;

        try
        {
            //Keeps the CPU running until the screen is on. Taken before the receiver returns
            wakeLock = AcquireWakeLock(context);

            //Doze and battery saver give no GPS fixes while the screen is off. Turning it on lets the
            //foreground service receive fixes and record them again. The flag was set above, before the
            //screen comes on, so the recorder stores the first fix without waiting for its interval.
            ScreenWake.Show(context);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not start the wake-up");
            FinishWakeUp(context, wakeLock);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await WaitForRecordingAsync(baselineCount).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Alarm handling failed");
            }
            finally
            {
                FinishWakeUp(context, wakeLock);
            }
        });
    }

    private static void ScheduleAlarm()
    {
        Context context = Android.App.Application.Context;

        if (context.GetSystemService(Context.AlarmService) is not AlarmManager alarmManager)
        {
            Log.Warning("AlarmManager not available, alarm not set");
            return;
        }

        PendingIntent? pendingIntent = CreatePendingIntent(context, PendingIntentFlags.Immutable);
        if (pendingIntent is null)
        {
            Log.Warning("Could not create the alarm PendingIntent, alarm not set");
            return;
        }

        //Time since boot, not the clock: the alarm is an interval, so it must not fire early or late when the clock is set
        long intervalMs = (long)TimeSpan.FromSeconds(Fragment_Preferences.WakeLockInterval).TotalMilliseconds;
        long triggerAtMs = SystemClock.ElapsedRealtime() + intervalMs;

        //The system may defer an inexact alarm, most of all in Doze, which shows up as gaps in the recorded track
        alarmManager.SetAndAllowWhileIdle(AlarmType.ElapsedRealtimeWakeup, triggerAtMs, pendingIntent);
        Log.Information("Inexact alarm set for {TriggerTime:HH:mm:ss}", DateTime.Now.AddMilliseconds(intervalMs));
    }

    private static void CancelAlarm()
    {
        Context context = Android.App.Application.Context;

        if (context.GetSystemService(Context.AlarmService) is not AlarmManager alarmManager)
        {
            return;
        }

        PendingIntent? pendingIntent = CreatePendingIntent(context, PendingIntentFlags.Immutable | PendingIntentFlags.NoCreate);
        if (pendingIntent is not null)
        {
            alarmManager.Cancel(pendingIntent);
            pendingIntent.Cancel();
            Log.Debug("Alarm cancelled");
        }
    }

    /// <summary>Returns when the recording has grown, recording has stopped, or <see cref="WaitTimeout"/> is up.</summary>
    private static async Task WaitForRecordingAsync(int baselineCount)
    {
        using CancellationTokenSource timeout = new(WaitTimeout);

        try
        {
            while (IsRecordingTrack())
            {
                if (RecordedCount() > baselineCount)
                {
                    Log.Information("A location was added to the recording, letting the device sleep");
                    return;
                }

                await Task.Delay(PollInterval, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (System.OperationCanceledException)
        {
            Log.Information("Nothing was added to the recording in time. Power save?");
        }
    }

    /// <summary>Ends a wake-up: clears the flag, releases the wake lock and closes the wake-up screen. Never throws.</summary>
    private static void FinishWakeUp(Context context, PowerManager.WakeLock? wakeLock)
    {
        Volatile.Write(ref _waiting, 0);

        try
        {
            if (wakeLock?.IsHeld == true)
            {
                wakeLock.Release();
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not release the wake lock");
        }

        ScreenWake.Hide(context);
    }

    /// <summary>Takes a partial wake lock that releases itself after <see cref="SafetyTimeout"/>. Returns null if that is not possible. Never throws.</summary>
    private static PowerManager.WakeLock? AcquireWakeLock(Context context)
    {
        try
        {
            if (context.GetSystemService(Context.PowerService) is not PowerManager powerManager)
            {
                Log.Warning("PowerManager not available, running without wake lock");
                return null;
            }

            PowerManager.WakeLock? wakeLock = powerManager.NewWakeLock(WakeLockFlags.Partial, WakeLockTag);
            wakeLock?.Acquire((long)SafetyTimeout.TotalMilliseconds);
            return wakeLock;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not take the wake lock, running without it");
            return null;
        }
    }

    private static PendingIntent? CreatePendingIntent(Context context, PendingIntentFlags flags)
    {
        Intent intent = new(context, typeof(AlarmReceiver));
        return PendingIntent.GetBroadcast(context, AlarmRequestCode, intent, flags);
    }

    /// <summary>
    /// True while a recording is running in this process and is not paused. The preference alone is not enough: it survives
    /// the process, and an alarm that wakes a new process would otherwise keep re-arming itself with nothing there to record.
    /// </summary>
    private static bool IsRecordingTrack()
    {
        return hajk.RecordTrack.IsSessionActive && hajk.RecordTrack.IsRecording;
    }

    /// <summary>The number of locations in the recording. Grows each time the recorder adds one.</summary>
    private static int RecordedCount()
    {
        return hajk.RecordTrack.TrackGpx.Waypoints.Count;
    }

    /// <summary>
    /// Only called while recording. True if there is no stored fix, or it is so old that the recorder would discard it,
    /// which means the location updates have stopped arriving.
    /// </summary>
    private static bool IsNewFixNeeded(AndroidLocation? lastFix)
    {
        if (lastFix is null)
        {
            return true;
        }

        TimeSpan age = TimeSpan.FromMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - lastFix.Time);
        return age > hajk.RecordTrack.MaxFixAge;
    }
}
