using System.Security.Cryptography;
using Journal.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Journal.Data;

internal sealed class ProjectAttachmentStore(Db source, FileStore files, string storageRoot)
{
    internal async Task<List<CustomerOrderAttachmentInfo>> List(Guid orderId)
    {
        await using var db = source.CreateDbContext();
        await RequireOrder(db, orderId, default);
        return (await db.CustomerOrderAttachments.AsNoTracking().Where(f => f.OrderId == orderId)
            .OrderBy(f => EF.Functions.Collate(f.FileName, "UNICODE_NOCASE")).ThenBy(f => f.Id).ToListAsync())
            .ConvertAll(f => f.Info());
    }

    internal async Task<CustomerOrderAttachmentInfo> Upload(Guid orderId, string name, Stream input, long length, AuditActor actor, CancellationToken ct)
    {
        FileStore.ValidateName(name);
        if (length < 0 || length > files.MaxFileBytes) throw new ApiError(413, "Файл превышает установленный лимит.");
        using var database = new FileStream(source.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        await using var db = source.CreateDbContext();
        await RequireOrder(db, orderId, ct);
        var file = new CustomerOrderAttachment { OrderId = orderId, FileName = name };
        file.StorageKey = $"{FileStore.ProjectPrefix}{orderId:N}/{file.Id:N}";
        var path = files.Resolve(file.StorageKey);
        using var projects = new SaveDestination(Path.Combine(storageRoot, "projects"), source.DatabasePath, storageRoot,
            directoryTarget: true, privateStorage: true);
        projects.EnsureProjectStorageDirectory();
        using var directory = new SaveDestination(Path.Combine(projects.Path, orderId.ToString("N")), source.DatabasePath, storageRoot,
            canonical: true, directoryTarget: true, privateStorage: true);
        directory.EnsureProjectStorageDirectory();
        // Use a pinned, link-free parent even though this directory is inside the private store.
        using var destination = new SaveDestination(path, source.DatabasePath, storageRoot, privateStorage: true);
        destination.CheckMoveFileSystem();
        using var staged = destination.CreateTemporary(readWrite: true);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) != 0)
            {
                file.Size += read;
                if (file.Size > length) throw new IOException("Размер исходного файла изменился во время чтения.");
                hash.AppendData(buffer, 0, read);
                await staged.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            if (file.Size != length) throw new IOException("Размер исходного файла изменился во время чтения.");
            file.Hash = Convert.ToHexString(hash.GetHashAndReset());
            staged.Flush(flushToDisk: true);
            file.LocalIdentity = ProjectShare.CaptureIdentity(staged.SafeFileHandle, create: true);
            db.CustomerOrderAttachments.Add(file);
            db.AddAudit(actor, "Добавление файла проекта", new { OrderId = orderId, FileId = file.Id, FileName = name, file.Size });
        }
        catch { DiscardStage(staged); throw; }
        await PersistStage(db, file, staged, ct, () => destination.Commit(staged.SafeFileHandle, replaceIfExists: false));
        return file.Info();
    }

    internal async Task<(FileStream Stream, string Name)> Read(Guid orderId, Guid fileId, CancellationToken ct = default)
    {
        await using var db = source.CreateDbContext();
        var file = await Find(db, orderId, fileId);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        return (await OpenLocal(file, deadline.Token), file.FileName);
    }

    internal Task<CustomerOrderAttachmentInfo> SetDate(Guid orderId, Guid fileId, Guid expectedRevision, DateOnly? date) =>
        SharedFolderOperation.Run(source, fileId, async () =>
        {
            await using var db = source.CreateDbContext();
            var file = await CheckConfirmation(db, orderId, fileId, expectedRevision);
            if (file.FileDate == date) return file.Info();
            file.FileDate = date;
            file.Revision = Guid.NewGuid();
            await db.SaveChangesAsync();
            return file.Info();
        });

    internal Task<CustomerOrderAttachmentInfo> Copy(Guid orderId, Guid fileId, Guid expectedRevision, string? folder) =>
        SharedFolderOperation.Run(source, fileId, async () =>
        {
            await using var db = source.CreateDbContext();
            var file = await CheckConfirmation(db, orderId, fileId, expectedRevision);
            if (file.State is not (ProjectAttachmentState.Local or ProjectAttachmentState.Prepared or ProjectAttachmentState.Published))
                throw new ApiError(409, "Повтор копирования недоступен после восстановления или начала удаления.");
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            var persisting = false;
            try
            {
                var root = ProjectShare.LocalFolder(folder ?? file.Root ?? "");
                if (file.Root is not null && !root.Equals(file.Root, StringComparison.OrdinalIgnoreCase))
                    throw new ApiError(409, "Общая копия уже привязана к другой папке.");
                using var target = OpenDestination(root, file.CopyName);
                var directoryIdentity = target.ProjectDirectoryIdentity();
                if (file.State is ProjectAttachmentState.Prepared or ProjectAttachmentState.Published)
                {
                    RequireDirectory(file, directoryIdentity);
                    using var stage = OpenDestination(Path.GetDirectoryName(target.Path)!, file.StageName!, canonical: true);
                    using var published = target.OpenProjectCopy();
                    using var staged = stage.OpenProjectCopy(delete: true);
                    if (published is not null && staged is not null)
                        throw new IOException("Имя общей копии уже занято или рядом остался другой файл. Существующие файлы не изменены.");
                    if ((published is null && staged is null) || (file.State == ProjectAttachmentState.Published && published is null))
                        throw new IOException("Не удалось однозначно найти сохранённую копию проекта. Существующие файлы не изменены.");
                    await VerifyExternal((published ?? staged)!, file, deadline.Token);
                    if (staged is not null) Publish(target, staged);
                    await AcknowledgePublication();
                }
                else
                {
                    using (var existing = target.OpenProjectCopy())
                        if (existing is not null) throw new IOException("Имя общей копии уже занято. Существующий файл не изменён.");
                    await using var input = await OpenLocal(file, deadline.Token);
                    var stageName = ProjectShare.NewStageName();
                    using var staged = target.CreateTemporary(readWrite: true, temporaryName: stageName);
                    string identity;
                    try
                    {
                        await input.CopyToAsync(staged, deadline.Token);
                        staged.Flush(flushToDisk: true);
                        identity = ProjectShare.CaptureIdentity(staged.SafeFileHandle, create: true);
                        if (!await ProjectShare.MatchesContent(staged, identity, file.Size, file.Hash, deadline.Token))
                            throw new IOException("Не удалось подтвердить временную копию проекта.");
                    }
                    catch { DiscardStage(staged); throw; }
                    file.Root = root;
                    file.DirectoryIdentity = directoryIdentity;
                    file.StageName = stageName;
                    file.CopyIdentity = identity;
                    file.State = ProjectAttachmentState.Prepared;
                    file.CopyError = null;
                    file.Revision = Guid.NewGuid();
                    persisting = true;
                    await PersistStage(db, file, staged, deadline.Token);
                    persisting = false;
                    Publish(target, staged);
                    await AcknowledgePublication();
                }
            }
            catch (Exception ex) when (!persisting && Expected(ex))
            {
                file.CopyError = Failure(ex);
                await SaveCopyState();
            }
            return file.Info();

            async Task AcknowledgePublication()
            {
                // The verified file and its pinned directory must remain held until SQLite acknowledges publication.
                file.State = ProjectAttachmentState.Published;
                file.CopyError = null;
                persisting = true;
                await SaveCopyState();
                persisting = false;
            }

            async Task SaveCopyState()
            {
                if (!db.ChangeTracker.HasChanges()) return;
                file.Revision = Guid.NewGuid();
                await db.SaveChangesAsync();
            }
        });

    internal Task Delete(Guid orderId, Guid fileId, Guid expectedRevision, AuditActor actor) =>
        SharedFolderOperation.Run(source, fileId, () => DeleteLocked(orderId, fileId, expectedRevision, actor));

    internal async Task<bool> DeleteLocked(Guid orderId, Guid fileId, Guid expectedRevision, AuditActor actor,
        Func<Task>? deleteNetwork = null)
        {
            await using var db = source.CreateDbContext();
            var file = await CheckConfirmation(db, orderId, fileId, expectedRevision);
            if (file.State == ProjectAttachmentState.Detached)
                throw new ApiError(409, "Работа с прежней общей копией после восстановления запрещена.");
            if (file.State is not (ProjectAttachmentState.Local or ProjectAttachmentState.Published or ProjectAttachmentState.DeletePending))
                throw new ApiError(409, "Удаление недоступно, пока не подтверждена публикация общей копии проекта.");
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            using var local = await OpenLocal(file, deadline.Token);
            if (deleteNetwork is not null) await deleteNetwork();
            if (file.State != ProjectAttachmentState.Local)
            {
                var savingIntent = false;
                try
                {
                    var root = ProjectShare.LocalFolder(file.Root!);
                    using var target = OpenDestination(root, file.CopyName);
                    RequireDirectory(file, target.ProjectDirectoryIdentity());
                    using (var published = target.OpenProjectCopy(delete: true))
                    {
                        if (published is null)
                            throw new IOException("Прежняя копия не найдена однозначно. Отсутствие файла не подтверждает его удаление.");
                        await VerifyExternal(published, file, deadline.Token);
                        if (file.State == ProjectAttachmentState.Published)
                        {
                            file.State = ProjectAttachmentState.DeletePending;
                            file.CopyError = null;
                            file.Revision = Guid.NewGuid();
                            savingIntent = true;
                            await db.SaveChangesAsync(); // Durable intent before deleting the exact verified open file.
                            savingIntent = false;
                        }
                        SaveDestination.Discard(published.SafeFileHandle);
                    }
                    // Missing is evidence only in the invocation that successfully marked the verified handle for deletion.
                    using var remaining = target.OpenProjectCopy();
                    if (remaining is not null)
                        throw new IOException("Не удалось подтвердить удаление общей копии. Оставшиеся файлы не изменены.");
                }
                catch (Exception ex) when (!savingIntent && Expected(ex))
                {
                    var error = Failure(ex);
                    if (file.CopyError != error)
                    {
                        file.CopyError = error;
                        file.Revision = Guid.NewGuid();
                        await db.SaveChangesAsync();
                    }
                    throw new ApiError(409, error);
                }
            }
            await using var tx = await db.Database.BeginTransactionAsync();
            db.FileDeletions.Add(new FileDeletion
            {
                StorageKey = file.StorageKey, LocalIdentity = file.LocalIdentity, LocalSize = file.Size, LocalHash = file.Hash
            });
            db.CustomerOrderAttachments.Remove(file);
            db.AddAudit(actor, "Удаление файла проекта", new { OrderId = orderId, FileId = file.Id, file.FileName, DeleteNetworkCopies = deleteNetwork is not null });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return true;
        }

    private async Task PersistStage(JournalDbContext db, CustomerOrderAttachment file, FileStream stage, CancellationToken ct, Action? publishLocal = null)
    {
        var commitAttempted = false;
        var canDiscard = true;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            canDiscard = false;
            try
            {
                if (publishLocal is not null)
                {
                    await ProjectNetworkCopy.Enqueue(db, file.OrderId, fromDocument: false, [file.Id]);
                    publishLocal();
                }
                await db.SaveChangesAsync(ct);
            }
            catch
            {
                await tx.RollbackAsync(); // Only a proven rejection authorizes cleanup of the owned handle.
                canDiscard = true;
                throw;
            }
            commitAttempted = true;
            await tx.CommitAsync(ct);
        }
        catch (Exception) when (commitAttempted)
        {
            // A commit can succeed without returning success. A fresh connection must see this exact plan.
            await using var fresh = source.CreateDbContext();
            if (!await fresh.CustomerOrderAttachments.AsNoTracking().AnyAsync(row => row.Id == file.Id && row.OrderId == file.OrderId &&
                row.Revision == file.Revision && row.State == file.State && row.StorageKey == file.StorageKey && row.FileName == file.FileName &&
                row.Hash == file.Hash && row.Size == file.Size && row.LocalIdentity == file.LocalIdentity &&
                row.Root == file.Root && row.DirectoryIdentity == file.DirectoryIdentity &&
                row.CopyIdentity == file.CopyIdentity && row.StageName == file.StageName))
                throw;
        }
        finally { if (canDiscard) DiscardStage(stage); }
    }

    private static void DiscardStage(FileStream stage)
    {
        try { SaveDestination.Discard(stage.SafeFileHandle); }
        catch (IOException ex) { System.Diagnostics.Trace.TraceWarning("Project attachment stage remains: {0}", ex.Message); }
    }

    private async Task<FileStream> OpenLocal(CustomerOrderAttachment file, CancellationToken ct)
    {
        using var local = new SaveDestination(files.Resolve(file.StorageKey), source.DatabasePath, storageRoot, readOnly: true, privateStorage: true);
        var input = local.OpenProjectCopy(exclusive: false) ?? throw new ApiError(503, "Файл временно недоступен в локальном хранилище. Обратитесь к администратору.");
        try
        {
            if (!await ProjectShare.MatchesContent(input, file.LocalIdentity, file.Size, file.Hash, ct))
                throw new ApiError(409, "Не удалось подтвердить локальный файл проекта. Файл не изменён.");
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    private static async Task VerifyExternal(FileStream stream, CustomerOrderAttachment file, CancellationToken ct)
    {
        if (!await ProjectShare.MatchesContent(stream, file.CopyIdentity!, file.Size, file.Hash, ct))
            throw new IOException("Принадлежность и неизменность общей копии не подтверждены. Файл не удалён и не заменён.");
    }

    private static void Publish(SaveDestination target, FileStream staged)
    {
        try { target.Commit(staged.SafeFileHandle, replaceIfExists: false); }
        catch (IOException ex)
        {
            throw new IOException("Публикация общей копии заблокирована: имя может быть занято или папка недоступна. Существующий файл не заменён.", ex);
        }
    }

    private SaveDestination OpenDestination(string folder, string name, bool canonical = false)
    {
        var destination = new SaveDestination(Path.Combine(folder, FileStore.ValidateName(name)), source.DatabasePath, storageRoot, canonical: canonical);
        if (Path.GetFileName(destination.Path).Equals(name, StringComparison.OrdinalIgnoreCase)) return destination;
        destination.Dispose();
        throw new IOException("Имя общей копии разрешилось в другой файл. Существующие файлы не изменены.");
    }

    private static void RequireDirectory(CustomerOrderAttachment file, string identity)
    {
        if (identity != file.DirectoryIdentity || !ProjectShare.IsStageName(file.StageName))
            throw new IOException("Не подтверждена исходная папка или план общей копии. Существующие файлы не изменены.");
    }

    private static bool Expected(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or ApiError or NotSupportedException or OperationCanceledException;

    private static string Failure(Exception ex) => "Локальный файл сохранён. " +
        (ex is OperationCanceledException ? "Время проверки общей копии истекло." : ex.Message);

    private static async Task RequireOrder(JournalDbContext db, Guid orderId, CancellationToken ct)
    {
        if (!await db.CustomerOrders.AnyAsync(o => o.Id == orderId, ct)) throw new ApiError(404, "Проект не найден.");
    }

    private static async Task<CustomerOrderAttachment> Find(JournalDbContext db, Guid orderId, Guid fileId)
    {
        var file = await db.CustomerOrderAttachments.SingleOrDefaultAsync(f => f.Id == fileId && f.OrderId == orderId)
            ?? throw new ApiError(404, "Файл проекта не найден.");
        if (file.StorageKey != $"{FileStore.ProjectPrefix}{orderId:N}/{fileId:N}")
            throw new ApiError(409, "Не удалось подтвердить ключ локального файла проекта. Файл не изменён.");
        return file;
    }

    private static async Task<CustomerOrderAttachment> CheckConfirmation(JournalDbContext db, Guid orderId, Guid fileId, Guid expectedRevision)
    {
        // Callers hold the cross-process attachment lock until the operation finishes.
        var file = await Find(db, orderId, fileId);
        if (file.Revision != expectedRevision)
            throw new ApiError(409, "Состояние файла проекта изменилось. Обновите карточку и подтвердите действие заново.");
        return file;
    }
}
