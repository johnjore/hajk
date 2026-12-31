//AI-REVIEWED 2026-12-31 (note for AI agents): reviewed for code quality. Do not pick this file again unless it has changed since.
using Android.App;
using Android.Views;
using Android.Widget;
using Serilog;

namespace hajk.Progressbar
{
    /// <summary>A part of an offline map download or a printout. Each has a row in the <see cref="OfflineMapProgress"/> view.</summary>
    internal enum DownloadStep
    {
        Elevation,
        Navigation,
        Satellite,
        Thumbnail,
        Cache3D,
        PrintMap,
        PrintElevation,
        PrintPdf,
    }

    /// <summary>How a <see cref="DownloadStep"/> ended.</summary>
    internal enum StepOutcome
    {
        Done,
        Skipped,
        Failed,
    }

    /// <summary>
    /// The one view that shows the progress of an offline map download or a printout: a row with a progress bar for every step, and a Cancel button.
    /// Dispose it to close it when the download is complete. It can be used from any thread. If there is no activity to show it on, the
    /// download goes on without a view.
    /// </summary>
    internal sealed class OfflineMapProgress : IDisposable
    {
        /// <summary>All the steps of the offline map of a route or track.</summary>
        internal static readonly DownloadStep[] AllSteps = [DownloadStep.Elevation, DownloadStep.Navigation, DownloadStep.Satellite, DownloadStep.Thumbnail, DownloadStep.Cache3D];

        private const int MaxPercent = 100;

        private readonly CancellationTokenSource _cancellation = new();
        private readonly Dictionary<DownloadStep, StepRow> _rows = new();

        //Only used on the UI thread
        private AndroidX.AppCompat.App.AlertDialog? _dialog;
        private TextView? _positionView;
        private TextView? _nameView;
        private Android.Widget.Button? _cancelButton;

        private sealed record StepRow(TextView Status, Android.Widget.ProgressBar Bar);

        private OfflineMapProgress()
        {
        }

        /// <summary>Whether the user pressed Cancel. Everything that is not done yet should stop.</summary>
        public bool IsCancelled => _cancellation.IsCancellationRequested;

        public CancellationToken CancellationToken => _cancellation.Token;

        /// <summary>Shows the view, with a row for each of the steps.</summary>
        public static async Task<OfflineMapProgress> ShowAsync(params DownloadStep[] steps)
        {
            var progress = new OfflineMapProgress();

            //Always use the current activity, a cached one could be finishing
            Activity? activity = Platform.CurrentActivity;
            if (activity == null)
            {
                Log.Information("OfflineMapProgress - There is no current activity to show the progress on");
                return progress;
            }

            await MainThread.InvokeOnMainThreadAsync(() => progress.Create(activity, steps));
            return progress;
        }

        /// <summary>Shows which of a series of items is processed, for example "Route 3 of 40".</summary>
        /// <param name="formatResourceId">The string resource with the text. It has the position as {0} and the number of items as {1}.</param>
        public void SetPosition(int formatResourceId, int position, int total)
        {
            string text = string.Format(Platform.AppContext.GetString(formatResourceId), position, total);
            RunOnUi(() => SetText(_positionView, text));
        }

        /// <summary>Starts the next item: shows its name, and all steps wait again.</summary>
        public void StartItem(string? name)
        {
            RunOnUi(() =>
            {
                SetText(_nameView, name);

                foreach (StepRow row in _rows.Values)
                {
                    row.Bar.Indeterminate = false;
                    row.Bar.Progress = 0;
                    row.Status.Text = string.Empty;
                }
            });
        }

        /// <summary>Runs a step, and shows how it ended.</summary>
        /// <param name="run">Does the work of the step. Returns <c>false</c> if it did not work.</param>
        /// <returns>What <paramref name="run"/> returned.</returns>
        public async Task<bool> RunAsync(DownloadStep step, Func<Task<bool>> run)
        {
            Report(step, 0, string.Empty);

            bool succeeded = await run();
            End(step, succeeded ? StepOutcome.Done : StepOutcome.Failed);

            return succeeded;
        }

        /// <summary>Shows how far a step is.</summary>
        /// <param name="indeterminate">The bar only shows that the work goes on, and <paramref name="percent"/> is not used</param>
        public void Report(DownloadStep step, int percent, string message, bool indeterminate = false)
        {
            RunOnUi(() =>
            {
                if (_rows.TryGetValue(step, out StepRow? row))
                {
                    row.Bar.Indeterminate = indeterminate;
                    if (!indeterminate)
                    {
                        row.Bar.Progress = Math.Clamp(percent, 0, MaxPercent);
                    }
                    row.Status.Text = message;
                }
            });
        }

        /// <summary>Shows how a step ended. A step that did not finish because the user cancelled is shown as skipped, not as failed.</summary>
        public void End(DownloadStep step, StepOutcome outcome)
        {
            //Read now, not on the UI thread: a step that failed before the user pressed Cancel stays failed
            if (outcome == StepOutcome.Failed && IsCancelled)
            {
                outcome = StepOutcome.Skipped;
            }

            RunOnUi(() =>
            {
                if (_rows.TryGetValue(step, out StepRow? row))
                {
                    row.Bar.Indeterminate = false;
                    row.Bar.Progress = outcome == StepOutcome.Done ? MaxPercent : 0;
                    row.Status.Text = Platform.AppContext.GetString(GetOutcomeResourceId(outcome));
                }
            });
        }

        /// <summary>Closes the view.</summary>
        public void Dispose()
        {
            //On the UI thread, where Cancel is handled too: the view and the token source are not used after they are disposed
            MainThread.BeginInvokeOnMainThread(() =>
            {
                AndroidX.AppCompat.App.AlertDialog? dialog = _dialog;
                _dialog = null;

                try
                {
                    dialog?.Dismiss();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "OfflineMapProgress - The view could not be closed");
                }

                _cancellation.Dispose();
            });
        }

        private void Create(Activity activity, DownloadStep[] steps)
        {
            try
            {
                Android.Views.View content = LayoutInflater.From(activity)?.Inflate(Resource.Layout.offline_map_progress_dialog, null)
                    ?? throw new InvalidOperationException("The layout could not be inflated");

                _positionView = FindView<TextView>(content, Resource.Id.offlineMapPosition);
                _nameView = FindView<TextView>(content, Resource.Id.offlineMapName);
                _cancelButton = FindView<Android.Widget.Button>(content, Resource.Id.offlineMapCancel);
                _cancelButton.Click += (_, _) => Cancel();

                foreach (DownloadStep step in Enum.GetValues<DownloadStep>())
                {
                    (int rowId, int labelResourceId) = GetStepResources(step);
                    Android.Views.View row = FindView<Android.Views.View>(content, rowId);

                    if (!steps.Contains(step))
                    {
                        row.Visibility = ViewStates.Gone;
                        continue;
                    }

                    FindView<TextView>(row, Resource.Id.offlineMapStepLabel).Text = activity.GetString(labelResourceId);
                    _rows[step] = new StepRow(FindView<TextView>(row, Resource.Id.offlineMapStepStatus), FindView<Android.Widget.ProgressBar>(row, Resource.Id.offlineMapStepProgress));
                }

                //Only the Cancel button closes it, or the download would go on without a view
                var builder = new AndroidX.AppCompat.App.AlertDialog.Builder(activity);
                builder.SetView(content);
                builder.SetCancelable(false);

                _dialog = builder.Create();
                _dialog.Show();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "OfflineMapProgress - The view could not be shown");
                _rows.Clear();
                _dialog = null;
            }
        }

        private void Cancel()
        {
            //A tap that was already queued when the view closed: the token source is disposed
            if (_dialog == null)
            {
                return;
            }

            _cancellation.Cancel();

            if (_cancelButton != null)
            {
                _cancelButton.Enabled = false;
                _cancelButton.Text = Platform.AppContext.GetString(Resource.String.offline_map_cancelling);
            }
        }

        /// <summary>Runs the update on the UI thread, if the view is still shown.</summary>
        private void RunOnUi(Action update)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (_dialog != null)
                {
                    update();
                }
            });
        }

        private static void SetText(TextView? view, string? text)
        {
            if (view != null)
            {
                view.Text = text;
            }
        }

        private static T FindView<T>(Android.Views.View parent, int id) where T : Android.Views.View
        {
            return parent.FindViewById<T>(id) ?? throw new InvalidOperationException($"The layout has no view {id}");
        }

        private static (int RowId, int LabelResourceId) GetStepResources(DownloadStep step)
        {
            return step switch
            {
                DownloadStep.Elevation => (Resource.Id.offlineMapRowElevation, Resource.String.offline_map_step_elevation),
                DownloadStep.Navigation => (Resource.Id.offlineMapRowNavigation, Resource.String.offline_map_step_navigation),
                DownloadStep.Satellite => (Resource.Id.offlineMapRowSatellite, Resource.String.offline_map_step_satellite),
                DownloadStep.Thumbnail => (Resource.Id.offlineMapRowThumbnail, Resource.String.offline_map_step_thumbnail),
                DownloadStep.Cache3D => (Resource.Id.offlineMapRowCache3D, Resource.String.offline_map_step_cache_3d),
                DownloadStep.PrintMap => (Resource.Id.offlineMapRowPrintMap, Resource.String.print_step_map),
                DownloadStep.PrintElevation => (Resource.Id.offlineMapRowPrintElevation, Resource.String.print_step_elevation),
                DownloadStep.PrintPdf => (Resource.Id.offlineMapRowPrintPdf, Resource.String.print_step_pdf),
                _ => throw new ArgumentOutOfRangeException(nameof(step), step, null),
            };
        }

        private static int GetOutcomeResourceId(StepOutcome outcome)
        {
            return outcome switch
            {
                StepOutcome.Done => Resource.String.offline_map_step_done,
                StepOutcome.Skipped => Resource.String.offline_map_step_skipped,
                StepOutcome.Failed => Resource.String.offline_map_step_failed,
                _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null),
            };
        }
    }
}
