using System.IO;
using System.Text.Json;
using Journal.Contracts;
using Journal.Data;
using Journal.Update;

namespace Journal.Client;

internal sealed record DraftState(bool Outgoing, bool Memo, bool Order, bool TripOrder, string Number,
    DateTime? RegistrationDate, DateTime? IncomingDate, string IncomingNumber, string Sender, string Title,
    string Content, string Nomenclature, string Recipient, string Executor, Guid? DeveloperId, string Developer,
    string MemoType, Guid? AuthorId, Guid? TransferredToId, string TransferredTo, string PaymentRecipient,
    string Amount, DraftAssignment[] Assignments, BusinessTrip[] Trips, string[] Paths, bool SaveInterrupted);

internal sealed record DraftAssignment(Guid EmployeeId, DateTime? Date);

internal sealed class DraftRecovery : IDisposable
{
    private const int MaxBytes = 2 * 1024 * 1024;
    private readonly string path;
    private readonly FileStream lease;

    private DraftRecovery(string path)
    {
        this.path = path;
        lease = new FileStream(Db.LocalPath(path + ".lock", Path.GetDirectoryName(path)!), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    private static string? DirectoryFor(string databasePath, string? profile, bool create)
    {
        var root = InstalledJournal.ConfidentialDataRoot(profile);
        var drafts = Path.Combine(root, "Drafts");
        var directory = Path.Combine(drafts, SavedFilters.DatabaseKey(databasePath));
        if (!create && !Directory.Exists(directory)) return null;
        foreach (var path in new[] { root, drafts, directory })
            InstalledJournal.RequireConfidentialDirectory(path, create);
        return directory;
    }

    internal static DraftRecovery Create(string databasePath, string? profile = null)
    {
        var directory = DirectoryFor(databasePath, profile, create: true)!;
        return new DraftRecovery(Path.Combine(directory, $"{Guid.NewGuid():N}.draft.json"));
    }

    internal static (DraftRecovery? Slot, DraftState? State) OpenLatest(string databasePath, string? profile = null)
    {
        var directory = DirectoryFor(databasePath, profile, create: false);
        if (directory is null) return (null, null);
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.draft.json").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            if (!Guid.TryParseExact(file.Name[..^".draft.json".Length], "N", out _) ||
                (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            DraftRecovery? slot = null;
            try
            {
                slot = new DraftRecovery(file.FullName);
                using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length <= MaxBytes && JsonSerializer.Deserialize<DraftState>(input) is
                    { Number: not null, Paths: not null, Assignments: not null, Trips: not null } draft &&
                    new[] { draft.Outgoing, draft.Memo, draft.Order, draft.TripOrder }.Count(value => value) <= 1)
                {
                    var claimed = slot;
                    slot = null;
                    return (claimed, draft);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException) { }
            finally { slot?.Dispose(); }
        }
        return (null, null);
    }

    internal void Write(DraftState state)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(state);
        if (data.Length > MaxBytes) throw new IOException("Черновик слишком большой для локального восстановления.");
        var temporary = path + $".{Guid.NewGuid():N}.part";
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            try { output.Write(data); output.Flush(flushToDisk: true); }
            catch { output.Dispose(); File.Delete(temporary); throw; }
        }
        try { File.Move(temporary, path, overwrite: true); }
        finally { File.Delete(temporary); }
    }

    internal bool PrepareSave(DraftState state)
    {
        try { Write(state with { SaveInterrupted = true }); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A stale editable snapshot must not survive a possible registration.
            try { Clear(); return false; }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                throw new IOException("Сохранение не началось: не удалось пометить или убрать прежний локальный черновик. Проверьте доступ к папке черновиков.", cleanup);
            }
        }
    }

    internal void Clear()
    {
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }
    }
    public void Dispose() => lease.Dispose();
}
