namespace Journal.Data;

internal sealed class JournalLifetime
{
    private readonly object gate = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? shutdown;
    private int active;

    internal CancellationToken Token => stopping.Token;

    internal Task<T> Run<T>(Func<Task<T>> action) =>
        Start(action) ?? throw new ObjectDisposedException(nameof(LocalJournal));

    // Late automatic work stays queued in SQLite; never reject an already committed local change.
    internal Task TryStart(Func<Task> action) =>
        Start(async () => { await action(); return true; }) ?? Task.CompletedTask;

    private Task<T>? Start<T>(Func<Task<T>> action)
    {
        lock (gate)
        {
            if (shutdown is not null) return null;
            active++;
        }
        // SQLite's async provider performs synchronous I/O; keep it off the dispatcher.
        return Task.Run(async () =>
        {
            try { return await action(); }
            finally
            {
                lock (gate)
                    if (--active == 0 && shutdown is not null) drained.TrySetResult();
            }
        });
    }

    internal bool Stop(TimeSpan timeout)
    {
        Task completion;
        lock (gate)
        {
            if (active == 0) drained.TrySetResult();
            completion = shutdown ??= Task.Run(async () =>
            {
                try { stopping.Cancel(); }
                finally
                {
                    await drained.Task;
                    stopping.Dispose();
                }
            });
        }
        return completion.Wait(timeout);
    }
}
