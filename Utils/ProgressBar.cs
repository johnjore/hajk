//AI-OVERHAULED (Claude, 2026-12-06): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using Android.App;
using Android.Views;
using Android.Widget;

namespace hajk.Progressbar
{
    /// <summary>
    /// The progress dialog for long running work. Only one is shown at a time.
    /// <para>
    /// Call <see cref="CreateGUIAsync"/> (it does not have to be awaited), set <see cref="Progress"/> and <see cref="MessageBody"/> from
    /// any thread while working, and call <see cref="Dismiss"/> when done. The dialog also closes when <see cref="Progress"/> reaches 100,
    /// or when the user closes it (the work then carries on without a dialog).
    /// </para>
    /// </summary>
    public static class UpdateProgressBar
    {
        private const int RefreshIntervalMilliseconds = 100;
        private const double Complete = 100;

        private static readonly object StateLock = new();
        private static double _progress;
        private static string _messageBody = string.Empty;
        private static ProgressSession? _session;

        /// <summary>
        /// Progress in percent, 0 to 100
        /// </summary>
        public static double Progress
        {
            get { lock (StateLock) { return _progress; } }
            set { lock (StateLock) { _progress = value; } }
        }

        /// <summary>
        /// The text shown under the title
        /// </summary>
        public static string MessageBody
        {
            get { lock (StateLock) { return _messageBody; } }
            set { lock (StateLock) { _messageBody = value ?? string.Empty; } }
        }

        /// <summary>
        /// Shows the progress dialog, starting at 0 with no message. A dialog that is still open is replaced.
        /// The returned task completes when the dialog has closed. It never throws.
        /// </summary>
        public static Task CreateGUIAsync(string title)
        {
            ProgressSession session = new();

            lock (StateLock)
            {
                //The state is reset here, before the dialog is shown, so the caller can set the first values right after this call
                _session?.RequestClose();
                _session = session;
                _progress = 0;
                _messageBody = string.Empty;
            }

            Activity? activity = Platform.CurrentActivity;
            if (activity == null)
            {
                Serilog.Log.Warning("ProgressBar - There is no current activity to show '{Title}' on", title);
                EndSession(session);
                return Task.CompletedTask;
            }

            return MainThread.InvokeOnMainThreadAsync(() => ShowAsync(session, activity, title));
        }

        /// <summary>
        /// Closes the progress dialog. Safe to call from any thread, and when no dialog is shown.
        /// </summary>
        public static void Dismiss()
        {
            lock (StateLock)
            {
                _progress = Complete;
                _session?.RequestClose();
            }
        }

        private static async Task ShowAsync(ProgressSession session, Activity activity, string title)
        {
            AndroidX.AppCompat.App.AlertDialog? dialog = null;

            try
            {
                //Dismiss() may already have been called while this was waiting for the UI thread
                if (session.CloseRequested || activity.IsFinishing || activity.IsDestroyed)
                {
                    return;
                }

                Android.Views.View? content = LayoutInflater.From(activity)?.Inflate(Resource.Layout.progressbardialog, null);
                Android.Widget.ProgressBar? progressBar = content?.FindViewById<Android.Widget.ProgressBar>(Resource.Id.progressBar);
                TextView? titleView = content?.FindViewById<TextView>(Resource.Id.progressBarText1);
                TextView? messageView = content?.FindViewById<TextView>(Resource.Id.progressBarText2);
                if (content == null || progressBar == null || titleView == null || messageView == null)
                {
                    Serilog.Log.Error("ProgressBar - The progress dialog layout is missing a view");
                    return;
                }

                progressBar.Max = (int)Complete;
                progressBar.Progress = 0;
                titleView.Text = title;
                messageView.Text = string.Empty;

                AndroidX.AppCompat.App.AlertDialog.Builder builder = new(activity);
                builder.SetView(content);

                dialog = builder.Create();
                if (dialog == null)
                {
                    return;
                }

                dialog.SetCancelable(true);
                dialog.DismissEvent += (_, _) => session.RequestClose();
                dialog.Show();

                await RefreshUntilClosedAsync(session, progressBar, messageView);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "ProgressBar - Failed to show or update '{Title}'", title);
            }
            finally
            {
                EndSession(session);
                await DismissDialogAsync(dialog);
            }
        }

        /// <summary>
        /// Copies the progress and message to the dialog until it is closed or the progress is complete.
        /// The updates are made on the UI thread; the waiting in between is not, and does not use a thread.
        /// </summary>
        private static async Task RefreshUntilClosedAsync(ProgressSession session, Android.Widget.ProgressBar progressBar, TextView messageView)
        {
            while (!session.CloseRequested)
            {
                bool complete = await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    double progress;
                    string message;
                    lock (StateLock)
                    {
                        progress = _progress;
                        message = _messageBody;
                    }

                    progressBar.Progress = ToPercent(progress);
                    messageView.Text = message;

                    return progress >= Complete;
                });

                if (complete)
                {
                    return;
                }

                await Task.Delay(RefreshIntervalMilliseconds);
            }
        }

        private static int ToPercent(double progress)
        {
            return double.IsNaN(progress) ? 0 : (int)Math.Round(Math.Clamp(progress, 0, Complete));
        }

        private static void EndSession(ProgressSession session)
        {
            session.RequestClose();

            lock (StateLock)
            {
                if (ReferenceEquals(_session, session))
                {
                    _session = null;
                }
            }
        }

        private static Task DismissDialogAsync(Dialog? dialog)
        {
            if (dialog == null)
            {
                return Task.CompletedTask;
            }

            return MainThread.InvokeOnMainThreadAsync(() =>
            {
                try
                {
                    if (dialog.IsShowing)
                    {
                        dialog.Dismiss();
                    }
                }
                catch (Exception ex)
                {
                    //For example when the activity the dialog belongs to has already been destroyed
                    Serilog.Log.Debug(ex, "ProgressBar - The dialog could not be dismissed");
                }
            });
        }

        /// <summary>
        /// One progress dialog. It has its own close flag, so an old dialog can never close a newer one.
        /// </summary>
        private sealed class ProgressSession
        {
            private volatile bool _closeRequested;

            public bool CloseRequested => _closeRequested;

            public void RequestClose()
            {
                _closeRequested = true;
            }
        }
    }
}
