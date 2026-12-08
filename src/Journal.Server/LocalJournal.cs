using Journal.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Journal.Data;

// Local journal without application-level authentication.
public sealed class LocalJournal : IDisposable
{
    private readonly Db source;
    private static readonly Guid LocalActorId = new("6de8b317-2fe0-44b0-ac12-646cd1d7f555");
    private readonly DocumentStore documents;
    private readonly CustomerOrderStore customerOrders;
    private readonly ProjectAttachmentStore projectAttachments;
    private readonly ProjectNetworkCopy projectNetwork;
    private readonly FileStore files;
    private readonly RegisteredMailStore registeredMail;
    private readonly BackupHistory backupHistory;
    private readonly string storageRoot;
    private readonly CancellationTokenSource stopping = new();
    private Task? cleanup;
    private bool disposed;
    private bool opened;
    public AuditActor Actor { get; } = new(LocalActorId, "local-" + LocalActorId.ToString("N"), "Локальный пользователь");
    public string DatabasePath { get; }
    internal Task<Guid?> FindIncomingDuplicate(string path, long size, CancellationToken ct) =>
        files.FindIncomingDuplicate(path, size, ct);
    public BackupResult? LastBackup { get; private set; }
    public DateTimeOffset? LastVerifiedBackupUtc { get; private set; }
    public bool BackupDateWriteFailed { get; private set; }

    public static IConfiguration LoadConfiguration() => new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("client.json", optional: true, reloadOnChange: false)
        .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false).AddEnvironmentVariables().Build();

    public LocalJournal(IConfiguration config, string? baseDirectory = null)
    {
        baseDirectory ??= AppContext.BaseDirectory;
        var connection = config.GetConnectionString("Database");
        if (string.IsNullOrWhiteSpace(connection)) connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(Db.WorkingRoot, "journal.db") }.ToString();
        var root = config["Storage:Root"];
        if (string.IsNullOrWhiteSpace(root)) root = Path.Combine(Db.WorkingRoot, "files");
        root = Db.LocalPath(root, baseDirectory);
        storageRoot = root;
        source = new Db(connection, baseDirectory);
        DatabasePath = source.DatabasePath;
        backupHistory = new BackupHistory(DatabasePath, storageRoot);
        documents = new DocumentStore(source);
        customerOrders = new CustomerOrderStore(source);
        var storageConfig = new ConfigurationBuilder().AddConfiguration(config)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:Root"] = root }).Build();
        files = new FileStore(source, storageConfig);
        projectAttachments = new ProjectAttachmentStore(source, files, storageRoot);
        projectNetwork = new ProjectNetworkCopy(source, files, projectAttachments, storageRoot, stopping.Token);
        registeredMail = new RegisteredMailStore(source, files, storageRoot);
    }

    public Task OpenLocal() => Run(async () =>
    {
        await source.Initialize();
        LastVerifiedBackupUtc = backupHistory.Read();
        opened = true;
        cleanup ??= Task.Run(() => new FileCleanup(files).Run(stopping.Token));
        return true;
    });

    private Task<T> WithActor<T>(Func<AuditActor, Task<T>> action) => Run(async () =>
    {
        if (!opened) throw new InvalidOperationException("Сначала откройте локальный журнал.");
        return await action(Actor);
    });

    private Task WithActor(Func<AuditActor, Task> action) => WithActor(async actor => { await action(actor); return true; });

    private Task<T> Run<T>(Func<Task<T>> action)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        // SQLite's async provider performs synchronous I/O; keep it off the dispatcher.
        return Task.Run(async () =>
        {
            try { return await action(); }
            catch (DbUpdateConcurrencyException) { throw new ApiError(409, "Запись уже изменена. Откройте её заново."); }
            catch (Exception ex) when (SqliteFailure(ex) is { SqliteErrorCode: 19 } failure &&
                failure.Message.Contains("registration number was already used", StringComparison.OrdinalIgnoreCase))
            { throw new ApiError(409, DocumentStore.NumberUnavailable); }
            catch (Exception ex) when (SqliteFailure(ex) is { SqliteExtendedErrorCode: 1555 or 2067 })
            { throw new ApiError(409, "Запись с таким ключом уже существует."); }
            catch (Exception ex) when (SqliteFailure(ex) is { SqliteErrorCode: 19 })
            { throw new ApiError(400, "Данные нарушают ограничения справочника или документа."); }
            catch (Exception ex) when (SqliteFailure(ex) is { SqliteErrorCode: 5 or 6 })
            { throw new ApiError(409, "Локальная база занята. Повторите операцию."); }
        });
    }

    private static SqliteException? SqliteFailure(Exception ex) => ex as SqliteException ?? ex.InnerException as SqliteException;

    public Task<List<EmployeeInfo>> Employees() => WithActor(_ => documents.Employees());
    public Task<Page<DocumentRow>> Search(DocumentFilter filter) => WithActor(_ => documents.Search(filter));
    public Task<DocumentDetail> GetDocument(Guid id) => WithActor(_ => documents.Get(id));
    public Task<Page<CustomerOrderInfo>> SearchCustomerOrders(string? text = null, int page = 1) => WithActor(_ => customerOrders.Search(text, page));
    public Task<CustomerOrderInfo> SaveCustomerOrder(Guid? id, int version, CustomerOrderWrite value) => WithActor(_ => id is { } key
        ? SharedFolderOperation.Run(source, key, () => customerOrders.Save(id, version, value))
        : customerOrders.Save(id, version, value));
    public Task<List<CustomerOrderDocumentRow>> CustomerOrderDocuments(Guid orderId) => WithActor(_ => customerOrders.Documents(orderId));
    public Task<Page<CustomerOrderDocumentRow>> CustomerOrderCandidates(Guid orderId, bool outgoing, string? text, int page = 1) =>
        WithActor(_ => customerOrders.Candidates(orderId, outgoing, text, page));
    public Task LinkCustomerOrderDocument(Guid orderId, Guid documentId) => WithActor(async _ =>
    {
        await ChangeProjectLink(orderId, documentId, () => customerOrders.Link(orderId, documentId));
        await projectNetwork.TryCopy(orderId);
    });
    public Task UnlinkCustomerOrderDocument(Guid orderId, Guid documentId) =>
        WithActor(_ => ChangeProjectLink(orderId, documentId, () => customerOrders.Unlink(orderId, documentId)));

    private Task ChangeProjectLink(Guid orderId, Guid documentId, Func<Task> change) =>
        SharedFolderOperation.Run(source, [(orderId, false), (documentId, false)], async () => { await change(); return true; });

    public Task<List<CustomerOrderAttachmentInfo>> ProjectAttachments(Guid orderId) => WithActor(_ => projectAttachments.List(orderId));
    public Task<CustomerOrderAttachmentInfo> UploadProjectAttachment(Guid orderId, string path) => WithActor(async actor =>
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var file = await SharedFolderOperation.Run(source, orderId,
            () => projectAttachments.Upload(orderId, Path.GetFileName(path), input, input.Length, actor, deadline.Token));
        await projectNetwork.TryCopy(orderId);
        return file;
    });
    public Task<ProjectNetworkCopyInfo> ProjectNetworkStatus(Guid orderId) => WithActor(_ => projectNetwork.Status(orderId));
    public Task<bool> RevealProjectNetworkFile(Guid orderId, Guid fileId, Func<string, Task<bool>> reveal, CancellationToken ct = default) =>
        WithActor(_ => projectNetwork.RevealFile(orderId, fileId, reveal, ct));
    public Task RetryProjectNetworkCopy(Guid orderId) => WithActor(_ => projectNetwork.TryCopy(orderId, waitForCompletion: true));
    public Task DownloadProjectAttachment(Guid orderId, Guid fileId, string destination) => WithActor(async _ =>
    {
        var file = await projectAttachments.Read(orderId, fileId);
        await using var input = file.Stream;
        await WriteFile(input, destination, TimeSpan.FromMinutes(15), stopping.Token, replaceIfExists: false);
    });
    public Task<CustomerOrderAttachmentInfo> CopyProjectAttachment(Guid orderId, Guid fileId, Guid expectedRevision, string? folder) =>
        WithActor(_ => projectAttachments.Copy(orderId, fileId, expectedRevision, folder));
    public Task<CustomerOrderAttachmentInfo> SetProjectAttachmentDate(Guid orderId, Guid fileId, Guid expectedRevision, DateOnly? date) =>
        WithActor(_ => projectAttachments.SetDate(orderId, fileId, expectedRevision, date));
    public Task DeleteProjectAttachment(Guid orderId, Guid fileId, Guid expectedRevision, bool deleteNetworkCopies = false) =>
        WithActor(actor => deleteNetworkCopies
            ? SharedFolderOperation.Run(source, [(orderId, true), (fileId, false)], () =>
            {
                var deletion = new NetworkCopyDeletion(stopping.Token);
                return projectAttachments.DeleteLocked(orderId, fileId, expectedRevision, actor,
                    () => deletion.Run(ct => projectNetwork.DeleteCopies(orderId, null, fileId, deletion, ct)));
            })
            : projectAttachments.Delete(orderId, fileId, expectedRevision, actor));

    public Task<Func<bool, Task>> PrepareCustomerOrderDeletion(Guid orderId, int version) => WithActor(async _ =>
    {
        await using (var db = source.CreateDbContext())
            await CustomerOrderStore.CheckDeletion(db, orderId, version);
        var expected = await ProjectMaterials();
        Func<bool, Task> confirm = deleteNetworkCopies => WithActor(async actor =>
        {
            var keys = expected.Select(m => (m.Source, false)).Append((orderId, false)).Append((orderId, true));
            await SharedFolderOperation.Run(source, keys, async () =>
            {
                var current = await ProjectMaterials();
                if (!expected.SequenceEqual(current)) throw MaterialsChanged();
                await using (var db = source.CreateDbContext())
                    await CustomerOrderStore.CheckDeletion(db, orderId, version);
                if (deleteNetworkCopies)
                {
                    var deletion = new NetworkCopyDeletion(stopping.Token);
                    await deletion.Run(ct => projectNetwork.DeleteCopies(orderId, null, null, deletion, ct));
                }
                await customerOrders.DeleteLocked(orderId, version, actor, deleteNetworkCopies);
                return true;
            });
        });
        return confirm;

        async Task<ProjectDeletionMaterial[]> ProjectMaterials()
        {
            await using var db = source.CreateDbContext();
            var links = db.CustomerOrderDocuments.Where(l => l.OrderId == orderId);
            var linked = await links.Select(l => l.DocumentId).ToListAsync();
            var linkedFiles = await db.Attachments.Where(f => links.Any(l => l.DocumentId == f.DocumentId))
                .Select(f => new ProjectDeletionMaterial(f.DocumentId, f.Id, Guid.Empty, 1)).ToListAsync();
            var own = await db.CustomerOrderAttachments.Where(f => f.OrderId == orderId)
                .Select(f => new ProjectDeletionMaterial(f.Id, f.Id, f.Revision, 2)).ToListAsync();
            return linked.Select(id => new ProjectDeletionMaterial(id, Guid.Empty, Guid.Empty, 0))
                .Concat(linkedFiles).Concat(own).OrderBy(m => m.Kind).ThenBy(m => m.Source).ThenBy(m => m.File).ToArray();
        }
    });

    private sealed record ProjectDeletionMaterial(Guid Source, Guid File, Guid Revision, int Kind);

    public Task<long> NextRegistrationNumber(int year, bool outgoing = false, bool memo = false, bool order = false, bool tripOrder = false) =>
        WithActor(_ => documents.NextRegistrationNumber(year, outgoing, memo, order, tripOrder));
    public Task<DocumentDetail> Save(Guid? id, DocumentWrite value) => WithActor(actor => id is { } key
        ? SharedFolderOperation.Run(source, key, () => documents.Save(id, value, actor))
        : documents.Save(id, value, actor));
    public Task<DocumentDetail> CorrectRegistration(Guid id, RegistrationCorrection value) => WithActor(actor => documents.CorrectRegistration(id, value, actor));
    public Task Archive(Guid id, int version, bool archive) => WithActor(actor =>
        SharedFolderOperation.Run(source, id, async () => { await documents.Archive(id, version, archive, actor); return true; }));
    public Task Delete(Guid id, int version, bool deleteNetworkCopies = false) => WithActor(actor => deleteNetworkCopies
        ? DeleteWithDocumentCopies(id, null, version, actor) : documents.Delete(id, version, actor));
    public Task DeleteFile(Guid id, Guid file, int version, bool deleteNetworkCopies = false) => WithActor(actor => deleteNetworkCopies
        ? DeleteWithDocumentCopies(id, file, version, actor) : files.Delete(id, file, version, actor));

    private async Task DeleteWithDocumentCopies(Guid id, Guid? fileId, int version, AuditActor actor)
    {
        var projects = await LinkedProjects();
        await SharedFolderOperation.Run(source, projects.Select(project => (project, true)).Append((id, false)), async () =>
        {
            var current = await LinkedProjects();
            if (!projects.SequenceEqual(current)) throw MaterialsChanged();
            await using (var db = source.CreateDbContext())
            {
                if (fileId is { } file) await FileStore.CheckDeletion(db, id, file, version);
                else await DocumentStore.CheckDeletion(db, id, version);
            }
            var deletion = new NetworkCopyDeletion(stopping.Token);
            await deletion.Run(async ct =>
            {
                await registeredMail.DeleteCopies(id, fileId, deletion, ct);
                foreach (var project in projects)
                    await projectNetwork.DeleteCopies(project, id, fileId, deletion, ct);
            });
            if (fileId is { } key) await files.DeleteLocked(id, key, version, actor, deleteNetworkCopies: true);
            else await documents.DeleteLocked(id, version, actor, deleteNetworkCopies: true);
            return true;
        });

        async Task<Guid[]> LinkedProjects()
        {
            await using var db = source.CreateDbContext();
            var ids = await db.CustomerOrderDocuments.Where(l => l.DocumentId == id).Select(l => l.OrderId).ToListAsync();
            return ids.Order().ToArray();
        }
    }

    private static ApiError MaterialsChanged() => new(409, "Связанные материалы изменились. Обновите карточку и подтвердите удаление заново.");
    public Task<Page<AuditRow>> History(AuditFilter filter) => WithActor(_ => documents.History(filter));
    public Task<List<DocumentRow>> Rows(DocumentFilter filter) => WithActor(async _ => (await documents.Search(filter, true)).Items);
    public Task SaveEmployee(Guid? id, EmployeeWrite value) => WithActor(actor => documents.SaveEmployee(id ?? Guid.NewGuid(), value, id is null, actor));
    public Task<string> RegisteredMailRoot(bool outgoing = false, bool memo = false, bool order = false, bool tripOrder = false) => WithActor(_ => registeredMail.Root(outgoing, memo, order, tripOrder));
    public Task<string> RegisteredMailParent() => WithActor(_ => registeredMail.Parent());
    public Task SetRegisteredMailRoot(string parent) => WithActor(actor => registeredMail.SetRoot(parent, actor));
    public Task<string?> ConfirmSharedCopy(Guid id, int version, string expectedRoot) => WithActor(async actor =>
    {
        return await SharedFolderOperation.Run(source, id, () => registeredMail.Confirm(id, version, expectedRoot, actor))
            ?? await registeredMail.TryCopy(id, verifyCompleted: false);
    });
    public Task<string?> RetrySharedCopy(Guid id) => WithActor(_ => registeredMail.TryCopy(id, verifyCompleted: true));
    internal Task<NetworkQueueRow[]> ReadNetworkQueue() => WithActor(async _ =>
    {
        await using var db = source.CreateDbContext();
        return await NetworkQueue.Read(db);
    });

    internal Task<string?> RetryNetworkQueue(NetworkQueueRow row) => WithActor(async _ =>
    {
        if (!row.CanRetry) return "Откройте карточку или настройки общей папки.";
        if (!row.IsProject) return await registeredMail.TryCopy(row.Id, verifyCompleted: false, stopping.Token, queueOnly: true);
        return await projectNetwork.RetryPending(row.Id);
    });
    public Task<bool> RevealDocumentSharedFile(Guid id, Guid fileId, Func<string, Task<bool>> reveal, CancellationToken ct = default) =>
        WithActor(_ => registeredMail.RevealFile(id, fileId, reveal, ct));
    public Task<string?> MoveSharedFolder(Guid id, SharedFolderMove value) => WithActor(actor => registeredMail.Move(id, value, actor));
    internal static string UpdateSchema() => BackupDatabaseGuard.ExpectedFingerprint;

    public Task<BackupResult> CreateBackup(string destination) => CreateBackup(destination, temporaryInMemory: false);

    internal Task<BackupResult> CreateUpdateBackup(string destination) => CreateBackup(destination, temporaryInMemory: true);

    private Task<BackupResult> CreateBackup(string destination, bool temporaryInMemory) => WithActor(_ =>
    {
        var result = new BackupStore(source, files, storageRoot).Create(destination, stopping.Token, temporaryInMemory);
        LastBackup = result;
        BackupDateWriteFailed = !backupHistory.TryRecord(result.VerifiedAtUtc);
        LastVerifiedBackupUtc = backupHistory.Read() is { } recorded && recorded > result.VerifiedAtUtc ? recorded : result.VerifiedAtUtc;
        return Task.FromResult(result);
    });
    public Task<BackupResult> RestoreBackup(string archive, string newDirectory) => Run(() =>
        Task.FromResult(new BackupStore(source, files, storageRoot).Restore(archive, newDirectory, stopping.Token)));

    public Task<string?> Upload(Guid id, int version, string path) => WithActor(async actor =>
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        return await Upload(id, version, Path.GetFileName(path), input, actor);
    });

    public Task<string?> Upload(Guid id, int version, string name, FileStream input) =>
        WithActor(actor => Upload(id, version, name, input, actor));

    private async Task<string?> Upload(Guid id, int version, string name, Stream input, AuditActor actor)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        try
        {
            await SharedFolderOperation.Run(source, id, async () =>
            {
                await files.Upload(id, version, name, input, input.Length, actor, deadline.Token);
                return true;
            });
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        { throw new TimeoutException("Время добавления файла истекло. Обновите карточку перед повтором: операция могла сохраниться.", ex); }
        string? warning;
        try { warning = await registeredMail.TryCopy(id, verifyCompleted: false); }
        catch (ApiError ex) when (ex.Status == 404) { return "Файл был сохранён, но карточка уже удалена. Общая копия не создавалась."; }
        await projectNetwork.TryDocument(id);
        return warning;
    }

    public Task Download(Guid id, Guid file, string destination, CancellationToken ct = default) => WithActor(async _ =>
    {
        var result = await files.Download(id, file);
        await using var input = new FileStream(result.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, true);
        await WriteFile(input, destination, TimeSpan.FromMinutes(15), ct);
    });

    public Task Export(DocumentFilter filter, string destination) => WithActor(async _ =>
    {
        var rows = (await documents.Search(filter, true)).Items;
        await using var input = new MemoryStream(ExcelExport.Create(rows, filter.IsOutgoing, filter.IsMemo, filter.IsOrder, filter.IsTripOrder));
        await WriteFile(input, destination, TimeSpan.FromMinutes(15));
    });

    internal async Task WriteFile(Stream input, string destination, TimeSpan timeout, CancellationToken ct = default, bool replaceIfExists = true)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        using var safe = new SaveDestination(destination, DatabasePath, storageRoot);
        if (!replaceIfExists && safe.FileExisted)
            throw new IOException("Файл назначения уже существует. Выберите новое имя.");
        try
        {
            await using var output = safe.CreateTemporary();
            var committed = false;
            try
            {
                await input.CopyToAsync(output, deadline.Token);
                await output.FlushAsync(deadline.Token);
                if (!replaceIfExists) output.Flush(flushToDisk: true);
                deadline.Token.ThrowIfCancellationRequested();
                safe.Validate();
                safe.Commit(output.SafeFileHandle, replaceIfExists);
                committed = true;
            }
            finally { if (!committed) SaveDestination.Discard(output.SafeFileHandle); }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new TimeoutException("Время сохранения файла истекло. Частичная копия не сохранена; повторите попытку.", ex); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stopping.Cancel();
        try { cleanup?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError("File cleanup failed during shutdown; pending deletions remain queued: {0}", ex); }
        finally { stopping.Dispose(); }
    }
}
