//AI-OVERHAULED (Claude, 2026-12-07): This file has been fully reviewed and brought up to standard. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using Android.App;
using Android.Text;
using Android.Text.Method;
using Android.Text.Style;
using Android.Util;
using Android.Widget;
using System.Text.RegularExpressions;

namespace hajk
{
    /// <summary>
    /// Shows a message dialog and returns the button the user pressed.
    /// </summary>
    /// <param name="activity">Activity to show the dialog on. When it is null or finishing, the current activity is used.</param>
    public sealed class MessageDialog(Activity? activity)
    {
        public enum MessageResult
        {
            None = 0,
            Ok = 1,
            Cancel = 2,
            Abort = 3,
            Retry = 4,
            Ignore = 5,
            Yes = 6,
            No = 7,
        }

        private const int ActivityRetryAttempts = 50;
        private const int ActivityRetryDelayMilliseconds = 100;
        private const int LinkViewPaddingDp = 24;

        //Patterns.WebUrl also matches plain numbers such as the GPS coordinate "144.9631"
        private static readonly Regex NumberOnly = new(@"^-?\d+(\.\d+)?$", RegexOptions.Compiled);

        /// <summary>
        /// Shows a dialog with a plain text message. A button is only shown when its result is not <see cref="MessageResult.None"/>.
        /// </summary>
        /// <returns>The button pressed. <see cref="MessageResult.Cancel"/> if the dialog was dismissed, or <see cref="MessageResult.None"/> if it could not be shown.</returns>
        public Task<MessageResult> ShowAsync(
            string title,
            string message,
            int iconAttribute = Android.Resource.Attribute.AlertDialogIcon,
            bool cancelable = false,
            MessageResult positiveButton = MessageResult.Ok,
            MessageResult negativeButton = MessageResult.None,
            MessageResult neutralButton = MessageResult.None)
        {
            return ShowCoreAsync(title, message, makeLinks: false, iconAttribute, cancelable, positiveButton, negativeButton, neutralButton);
        }

        /// <summary>
        /// Same as <see cref="ShowAsync"/>, but web addresses in the message can be tapped.
        /// </summary>
        public Task<MessageResult> ShowWithLinksAsync(
            string title,
            string message,
            int iconAttribute = Android.Resource.Attribute.AlertDialogIcon,
            bool cancelable = false,
            MessageResult positiveButton = MessageResult.Ok,
            MessageResult negativeButton = MessageResult.None,
            MessageResult neutralButton = MessageResult.None)
        {
            return ShowCoreAsync(title, message, makeLinks: true, iconAttribute, cancelable, positiveButton, negativeButton, neutralButton);
        }

        private async Task<MessageResult> ShowCoreAsync(
            string title,
            string message,
            bool makeLinks,
            int iconAttribute,
            bool cancelable,
            MessageResult positiveButton,
            MessageResult negativeButton,
            MessageResult neutralButton)
        {
            Activity? target = await GetUsableActivityAsync(activity);
            if (target == null)
            {
                Serilog.Log.Error("MessageDialog - No usable activity to show '{Title}'", title);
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

                    if (makeLinks)
                    {
                        builder.SetView(CreateLinkView(target, message));
                    }
                    else
                    {
                        builder.SetMessage(message);
                    }

                    if (positiveButton != MessageResult.None)
                    {
                        builder.SetPositiveButton(ButtonLabel(positiveButton), (_, _) => completion.TrySetResult(positiveButton));
                    }

                    if (negativeButton != MessageResult.None)
                    {
                        builder.SetNegativeButton(ButtonLabel(negativeButton), (_, _) => completion.TrySetResult(negativeButton));
                    }

                    if (neutralButton != MessageResult.None)
                    {
                        builder.SetNeutralButton(ButtonLabel(neutralButton), (_, _) => completion.TrySetResult(neutralButton));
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

            return await completion.Task;
        }

        /// <summary>
        /// Returns the activity to show a dialog on: the given one, or the current one if that is null or being closed.
        /// Waits a little while for a new activity when the old one is being closed, for example during a screen change.
        /// </summary>
        /// <returns>The activity, or <c>null</c> if there was none to use in time</returns>
        internal static async Task<Activity?> GetUsableActivityAsync(Activity? preferred)
        {
            Activity? candidate = preferred ?? Platform.CurrentActivity;

            for (int attempt = 0; attempt < ActivityRetryAttempts; attempt++)
            {
                if (candidate is { IsFinishing: false })
                {
                    return candidate;
                }

                await Task.Delay(ActivityRetryDelayMilliseconds);
                candidate = Platform.CurrentActivity;
            }

            return null;
        }

        private static TextView CreateLinkView(Activity activity, string message)
        {
            var spannable = new SpannableString(message);

            Java.Util.Regex.Matcher? matcher = Patterns.WebUrl?.Matcher(message);
            while (matcher != null && matcher.Find())
            {
                string? url = matcher.Group();
                if (url == null || NumberOnly.IsMatch(url))
                {
                    continue;
                }

                spannable.SetSpan(new URLSpan(url), matcher.Start(), matcher.End(), SpanTypes.ExclusiveExclusive);
            }

            var textView = new TextView(activity)
            {
                TextFormatted = spannable,
                LinksClickable = true,
            };
            int padding = (int)TypedValue.ApplyDimension(ComplexUnitType.Dip, LinkViewPaddingDp, activity.Resources!.DisplayMetrics);
            textView.SetPadding(padding, padding, padding, padding);
            textView.MovementMethod = LinkMovementMethod.Instance;

            return textView;
        }

        private static string ButtonLabel(MessageResult result)
        {
            return result.ToString().ToUpperInvariant();
        }
    }
}
