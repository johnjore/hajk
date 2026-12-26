//AI-REVIEWED 2026-12-26 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using Android.App;
using Android.OS;
using Android.Views;

namespace hajk.Location.WakeLock;

/// <summary>
/// Black activity that turns the screen on and keeps it on, at minimum brightness, until
/// <see cref="ScreenWake.Hide"/> closes it. Started by the full-screen intent notification posted by
/// <see cref="ScreenWake"/>.
/// <para>
/// The screen is kept on with a window flag, which the system holds itself. A wake lock held by
/// the app is not used for this: Samsung flags it as abusive and drops it after about 3 seconds.
/// </para>
/// </summary>
[Activity(
    Exported = false,
    LaunchMode = Android.Content.PM.LaunchMode.SingleInstance,
    ExcludeFromRecents = true,
    NoHistory = true,
    Theme = "@android:style/Theme.Black.NoTitleBar.Fullscreen")]
public sealed class WakeScreenActivity : Activity
{
    private static readonly Lock Gate = new();
    private static WakeScreenActivity? _current;

    //Cancelled when the activity is destroyed, so the safety timer of one activity can never close the next one
    private CancellationTokenSource? _safetyTimer;

    /// <summary>Closes the activity if it is showing.</summary>
    internal static void FinishCurrent()
    {
        WakeScreenActivity? activity;
        lock (Gate)
        {
            activity = _current;
        }

        activity?.RunOnUiThread(() => activity.Finish());
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        lock (Gate)
        {
            _current = this;
        }

        //The wake-up can end before the system gets round to starting this activity, and then there was nothing
        //for Hide() to close. Checked after _current is set, so a wake-up ending from here on finds the activity
        if (!Alarms.WaitingForLocation)
        {
            Finish();
            return;
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(27))
        {
            SetShowWhenLocked(true);
            SetTurnScreenOn(true);
        }
        else
        {
            Window?.AddFlags(WindowManagerFlags.ShowWhenLocked | WindowManagerFlags.TurnScreenOn);
        }

        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);

        //Nobody is looking at the screen: keep it as dim as the device allows to save battery
        WindowManagerLayoutParams? attributes = Window?.Attributes;
        if (attributes is not null)
        {
            attributes.ScreenBrightness = 0.01f;
            Window!.Attributes = attributes;
        }

        _safetyTimer = new CancellationTokenSource();
        _ = FinishAfterSafetyTimeoutAsync(_safetyTimer.Token);
    }

    protected override void OnDestroy()
    {
        lock (Gate)
        {
            if (ReferenceEquals(_current, this))
            {
                _current = null;
            }
        }

        _safetyTimer?.Cancel();
        _safetyTimer?.Dispose();
        _safetyTimer = null;

        base.OnDestroy();
    }

    /// <summary>Safety net only, in case the alarm never closes the activity.</summary>
    private async Task FinishAfterSafetyTimeoutAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Alarms.SafetyTimeout, cancellationToken);
        }
        catch (System.OperationCanceledException)
        {
            return;
        }

        RunOnUiThread(() => Finish());
    }
}
