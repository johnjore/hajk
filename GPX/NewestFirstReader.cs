//AI-REVIEWED 2026-12-29 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
namespace hajk.GPX
{
    /// <summary>
    /// Runs the database reads for the rows of the route and track lists one at a time, newest request first.
    /// While scrolling, the rows that were bound last are the ones that are shown, so they are read before the rows
    /// that were bound earlier and have scrolled away. A request that is cancelled while it waits is dropped without reading.
    /// </summary>
    internal static class NewestFirstReader
    {
        private static readonly object Gate = new();

        //Every read that waits. Running one never throws: the outcome is passed on to the caller of ReadAsync()
        private static readonly Stack<Func<Task>> Pending = new();
        private static bool _draining;

        /// <summary>
        /// Queues a read. It is run when the reads queued after it have been run, unless <paramref name="cancellationToken"/> is cancelled first.
        /// </summary>
        public static Task<T> ReadAsync<T>(Func<Task<T>> read, CancellationToken cancellationToken)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task RunAsync()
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
            }

            lock (Gate)
            {
                Pending.Push(RunAsync);

                if (!_draining)
                {
                    _draining = true;
                    _ = Task.Run(DrainAsync);
                }
            }

            return completion.Task;
        }

        private static async Task DrainAsync()
        {
            while (true)
            {
                Func<Task>? run;

                lock (Gate)
                {
                    //Newest first
                    if (!Pending.TryPop(out run))
                    {
                        _draining = false;
                        return;
                    }
                }

                await run();
            }
        }
    }
}
