using Journal.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Win32.SafeHandles;

namespace Journal.Data;

internal enum NetworkDeletionState { None, Pending, Confirmed }

internal sealed class NetworkCopyDeletion(CancellationToken cancellation)
{
    private int removed;

    internal static string? PublicationIdentity(SafeFileHandle handle)
    {
        // Some shares do not provide object IDs. Copying still works, but destructive operations need proof.
        try { return ProjectShare.CaptureIdentity(handle, create: true); }
        catch (IOException) { return null; }
    }

    internal async Task Run(Func<CancellationToken, Task> delete)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        // shortcut: native SMB calls still use Windows timeouts; isolate them if hard cancellation is required.
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try { await delete(deadline.Token); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or
            ArgumentException or OperationCanceledException or ApiError or DbUpdateException or SqliteException)
        {
            var reason = ex switch
            {
                OperationCanceledException => "Сетевая проверка остановлена.",
                DbUpdateException or SqliteException => "Не удалось записать результат в локальную базу. Некоторые сетевые файлы могли быть уже удалены.",
                _ => ex.Message
            };
            throw new ApiError(409, $"Удаление с сетевого диска не завершено. Локальные данные сохранены. " +
                $"Подтверждено удаление сетевых файлов за эту попытку: {removed}. {reason} " +
                "Для удаления только локальных данных подтвердите операцию заново и выберите «Нет».");
        }
    }

    internal async Task Remove(SaveDestination target, string? identity, string? hash, long size,
        Func<NetworkDeletionState, Task> record, CancellationToken ct)
    {
        var name = Path.GetFileName(target.Path);
        if (identity is null || hash is null)
            throw new IOException($"Для «{name}» нет подтверждения, что копию создал журнал. Файл не удалён.");
        ct.ThrowIfCancellationRequested();
        using (var file = target.OpenNetworkCopyForDeletion())
        {
            if (file is null || !await ProjectShare.MatchesContent(file, identity, size, hash, ct))
                throw new IOException($"«{name}» отсутствует, изменён или заменён. Удаление не подтверждено.");
            await record(NetworkDeletionState.Pending);
            ct.ThrowIfCancellationRequested();
            SaveDestination.Discard(file.SafeFileHandle);
        }
        using var remaining = target.OpenRead(exclusive: true);
        if (remaining is not null)
            throw new IOException($"Не удалось подтвердить удаление «{name}».");
        await record(NetworkDeletionState.Confirmed);
        removed++;
    }
}
