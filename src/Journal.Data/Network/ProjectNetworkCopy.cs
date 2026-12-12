using System.ComponentModel.DataAnnotations.Schema;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using Journal.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Journal.Data;

internal sealed class ProjectNetworkCopy(Db source, FileStore files, ProjectAttachmentStore attachments, string storageRoot, JournalLifetime lifetime)
{
    private readonly CancellationToken stopping = lifetime.Token;
    private const string Category = "Проекты";
    private const string Marker = ".documentjournal-project-owner";

    internal static async Task Enqueue(JournalDbContext db, Guid orderId, bool fromDocument, IReadOnlyCollection<Guid> fileIds)
    {
        if (fileIds.Count == 0) return;
        var parent = await RegisteredMailStore.ReadParent(db);
        if (parent.Length == 0) return;
        if (await db.Set<ProjectNetworkFolder>().FindAsync(orderId) is null)
        {
            var title = await db.CustomerOrders.Where(o => o.Id == orderId).Select(o => o.Title).SingleAsync();
            db.Add(new ProjectNetworkFolder { OrderId = orderId, Parent = parent, Leaf = Leaf(title) });
        }

        var existing = await db.Set<ProjectNetworkFile>().Where(f => f.OrderId == orderId && f.FromDocument == fromDocument && fileIds.Contains(f.FileId))
            .Select(f => f.FileId).ToListAsync();
        foreach (var id in fileIds.Except(existing))
            db.Add(new ProjectNetworkFile { OrderId = orderId, FromDocument = fromDocument, FileId = id });
    }

    internal async Task<ProjectNetworkCopyInfo> Status(Guid orderId)
    {
        await using var db = source.CreateDbContext();
        var folder = await db.Set<ProjectNetworkFolder>().FindAsync(orderId);
        if (folder is null) return new(null, 0, null);
        var pending = await ActiveJobs(db, orderId).CountAsync();
        return new(folder.Parent.Length == 0 ? null : Path.Combine(folder.Parent, Category, folder.Leaf), pending, pending == 0 ? null : folder.Error);
    }

    internal async Task<bool> RevealFile(Guid orderId, Guid fileId, Func<string, Task<bool>> reveal, CancellationToken ct)
    {
        await using var db = source.CreateDbContext();
        var copy = await (from folder in db.Set<ProjectNetworkFolder>()
                          join job in db.Set<ProjectNetworkFile>() on folder.OrderId equals job.OrderId
                          join file in db.CustomerOrderAttachments on job.FileId equals file.Id
                          where folder.OrderId == orderId && folder.Ready && folder.CanonicalCategory != null &&
                               !job.FromDocument && job.Copied && job.Hash != null && job.NetworkDeletion == NetworkDeletionState.None &&
                               file.OrderId == orderId && file.Id == fileId
                          select new { folder.Parent, folder.CanonicalCategory, folder.Leaf, job.Token, job.Hash, file.FileName, file.Size }).SingleOrDefaultAsync(ct);
        if (copy is null) return false;
        try
        {
            var categoryPath = Path.Combine(copy.Parent, Category);
            using var category = DirectoryTarget(categoryPath);
            if (!Same(category.Path, copy.CanonicalCategory!)) return false;
            var directory = Path.Combine(category.Path, FileStore.ValidateName(copy.Leaf));
            using var marker = CheckedFile(directory, Marker);
            using var owner = marker.OpenRead();
            if (!await HasOwner(owner, OwnerBytes(orderId, copy.Leaf), ct)) return false;
            var name = FileName(copy.FileName, copy.Token);
            using var target = CheckedFile(directory, name);
            return await target.WithVerifiedExplorerPath(copy.Size, copy.Hash!, reveal, ct);
        }
        catch (Exception ex) when (Expected(ex)) { return false; }
    }

    internal async Task DeleteCopies(Guid orderId, Guid? documentId, Guid? fileId, NetworkCopyDeletion deletion, CancellationToken ct)
    {
        await using var db = source.CreateDbContext();
        var jobs = db.Set<ProjectNetworkFile>().Where(f => f.OrderId == orderId && f.Hash != null &&
            f.NetworkDeletion != NetworkDeletionState.Confirmed && (!fileId.HasValue || f.FileId == fileId));
        var own = documentId.HasValue ? [] : await (from job in jobs
            join file in db.CustomerOrderAttachments on job.FileId equals file.Id
            where !job.FromDocument && file.OrderId == orderId
            select new { Job = job, file.FileName, file.Size }).ToListAsync(ct);
        var linked = fileId.HasValue && !documentId.HasValue ? [] : await (from job in jobs
            join file in db.Attachments on job.FileId equals file.Id
            where job.FromDocument && (!documentId.HasValue || file.DocumentId == documentId) &&
                db.CustomerOrderDocuments.Any(l => l.OrderId == orderId && l.DocumentId == file.DocumentId)
            select new { Job = job, file.FileName, file.Size }).ToListAsync(ct);
        if (own.Count + linked.Count == 0) return;
        var folder = await db.Set<ProjectNetworkFolder>().SingleAsync(f => f.OrderId == orderId, ct);
        if (!folder.Ready || folder.CanonicalCategory is null) throw ForeignFolder();
        ct.ThrowIfCancellationRequested();
        using var category = DirectoryTarget(Path.Combine(folder.Parent, Category));
        if (!Same(category.Path, folder.CanonicalCategory)) throw ForeignFolder();
        var directory = Path.Combine(category.Path, FileStore.ValidateName(folder.Leaf));
        using var marker = CheckedFile(directory, Marker);
        using var owner = marker.OpenRead(exclusive: true);
        if (!await HasOwner(owner, OwnerBytes(orderId, folder.Leaf), ct)) throw ForeignFolder();
        foreach (var copy in own.Concat(linked).OrderBy(f => f.Job.FileId))
        {
            ct.ThrowIfCancellationRequested();
            using var target = CheckedFile(directory, FileName(copy.FileName, copy.Job.Token));
            await deletion.Remove(target, copy.Job.NetworkIdentity, copy.Job.Hash, copy.Size, async state =>
            {
                copy.Job.NetworkDeletion = state;
                copy.Job.Copied = false;
                await db.SaveChangesAsync();
            }, ct);
        }
    }

    internal async Task TryDocument(Guid documentId)
    {
        try
        {
            await using var db = source.CreateDbContext();
            var orders = await db.CustomerOrderDocuments.Where(l => l.DocumentId == documentId).Select(l => l.OrderId).ToListAsync();
            await Task.WhenAll(orders.Select(order => TryCopy(order)));
        }
        catch (Exception ex) when (CopyDispatchFailure(ex)) { TracePending(ex); }
    }

    internal async Task TryCopy(Guid orderId, bool waitForCompletion = false)
    {
        // Keep the scheduled pass, but do not hold an already committed local action behind an SMB stall.
        try
        {
            var scheduled = lifetime.TryStart(RunCopy);
            if (waitForCompletion) await scheduled;
            else await scheduled.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException) { }

        async Task RunCopy()
        {
            try { await SharedFolderOperation.Run(source, orderId, () => CopyLocked(orderId), wait: true, project: true, cancellationToken: stopping); }
            catch (Exception ex) when (CopyDispatchFailure(ex)) { TracePending(ex); }
        }
    }

    internal async Task<string?> RetryPending(Guid orderId)
    {
        try
        {
            return await SharedFolderOperation.Run(source, orderId, () => CopyLocked(orderId), project: true, cancellationToken: stopping);
        }
        catch (ApiError ex) when (ex.Status == 409) { return ex.Message; }
    }

    private async Task<string?> CopyLocked(Guid orderId)
    {
        await using var db = source.CreateDbContext();
        var folder = await db.Set<ProjectNetworkFolder>().FindAsync(orderId);
        if (folder is null) return null;
        var jobs = await ActiveJobs(db, orderId).ToListAsync();
        if (jobs.Count == 0) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var ct = deadline.Token;
        folder.Error = null;
        try
        {
            var configured = await RegisteredMailStore.ReadParent(db);
            if (configured.Length == 0) throw new IOException("Сначала настройте общую папку.");
            if (!Same(folder.Parent, configured))
            {
                if (folder.CanonicalCategory is not null)
                    throw new IOException("Настройка общей папки изменилась. Для повтора восстановите исходный путь проекта.");
                if (folder.Parent.Length == 0)
                    folder.Leaf = Leaf(await db.CustomerOrders.Where(o => o.Id == orderId).Select(o => o.Title).SingleAsync(ct));
                folder.Parent = configured; // No external write was attempted against the old destination.
                await db.SaveChangesAsync(ct);
            }

            FileStore.ValidateName(folder.Leaf);
            using var category = DirectoryTarget(Path.Combine(folder.Parent, Category));
            if (folder.CanonicalCategory is not null && !Same(folder.CanonicalCategory, category.Path))
                throw new IOException("Общая папка проекта теперь указывает на другой ресурс. Копирование остановлено.");
            if (folder.CanonicalCategory is null)
            {
                folder.CanonicalCategory = category.Path;
                await db.SaveChangesAsync(ct);
            }
            if (!category.PinExistingDirectory(category.Path))
            {
                try { category.CreatePinnedDirectory(); }
                catch (IOException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 80 or 183 })
                {
                    if (!category.PinExistingDirectory(category.Path)) throw;
                }
            }

            for (var attempt = 0; ; attempt++)
            {
                FileStore.ValidateName(folder.Leaf);
                var path = Path.Combine(category.Path, folder.Leaf);
                using var project = DirectoryTarget(path, canonical: true);
                if (!Same(project.Path, path)) throw ForeignFolder();
                var ownerBytes = OwnerBytes(orderId, folder.Leaf);
                if (!project.PinExistingDirectory(project.Path))
                {
                    if (folder.Ready) throw ForeignFolder();
                    project.CreatePinnedDirectory();
                    using var marker = CheckedFile(project.Path, Marker);
                    using var input = new MemoryStream(ownerBytes, writable: false);
                    await Publish(marker, input, ct);
                }
                using var ownerPath = CheckedFile(project.Path, Marker);
                using var owner = ownerPath.OpenRead(exclusive: true);
                if (!await HasOwner(owner, ownerBytes, ct))
                {
                    if (folder.Ready || attempt != 0) throw ForeignFolder();
                    var suffix = folder.Leaf.LastIndexOf(" [", StringComparison.Ordinal);
                    if (suffix <= 0) throw ForeignFolder();
                    folder.Leaf = WithFolderToken(folder.Leaf[..suffix]);
                    await db.SaveChangesAsync(ct); // Reserve a fresh path; never add a marker to the old folder.
                    continue;
                }
                if (!folder.Ready)
                {
                    folder.Ready = true;
                    await db.SaveChangesAsync(ct);
                }

                foreach (var job in jobs)
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        if (await IsActive(db, job, ct)) await CopyFile(db, project.Path, job, ct);
                    }
                    catch (Exception ex) when (Expected(ex))
                    {
                        folder.Error ??= Error(ex);
                        if (ct.IsCancellationRequested) break;
                    }
                }
                break;
            }
        }
        catch (Exception ex) when (Expected(ex)) { folder.Error ??= Error(ex); }
        await db.SaveChangesAsync();
        return folder.Error;
    }

    private async Task CopyFile(JournalDbContext db, string directory, ProjectNetworkFile job, CancellationToken ct)
    {
        var (input, name, length, key, localHash) = await OpenSource(db, job, ct);
        await using var local = input;
        if (local.Length != length) throw new IOException("Размер локального вложения изменился.");
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(local, ct));
        if (localHash is not null && localHash != hash) throw new IOException("Контрольная сумма локального вложения изменилась.");
        if (job.Hash is not null && job.Hash != hash) throw new IOException("Локальное вложение изменилось после планирования копии.");
        local.Position = 0;
        var copyName = FileName(name, job.Token);
        using var target = CheckedFile(directory, copyName);
        using (var existing = target.OpenRead(exclusive: true))
        {
            if (existing is not null)
            {
                if (job.Hash is null || existing.Length != length ||
                    Convert.ToHexString(await SHA256.HashDataAsync(existing, ct)) != hash)
                    throw new IOException($"Имя «{copyName}» уже занято. Существующий файл не изменён.");
                job.Copied = true;
                await db.SaveChangesAsync(ct);
                return;
            }
        }
        if (job.Hash is null)
        {
            job.Hash = hash;
            await db.SaveChangesAsync(ct);
        }
        if (!await SharedFolderOperation.Run(source, key, async () =>
        {
            if (!await IsActive(db, job, ct)) return false;
            await Publish(target, local, ct, async stage =>
            {
                job.NetworkIdentity = NetworkCopyDeletion.PublicationIdentity(stage.SafeFileHandle);
                await db.SaveChangesAsync(ct);
            });
            return true;
        }, wait: true, cancellationToken: ct)) return;
        job.Copied = true;
        await db.SaveChangesAsync(ct);
    }

    private async Task<(FileStream Stream, string Name, long Length, Guid LockKey, string? LocalHash)> OpenSource(JournalDbContext db, ProjectNetworkFile job, CancellationToken ct)
    {
        if (!job.FromDocument)
        {
            var (input, name) = await attachments.Read(job.OrderId, job.FileId, ct);
            return (input, name, input.Length, job.FileId, null);
        }
        var row = await db.Attachments.AsNoTracking().Where(a => a.Id == job.FileId &&
                db.CustomerOrderDocuments.Any(l => l.OrderId == job.OrderId && l.DocumentId == a.DocumentId))
            .Select(a => new { a.StorageKey, a.FileName, a.Size, a.DocumentId, a.LocalHash }).SingleOrDefaultAsync(ct) ?? throw new ApiError(404, "Вложение документа больше не связано с проектом.");
        using var local = new SaveDestination(files.Resolve(row.StorageKey), source.DatabasePath, storageRoot, readOnly: true);
        return (local.OpenRead() ?? throw new IOException("Локальное вложение документа недоступно."), row.FileName, row.Size, row.DocumentId, row.LocalHash);
    }

    private static async Task<bool> HasOwner(FileStream? stream, byte[] owner, CancellationToken ct)
    {
        if (stream is null || stream.Length != owner.Length) return false;
        var actual = new byte[owner.Length];
        await stream.ReadExactlyAsync(actual, ct);
        return actual.AsSpan().SequenceEqual(owner);
    }

    private static async Task Publish(SaveDestination target, Stream input, CancellationToken ct, Func<FileStream, Task>? beforePublish = null)
    {
        using var stage = target.CreateTemporary(readWrite: beforePublish is not null);
        var handle = stage.SafeFileHandle;
        var attempted = false;
        try
        {
            await input.CopyToAsync(stage, ct);
            stage.Flush(flushToDisk: true);
            ct.ThrowIfCancellationRequested();
            if (beforePublish is not null) await beforePublish(stage);
            target.Validate();
            attempted = true;
            target.Commit(handle, replaceIfExists: false);
        }
        finally
        {
            if (!attempted) SaveDestination.DiscardStage(handle);
        }
    }

    private SaveDestination DirectoryTarget(string path, bool canonical = false) =>
        new(path, source.DatabasePath, storageRoot, allowNetwork: true, canonical: canonical, directoryTarget: true);

    private SaveDestination CheckedFile(string directory, string name)
    {
        FileStore.ValidateName(name);
        var path = Path.Combine(directory, name);
        var target = new SaveDestination(path, source.DatabasePath, storageRoot, allowNetwork: true, canonical: true);
        if (Same(path, target.Path)) return target;
        target.Dispose();
        throw ForeignFolder();
    }

    internal static IQueryable<ProjectNetworkFile> ActiveJobs(JournalDbContext db, Guid? orderId = null) =>
        db.Set<ProjectNetworkFile>().Where(f => (orderId == null || f.OrderId == orderId) && !f.Copied && f.NetworkDeletion == NetworkDeletionState.None &&
            (f.FromDocument ? db.Attachments.Any(a => a.Id == f.FileId &&
                db.CustomerOrderDocuments.Any(l => l.OrderId == f.OrderId && l.DocumentId == a.DocumentId))
                : db.CustomerOrderAttachments.Any(a => a.Id == f.FileId && a.OrderId == f.OrderId)));

    private static Task<bool> IsActive(JournalDbContext db, ProjectNetworkFile job, CancellationToken ct) =>
        ActiveJobs(db, job.OrderId).AnyAsync(f => f.FromDocument == job.FromDocument && f.FileId == job.FileId, ct);

    private static string Leaf(string title)
    {
        var prefix = new string(title.Take(125).Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray());
        if (prefix.Length > 0 && char.IsHighSurrogate(prefix[^1])) prefix = prefix[..^1];
        prefix = prefix.Trim().TrimEnd(' ', '.');
        if (prefix.Length == 0) prefix = "Проект";
        var leaf = WithFolderToken(prefix);
        try { return FileStore.ValidateName(leaf); }
        catch (ApiError) { return FileStore.ValidateName("Проект " + leaf); }
    }

    private static string WithFolderToken(string prefix) => $"{prefix} [{Guid.NewGuid():N}]";

    private static byte[] OwnerBytes(Guid orderId, string leaf) => Encoding.UTF8.GetBytes($"DocumentJournal/project/1\n{orderId:N}\n{leaf}\n");

    private static string FileName(string name, Guid token)
    {
        FileStore.ValidateName(name);
        if (name.Length <= 220) return $"{token:N}-{name}";
        var extension = Path.GetExtension(name);
        var suffix = extension.AsSpan(0, Math.Min(219, extension.Length));
        if (!suffix.IsEmpty && char.IsHighSurrogate(suffix[^1])) suffix = suffix[..^1];
        var tail = name.AsSpan(0, Math.Min(220 - suffix.Length, name.Length - extension.Length));
        if (!tail.IsEmpty && char.IsHighSurrogate(tail[^1])) tail = tail[..^1];
        return $"{token:N}-{tail}{suffix}".TrimEnd(' ', '.');
    }

    private static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);
    private static IOException ForeignFolder() => new("Принадлежность сетевой папки проекту не подтверждена. Существующие файлы не изменены.");
    private static bool Expected(Exception ex) => ex is IOException or UnauthorizedAccessException or ApiError or ArgumentException or NotSupportedException or OperationCanceledException;
    private static bool CopyDispatchFailure(Exception ex) => Expected(ex) || ex is DbUpdateException or Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException;
    // The local change has already committed; do not turn a dispatch failure into a second upload.
    private static void TracePending(Exception ex) => System.Diagnostics.Trace.TraceWarning("Project copy remains pending: {0}", ex.Message);
    private static string Error(Exception ex) => ex is OperationCanceledException ? "Время сетевого копирования истекло." : ex.Message;
}

internal sealed class ProjectNetworkFolder
{
    [Column("order_id")] public Guid OrderId { get; set; }
    [Column("parent")] public string Parent { get; set; } = "";
    [Column("leaf")] public string Leaf { get; set; } = "";
    [Column("canonical_category")] public string? CanonicalCategory { get; set; }
    [Column("ready")] public bool Ready { get; set; }
    [Column("error")] public string? Error { get; set; }
}

internal sealed class ProjectNetworkFile
{
    [Column("order_id")] public Guid OrderId { get; set; }
    [Column("from_document")] public bool FromDocument { get; set; }
    [Column("file_id")] public Guid FileId { get; set; }
    [Column("token")] public Guid Token { get; set; } = Guid.NewGuid();
    [Column("hash")] public string? Hash { get; set; }
    [Column("copied")] public bool Copied { get; set; }
    [Column("network_identity")] public string? NetworkIdentity { get; set; }
    [Column("network_deletion")] public NetworkDeletionState NetworkDeletion { get; set; }
}
