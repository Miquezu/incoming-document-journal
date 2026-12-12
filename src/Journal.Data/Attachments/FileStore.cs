using System.Security.Cryptography;
using Journal.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;

namespace Journal.Data;

public sealed class FileStore
{
    private readonly Db source;
    private readonly string root;
    public long MaxFileBytes { get; }
    internal const long DuplicateReadBudget = 64 * 1024 * 1024;

    internal async Task<Guid?> FindIncomingDuplicate(string path, long size, CancellationToken ct)
    {
        if (size <= 0 || size > DuplicateReadBudget) return null;
        await using var db = source.CreateDbContext();
        // shortcut: bounded advisory scan; a complete search for large journals needs an upload-time hash index.
        var candidates = await db.Attachments.AsNoTracking().Where(a => a.Size == size && !a.Document.IsOutgoing &&
                !a.Document.IsMemo && !a.Document.IsOrder && !a.Document.IsTripOrder)
            .OrderBy(a => a.Id).Take((int)Math.Min(32, DuplicateReadBudget / size))
            .Select(a => new { a.DocumentId, a.StorageKey }).ToListAsync(ct);
        if (candidates.Count == 0) return null;
        path = Db.LocalPath(path, Environment.CurrentDirectory);
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
        if (input.Length != size) return null;
        var hash = await SHA256.HashDataAsync(input, ct);
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                ValidateKey(candidate.StorageKey);
                using var safe = new SaveDestination(Resolve(candidate.StorageKey), source.DatabasePath, root, readOnly: true);
                using var existing = safe.OpenRead();
                if (existing?.Length != size) continue;
                var existingHash = await SHA256.HashDataAsync(existing, ct);
                if (hash.AsSpan().SequenceEqual(existingHash))
                    return candidate.DocumentId;
            }
            catch (Exception ex) when (ex is IOException or ApiError or UnauthorizedAccessException or InvalidOperationException) { }
        }
        return null;
    }

    public FileStore(Db source, IConfiguration config)
    {
        this.source = source;
        root = config["Storage:Root"] ?? "";
        if (!Path.IsPathFullyQualified(root)) throw new InvalidOperationException("Storage:Root must be an absolute local path.");
        root = Db.LocalPath(root, AppContext.BaseDirectory);
        SaveDestination.RejectRestoreStage(root);
        Directory.CreateDirectory(root);
        MaxFileBytes = config.GetValue<long?>("Storage:MaxFileBytes") ?? 536_870_912;
        if (MaxFileBytes is < 1 or > 10_737_418_240) throw new InvalidOperationException("Storage:MaxFileBytes must be between 1 byte and 10 GiB.");
    }

    internal const string ProjectPrefix = "projects/";

    internal string Resolve(string key)
        => Path.Combine(root, ValidateBlobKey(key).Replace('/', Path.DirectorySeparatorChar));

    internal static string ValidateBlobKey(string key)
    {
        var project = key.StartsWith(ProjectPrefix, StringComparison.Ordinal);
        ValidateKey(project ? key[ProjectPrefix.Length..] : key);
        if (project && key != key.ToLowerInvariant()) throw new InvalidOperationException("Invalid storage key.");
        return key;
    }

    internal static string ValidateKey(string key)
    {
        // Storage keys are generated here, never taken from user-supplied paths or names.
        if (key.Length != 65 || key[32] != '/' || !Guid.TryParseExact(key[..32], "N", out _) || !Guid.TryParseExact(key[33..], "N", out _))
            throw new InvalidOperationException("Invalid storage key.");
        return key;
    }

    public static string ValidateName(string? name)
    {
        name = ValidatePathComponent(name);
        var stem = name.Split('.')[0];
        if (new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³" }.Contains(stem, StringComparer.OrdinalIgnoreCase))
            throw new ApiError(400, "Зарезервированное Windows имя файла.");
        return name;
    }

    internal static string ValidatePathComponent(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name is "." or ".." ||
            name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)) || name.EndsWith('.') || name.EndsWith(' '))
            throw new ApiError(400, "Недопустимое имя файла (максимум 255 символов, без путей и управляющих символов).");
        return name;
    }

    internal static async Task<(long Size, string Hash)> WriteStage(Stream input, FileStream stage, long? length, CancellationToken ct, long limit = long.MaxValue)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) != 0)
        {
            total += read;
            if (total > limit) throw new ApiError(413, "Файл превышает установленный лимит.");
            if (total > length) throw new IOException("Размер исходного файла изменился во время чтения.");
            hash.AppendData(buffer, 0, read);
            await stage.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        if (length.HasValue && total != length) throw new IOException("Размер исходного файла изменился во время чтения.");
        stage.Flush(flushToDisk: true);
        return (total, Convert.ToHexString(hash.GetHashAndReset()));
    }

    public Task Upload(Guid documentId, int version, string name, Stream input, long? length, AuditActor actor, CancellationToken ct) =>
        Upload(documentId, version, name, input, length, actor, ct, tx => tx.CommitAsync(ct));

    internal async Task Upload(Guid documentId, int version, string name, Stream input, long? length, AuditActor actor,
        CancellationToken ct, Func<IDbContextTransaction, Task> commit)
    {
        ValidateName(name);
        if (length < 0 || length > MaxFileBytes) throw new ApiError(413, "Файл превышает установленный лимит.");
        await using (var checkDb = source.CreateDbContext())
            DocumentStore.CheckVersion(await DocumentStore.Read(checkDb, documentId), version);
        var fileId = Guid.NewGuid();
        var key = $"{documentId:N}/{fileId:N}";
        var finalPath = Resolve(key);
        using var directory = new SaveDestination(Path.GetDirectoryName(finalPath)!, source.DatabasePath, root,
            directoryTarget: true, documentStorage: documentId);
        directory.EnsureStorageDirectory();
        using var destination = new SaveDestination(finalPath, source.DatabasePath, root, documentStorage: documentId);
        using var stage = destination.CreateTemporary(readWrite: true);
        var handle = stage.SafeFileHandle;
        var file = new Attachment { Id = fileId, DocumentId = documentId, FileName = name, StorageKey = key };
        var commitAttempted = false;
        try
        {
            (file.Size, file.LocalHash) = await WriteStage(input, stage, length, ct, MaxFileBytes);
            await using var db = source.CreateDbContext();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var before = await DocumentStore.Read(db, documentId);
            DocumentStore.CheckVersion(before, version);
            db.Attachments.Add(file);
            var document = await db.Documents.SingleAsync(d => d.Id == documentId, ct);
            document.Version++; document.UpdatedAt = DateTimeOffset.UtcNow;
            if ((await RegisteredMailStore.ReadParent(db)).Length > 0)
            {
                var projects = await db.CustomerOrderDocuments.Where(l => l.DocumentId == documentId).Select(l => l.OrderId).ToListAsync(ct);
                foreach (var project in projects) await ProjectNetworkCopy.Enqueue(db, project, fromDocument: true, [fileId]);
            }
            db.AddAudit(actor, "Добавление файла", new { FileId = fileId, file.FileName, file.Size }, before);
            await db.SaveChangesAsync(ct);
            destination.Commit(handle, replaceIfExists: false);
            stage.Dispose(); // Readers must be able to open the blob as soon as the row becomes visible.
            commitAttempted = true;
            await commit(tx);
        }
        catch (Exception ex) when (commitAttempted)
        {
            // Never delete a published file or retry a commit whose acknowledgement might have been lost.
            try
            {
                await using var fresh = source.CreateDbContext();
                if (await fresh.Attachments.AnyAsync(a => a.Id == fileId && a.DocumentId == documentId &&
                    a.StorageKey == key && a.FileName == name && a.Size == file.Size && a.LocalHash == file.LocalHash)) return;
            }
            catch (Exception probe) { System.Diagnostics.Trace.TraceWarning("Attachment verification failed: {0}", probe); }
            System.Diagnostics.Trace.TraceWarning("Attachment commit was not confirmed: {0}", ex);
            throw new ApiError(503, "Не удалось подтвердить сохранение файла. Заново откройте карточку и проверьте список вложений перед повтором.");
        }
        finally { if (!handle.IsClosed && !commitAttempted) SaveDestination.DiscardStage(handle); }
    }

    public async Task<(string Path, string Name, long Size, string? LocalHash)> Download(Guid documentId, Guid fileId)
    {
        await using var db = source.CreateDbContext();
        await using var tx = db.ReadSnapshot();
        await DocumentStore.Read(db, documentId);
        var file = await db.Attachments.AsNoTracking().SingleOrDefaultAsync(a => a.Id == fileId && a.DocumentId == documentId)
            ?? throw new ApiError(404, "Файл не найден.");
        var path = Resolve(file.StorageKey);
        if (!File.Exists(path)) throw new ApiError(503, "Файл временно недоступен в локальном хранилище. Обратитесь к администратору.");
        await tx.CommitAsync();
        return (path, file.FileName, file.Size, file.LocalHash);
    }

    public Task Delete(Guid documentId, Guid fileId, int version, AuditActor actor) =>
        SharedFolderOperation.Run(source, documentId, () => DeleteLocked(documentId, fileId, version, actor));

    internal static async Task<(DocumentDetail Before, Attachment File)> CheckDeletion(JournalDbContext db, Guid documentId, Guid fileId, int version)
    {
        var before = await DocumentStore.Read(db, documentId);
        DocumentStore.CheckVersion(before, version);
        var file = await db.Attachments.SingleOrDefaultAsync(a => a.Id == fileId && a.DocumentId == documentId) ?? throw new ApiError(404, "Файл не найден.");
        return (before, file);
    }

    internal async Task DeleteLocked(Guid documentId, Guid fileId, int version, AuditActor actor, bool deleteNetworkCopies = false)
    {
        await using var db = source.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var (before, file) = await CheckDeletion(db, documentId, fileId, version);
        db.FileDeletions.Add(new FileDeletion { StorageKey = file.StorageKey });
        db.Attachments.Remove(file);
        var document = await db.Documents.SingleAsync(d => d.Id == documentId);
        document.Version++; document.UpdatedAt = DateTimeOffset.UtcNow;
        db.AddAudit(actor, "Удаление файла", new { FileId = fileId, file.FileName, file.Size, DeleteNetworkCopies = deleteNetworkCopies }, before);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public Task Purge(CancellationToken ct) => Purge(ct, null);

    internal async Task Purge(CancellationToken ct, Func<Task>? beforeProjectHash)
    {
        await using var db = source.CreateDbContext();
        // SQLite does not interrupt a busy wait on cancellation; shutdown must not wait the user-operation timeout.
        db.Database.SetCommandTimeout(1);
        ((SqliteConnection)db.Database.GetDbConnection()).DefaultTimeout = 1; // BEGIN IMMEDIATE uses the connection timeout, not EF's command timeout.
        var pending = await db.FileDeletions.AsNoTracking().OrderBy(f => f.QueuedAt).ThenBy(f => f.StorageKey).Take(100).ToListAsync(ct);
        foreach (var deletion in pending)
        {
            ct.ThrowIfCancellationRequested();
            var key = deletion.StorageKey;
            if (key.StartsWith(ProjectPrefix, StringComparison.Ordinal) && key.Length == ProjectPrefix.Length + 65 &&
                Guid.TryParseExact(key.AsSpan(ProjectPrefix.Length + 33), "N", out var fileId))
            {
                // A competing cleaner must not requeue a job while its owner verifies the blob.
                try
                {
                    await SharedFolderOperation.Run(source, fileId, async () =>
                    {
                        await PurgeOne(db, deletion, beforeProjectHash, ct);
                        return true;
                    });
                }
                catch (ApiError ex) when (ex.Status == 409) { }
            }
            else await PurgeOne(db, deletion, beforeProjectHash, ct);
        }
    }

    private async Task PurgeOne(JournalDbContext db, FileDeletion plan, Func<Task>? beforeProjectHash, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = plan.StorageKey;
        var project = key.StartsWith(ProjectPrefix, StringComparison.Ordinal);
        const string unconfirmed = "Не подтверждён план удаления локального файла проекта. Файл не изменён.";
        SaveDestination? safe = null;
        FileStream? blob = null;
        try
        {
            string? path = null;
            string? error = null;
            try
            {
                path = Resolve(key);
                if (project)
                {
                    if (plan.LocalIdentity is not { } identity || !ProjectShare.UpperHex(identity, 80) ||
                        plan.LocalSize is not (>= 0 and <= 10_737_418_240) ||
                        plan.LocalHash is not { } hash || !ProjectShare.UpperHex(hash, 64))
                        throw new IOException(unconfirmed);
                    safe = new SaveDestination(path, source.DatabasePath, root, privateStorage: true);
                    blob = safe.OpenProjectCopy(delete: true);
                    if (blob is not null && beforeProjectHash is not null) await beforeProjectHash();
                    if (blob is null || !await ProjectShare.MatchesContent(blob, identity, plan.LocalSize.Value, hash, ct))
                        throw new IOException("Не удалось подтвердить локальный файл проекта по плану удаления. Файл не изменён.");
                }
            }
            catch (Exception ex) when (ExpectedPurgeFailure(ex)) { error = ex.Message; }

            // Backups hold this same writer lock until all referenced blobs have been read, across processes.
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var job = db.FileDeletions.Where(f => f.StorageKey == key);
            var current = await job.AsNoTracking().SingleOrDefaultAsync(ct);
            if (current is null || current.StorageKey != key || current.LocalIdentity != plan.LocalIdentity ||
                current.LocalSize != plan.LocalSize || current.LocalHash != plan.LocalHash ||
                current.QueuedAt != plan.QueuedAt || current.LastError != plan.LastError) return;
            if (project && error is null &&
                (await db.CustomerOrderAttachments.AnyAsync(f => EF.Functions.Collate(f.StorageKey, "NOCASE") == key, ct) ||
                 await db.Attachments.AnyAsync(f => EF.Functions.Collate(f.StorageKey, "NOCASE") == key, ct)))
                error = unconfirmed;
            if (error is null)
            {
                try
                {
                    if (project)
                    {
                        if (blob is null || safe is null || !ProjectShare.MatchesIdentity(blob.SafeFileHandle, plan.LocalIdentity!))
                            throw new IOException(unconfirmed);
                        SaveDestination.Discard(blob.SafeFileHandle);
                        blob.Dispose();
                        blob = null;
                        using var remaining = safe.OpenProjectCopy();
                        if (remaining is not null) throw new IOException("Не удалось подтвердить удаление локального файла проекта.");
                    }
                    else File.Delete(path!);
                }
                catch (Exception ex) when (ExpectedPurgeFailure(ex)) { error = ex.Message; }
            }
            if (error is null) await job.ExecuteDeleteAsync(ct);
            else
            {
                // Requeue failures at the tail so an unavailable batch cannot starve later deletions.
                await job.ExecuteUpdateAsync(update => update.SetProperty(f => f.LastError, error)
                    .SetProperty(f => f.QueuedAt, DateTimeOffset.UtcNow), ct);
            }
            await tx.CommitAsync(ct);
        }
        finally
        {
            try { blob?.Dispose(); }
            finally { safe?.Dispose(); }
        }
    }

    private static bool ExpectedPurgeFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ApiError or InvalidOperationException or NotSupportedException;
}

public sealed class FileCleanup(FileStore files)
{
    public async Task Run(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            do
            {
                try { await files.Purge(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceError("File deletion queue unavailable; pending entries will be retried: {0}", ex);
                    if (stoppingToken.IsCancellationRequested) return;
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
