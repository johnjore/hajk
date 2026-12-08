//AI-OVERHAULED (Claude, 2026-12-07): This file has been fully reviewed and brought up to standard. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
namespace hajk.GPX
{
    /// <summary>
    /// Runs the database reads for the rows of the route and track lists one at a time, newest request first.
    /// While scrolling, the rows that were bound last are the ones that are shown, so they are read before the rows
    /// that were bound earlier and have scrolled away. A request that is cancelled while it waits is dropped without reading.
    /// </summary>
    internal static class NewestFirstReader
    {
        private sealed class Job
        {
            public Job(CancellationToken cancellationToken, Func<Task> run, Action cancel)
            {
                CancellationToken = cancellationToken;
                Run = run;
                Cancel = cancel;
            }

            public CancellationToken CancellationToken { get; }

            /// <summary>Does the read. Never throws: the outcome is passed on to the caller of <see cref="ReadAsync{T}"/>.</summary>
            public Func<Task> Run { get; }

            /// <summary>Completes the caller's task as cancelled, without reading.</summary>
            public Action Cancel { get; }
        }

        private static readonly object Gate = new();
        private static readonly List<Job> Pending = new();
        private static bool _draining;

        /// <summary>
        /// Queues a read. It is run when the reads queued after it have been run, unless <paramref name="cancellationToken"/> is cancelled first.
        /// </summary>
        public static Task<T> ReadAsync<T>(Func<Task<T>> read, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<T>(cancellationToken);
            }

            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

            var job = new Job(
                cancellationToken,
                async () =>
                {
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        completion.TrySetResult(await read());
                    }
                    catch (OperationCanceledException)
                    {
                        completion.TrySetCanceled(cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        completion.TrySetException(ex);
                    }
                },
                () => completion.TrySetCanceled(cancellationToken));

            List<Job>? cancelled = null;
            bool startDraining = false;

            lock (Gate)
            {
                //Drop what was cancelled while it waited
                for (int i = Pending.Count - 1; i >= 0; i--)
                {
                    if (Pending[i].CancellationToken.IsCancellationRequested)
                    {
                        cancelled ??= new List<Job>();
                        cancelled.Add(Pending[i]);
                        Pending.RemoveAt(i);
                    }
                }

                Pending.Add(job);

                if (!_draining)
                {
                    _draining = true;
                    startDraining = true;
                }
            }

            if (cancelled != null)
            {
                foreach (Job cancelledJob in cancelled)
                {
                    cancelledJob.Cancel();
                }
            }

            if (startDraining)
            {
                _ = Task.Run(DrainAsync);
            }

            return completion.Task;
        }

        private static async Task DrainAsync()
        {
            try
            {
                while (true)
                {
                    Job job;

                    lock (Gate)
                    {
                        if (Pending.Count == 0)
                        {
                            _draining = false;
                            return;
                        }

                        //Newest first
                        job = Pending[Pending.Count - 1];
                        Pending.RemoveAt(Pending.Count - 1);
                    }

                    await job.Run();
                }
            }
            catch (Exception ex)
            {
                //Run() does not throw. If something still goes wrong, the next request must be able to start draining again
                Serilog.Log.Error(ex, "NewestFirstReader - DrainAsync()");

                lock (Gate)
                {
                    _draining = false;
                }
            }
        }
    }
}
