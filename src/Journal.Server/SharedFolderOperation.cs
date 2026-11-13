using System.Security.Cryptography;
using System.Text;

namespace Journal.Data;

internal static class SharedFolderOperation
{
    internal static string Name(string databaseIdentity, Guid documentId) => @"Global\DocumentJournal.SharedFolder." +
        Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(databaseIdentity + "\n" + documentId.ToString("N"))));

    internal static Task<T> Run<T>(Db source, Guid documentId, Func<Task<T>> action) => Task.Run(() =>
    {
        using var database = new FileStream(source.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var mutex = new Mutex(false, Name(SaveDestination.FileIdentity(database.SafeFileHandle), documentId));
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; } // Re-read durable state under the recovered lock.
            if (!acquired) throw new ApiError(409, "Другая операция с общей папкой этого документа ещё выполняется. Дождитесь её завершения, обновите карточку и повторите действие.");
            // A Mutex is thread-affine: this worker acquires/releases it while async I/O runs on other threads.
            return action().GetAwaiter().GetResult();
        }
        finally { if (acquired) mutex.ReleaseMutex(); }
    });
}
