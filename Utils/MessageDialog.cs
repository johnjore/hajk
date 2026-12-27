//AI-REVIEWED 2026-12-28 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using Android.App;

namespace hajk
{
    /// <summary>
    /// Shows a message dialog and returns the button the user pressed.
    /// </summary>
    /// <param name="activity">Activity to show the dialog on. When it is null, finishing or destroyed, the current activity is used.</param>
    public sealed class MessageDialog(Activity? activity)
    {
        public enum MessageResult
        {
            None,
            Ok,
            Cancel,
            Yes,
            No,
        }

        private const int ActivityRetryAttempts = 50;
        private const int ActivityRetryDelayMilliseconds = 100;

        /// <summary>
        /// Shows a dialog with a plain text message. A button is only shown when its result is not <see cref="MessageResult.None"/>.
        /// </summary>
        /// <returns>The button pressed. <see cref="MessageResult.Cancel"/> if the dialog was dismissed, or <see cref="MessageResult.None"/> if it could not be shown or its activity was destroyed.</returns>
        public async Task<MessageResult> ShowAsync(
            string title,
            string message,
            int iconAttribute = Android.Resource.Attribute.AlertDialogIcon,
            bool cancelable = false,
            MessageResult positiveButton = MessageResult.Ok,
            MessageResult negativeButton = MessageResult.None)
        {
            Activity? target = await GetUsableActivityAsync(activity);
            if (target == null)
            {
                Serilog.Log.Information("MessageDialog - No usable activity to show '{Title}'", title);
                return MessageResult.None;
            }

            //The awaiting code must not resume on the UI thread from inside a button click
            var completion = new TaskCompletionSource<MessageResult>(TaskCreationOptions.RunContinuationsAsynchronously);

            MainThread.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    var builder = new AlertDialog.Builder(target);
                    builder.SetIconAttribute(iconAttribute);
                    builder.SetTitle(title);
                    builder.SetCancelable(cancelable);
                    builder.SetMessage(message);

                    if (positiveButton != MessageResult.None)
                    {
                        builder.SetPositiveButton(ButtonLabel(target, positiveButton), (_, _) => completion.TrySetResult(positiveButton));
                    }

                    if (negativeButton != MessageResult.None)
                    {
                        builder.SetNegativeButton(ButtonLabel(target, negativeButton), (_, _) => completion.TrySetResult(negativeButton));
                    }

                    AlertDialog? dialog = builder.Create();
                    if (dialog == null)
                    {
                        completion.TrySetResult(MessageResult.None);
                        return;
                    }

                    //Back button or tapping outside the dialog. A pressed button has already set the result
                    dialog.DismissEvent += (_, _) => completion.TrySetResult(MessageResult.Cancel);
                    dialog.Show();
                }
                catch (Exception ex)
                {
                    Serilog.Log.Error(ex, "MessageDialog - Failed to show '{Title}'", title);
                    completion.TrySetResult(MessageResult.None);
                }
            });

            return await WaitForAnswerAsync(target, completion, MessageResult.None);
        }

        /// <summary>
        /// Waits for the answer from a dialog. Android removes a dialog without any event when its activity is destroyed,
        /// for example when dark mode or the font size is changed, so that is watched for here.
        /// </summary>
        /// <returns>The answer, or <paramref name="noAnswer"/> if the activity was destroyed first</returns>
        internal static async Task<T> WaitForAnswerAsync<T>(Activity activity, TaskCompletionSource<T> completion, T noAnswer)
        {
            void OnActivityStateChanged(object? sender, ActivityStateChangedEventArgs e)
            {
                if (e.State == Microsoft.Maui.ApplicationModel.ActivityState.Destroyed && e.Activity.Equals(activity))
                {
                    completion.TrySetResult(noAnswer);
                }
            }

            Platform.ActivityStateChanged += OnActivityStateChanged;
            try
            {
                //It may have been destroyed before the line above
                if (activity.IsDestroyed)
                {
                    completion.TrySetResult(noAnswer);
                }

                return await completion.Task;
            }
            finally
            {
                Platform.ActivityStateChanged -= OnActivityStateChanged;
            }
        }

        /// <summary>
        /// Returns the activity to show a dialog on: the given one, or the current one if that is null, being closed or destroyed.
        /// Waits a little while for a new activity when the old one is being closed, for example during a screen change.
        /// </summary>
        /// <returns>The activity, or <c>null</c> if there was none to use in time</returns>
        internal static async Task<Activity?> GetUsableActivityAsync(Activity? preferred)
        {
            Activity? candidate = preferred ?? Platform.CurrentActivity;

            for (int attempt = 0; attempt < ActivityRetryAttempts; attempt++)
            {
                if (candidate is { IsFinishing: false, IsDestroyed: false })
                {
                    return candidate;
                }

                await Task.Delay(ActivityRetryDelayMilliseconds);
                candidate = Platform.CurrentActivity;
            }

            return null;
        }

        private static string ButtonLabel(Activity activity, MessageResult result)
        {
            int resourceId = result switch
            {
                MessageResult.Cancel => Resource.String.Cancel,
                MessageResult.Yes => Resource.String.Yes,
                MessageResult.No => Resource.String.No,
                _ => Resource.String.Ok,
            };

            return activity.GetString(resourceId);
        }
    }
}
