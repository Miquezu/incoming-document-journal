using System.Security.Cryptography;
using System.Text;

namespace Journal.Data;

internal static class SharedFolderOperation
{
    internal static string Name(string databaseIdentity, Guid documentId) => @"Global\DocumentJournal.SharedFolder." +
        Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(databaseIdentity + "\n" + documentId.ToString("N"))));

    internal static Task Run(Db source, Guid documentId, Func<Task> action) =>
        Run(source, documentId, async () => { await action(); return true; });

    internal static Task<T> Run<T>(Db source, Guid documentId, Func<Task<T>> action, bool wait = false, bool project = false,
        CancellationToken cancellationToken = default) => Run(source, [(documentId, project)], action, wait, cancellationToken);

    internal static Task<T> Run<T>(Db source, IEnumerable<(Guid Id, bool Project)> keys, Func<Task<T>> action,
        bool wait = false, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        using var database = new FileStream(source.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var databaseIdentity = SaveDestination.FileIdentity(database.SafeFileHandle);
        var acquired = new Stack<Mutex>();
        try
        {
            foreach (var (id, project) in keys.Distinct().OrderByDescending(k => k.Project).ThenBy(k => k.Id))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mutex = new Mutex(false, Name(databaseIdentity, id) + (project ? ".Project" : ""));
                try
                {
                    bool locked;
                    try { locked = wait && cancellationToken.CanBeCanceled ? WaitHandle.WaitAny([mutex, cancellationToken.WaitHandle]) == 0 : mutex.WaitOne(wait ? Timeout.Infinite : 0); }
                    catch (AbandonedMutexException) { locked = true; }
                    if (!locked) throw new ApiError(409, "Другая операция с документом или проектом ещё выполняется. Дождитесь её завершения и повторите действие.");
                    acquired.Push(mutex);
                }
                catch { mutex.Dispose(); throw; }
            }
            cancellationToken.ThrowIfCancellationRequested();
            // A Mutex is thread-affine: this worker acquires/releases it while async I/O runs on other threads.
            return action().GetAwaiter().GetResult();
        }
        finally
        {
            while (acquired.TryPop(out var mutex))
            {
                mutex.ReleaseMutex();
                mutex.Dispose();
            }
        }
    });
}
