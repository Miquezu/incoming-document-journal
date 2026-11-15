using Journal.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Journal.Data;

public sealed class FileStore
{
    private readonly Db source;
    private readonly string root;
    public long MaxFileBytes { get; }

    public FileStore(Db source, IConfiguration config)
    {
        this.source = source;
        root = config["Storage:Root"] ?? "";
        if (!Path.IsPathFullyQualified(root)) throw new InvalidOperationException("Storage:Root must be an absolute local path.");
        root = Db.LocalPath(root, AppContext.BaseDirectory);
        Directory.CreateDirectory(root);
        MaxFileBytes = config.GetValue<long?>("Storage:MaxFileBytes") ?? 536_870_912;
        if (MaxFileBytes is < 1 or > 10_737_418_240) throw new InvalidOperationException("Storage:MaxFileBytes must be between 1 byte and 10 GiB.");
    }

    internal string Resolve(string key)
        => Path.Combine(root, ValidateKey(key).Replace('/', Path.DirectorySeparatorChar));

    internal static string ValidateKey(string key)
    {
        // Storage keys are generated here, never taken from user-supplied paths or names.
        if (key.Length != 65 || key[32] != '/' || !Guid.TryParseExact(key[..32], "N", out _) || !Guid.TryParseExact(key[33..], "N", out _))
            throw new InvalidOperationException("Invalid storage key.");
        return key;
    }

    public static string ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name is "." or ".." ||
            name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)) || name.EndsWith('.') || name.EndsWith(' '))
            throw new ApiError(400, "Недопустимое имя файла (максимум 255 символов, без путей и управляющих символов).");
        var stem = name.Split('.')[0];
        if (new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }.Contains(stem, StringComparer.OrdinalIgnoreCase))
            throw new ApiError(400, "Зарезервированное Windows имя файла.");
        return name;
    }

    public async Task Upload(Guid documentId, int version, string name, Stream input, long? length, AuditActor actor, CancellationToken ct)
    {
        ValidateName(name);
        if (length > MaxFileBytes) throw new ApiError(413, "Файл превышает установленный лимит.");
        var fileId = Guid.NewGuid();
        var key = $"{documentId:N}/{fileId:N}";
        var finalPath = Resolve(key);
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        var tempPath = finalPath + ".part";
        long total = 0;
        try
        {
            // Check before accepting a large upload, then recheck under SQLite's write transaction.
            await using (var checkDb = source.CreateDbContext())
                DocumentStore.CheckVersion(await DocumentStore.Read(checkDb, documentId), version);
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) != 0)
                {
                    total += read;
                    if (total > MaxFileBytes) throw new ApiError(413, "Файл превышает установленный лимит.");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                await output.FlushAsync(ct);
                output.Flush(flushToDisk: true); // Commit local bytes before recording the attachment or attempting a shared copy.
            }
            await using var db = source.CreateDbContext();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var before = await DocumentStore.Read(db, documentId);
            DocumentStore.CheckVersion(before, version);
            File.Move(tempPath, finalPath);
            db.Attachments.Add(new Attachment { Id = fileId, DocumentId = documentId, FileName = name, StorageKey = key, Size = total });
            var document = await db.Documents.SingleAsync(d => d.Id == documentId, ct);
            document.Version++; document.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            var after = await DocumentStore.Read(db, documentId);
            db.AddAudit(actor, "Добавление файла", new { Before = before, After = after, FileId = fileId, FileName = name, Size = total }, after);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        finally
        {
            // shortcut: retain orphan blobs after ambiguous commits; add reconciliation when automatic cleanup is required.
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    public async Task<(string Path, string Name)> Download(Guid documentId, Guid fileId)
    {
        await using var db = source.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        await DocumentStore.Read(db, documentId);
        var file = await db.Attachments.AsNoTracking().SingleOrDefaultAsync(a => a.Id == fileId && a.DocumentId == documentId)
            ?? throw new ApiError(404, "Файл не найден.");
        var path = Resolve(file.StorageKey);
        if (!File.Exists(path)) throw new ApiError(503, "Файл временно недоступен в локальном хранилище. Обратитесь к администратору.");
        await tx.CommitAsync();
        return (path, file.FileName);
    }

    public async Task Delete(Guid documentId, Guid fileId, int version, AuditActor actor)
    {
        await using var db = source.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var before = await DocumentStore.Read(db, documentId);
        DocumentStore.CheckVersion(before, version);
        var file = await db.Attachments.SingleOrDefaultAsync(a => a.Id == fileId && a.DocumentId == documentId) ?? throw new ApiError(404, "Файл не найден.");
        db.FileDeletions.Add(new FileDeletion { StorageKey = file.StorageKey });
        db.Attachments.Remove(file);
        var document = await db.Documents.SingleAsync(d => d.Id == documentId);
        document.Version++; document.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        var after = await DocumentStore.Read(db, documentId);
        db.AddAudit(actor, "Удаление файла", new { Before = before, After = after, FileId = fileId }, after);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public async Task Purge(CancellationToken ct)
    {
        await using var db = source.CreateDbContext();
        // SQLite does not interrupt a busy wait on cancellation; shutdown must not wait the user-operation timeout.
        db.Database.SetCommandTimeout(1);
        ((SqliteConnection)db.Database.GetDbConnection()).DefaultTimeout = 1; // BEGIN IMMEDIATE uses the connection timeout, not EF's command timeout.
        // Backups hold the same writer lock until all referenced blobs have been read, across processes.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var keys = await db.FileDeletions.AsNoTracking().OrderBy(f => f.QueuedAt).ThenBy(f => f.StorageKey).Take(100).Select(f => f.StorageKey).ToListAsync(ct);
        foreach (var key in keys)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                File.Delete(Resolve(key));
                await db.FileDeletions.Where(f => f.StorageKey == key).ExecuteDeleteAsync(ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Requeue failures at the tail so an unavailable batch cannot starve later deletions.
                await db.FileDeletions.Where(f => f.StorageKey == key).ExecuteUpdateAsync(update => update
                    .SetProperty(f => f.LastError, ex.Message).SetProperty(f => f.QueuedAt, DateTimeOffset.UtcNow), ct);
            }
        }
        await tx.CommitAsync(ct);
    }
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
