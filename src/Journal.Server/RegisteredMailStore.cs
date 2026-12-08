using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Journal.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Journal.Data;

// SQLite/local blobs are authoritative. The share is an append-only, explicitly confirmed copy.
internal sealed partial class RegisteredMailStore(Db source, FileStore files, string storageRoot)
{
    internal const string OwnerFile = ".documentjournal-owner";
    private const string IncomingFolder = "Зарегистрированная почта", OutgoingFolder = "Исходящая почта";

    public async Task<string> Parent()
    {
        await using var db = source.CreateDbContext();
        return await ReadParent(db);
    }

    public async Task<string> Root(bool outgoing = false, bool memo = false, bool order = false, bool tripOrder = false)
    {
        var parent = await Parent();
        return parent.Length == 0 ? "" : Path.Combine(parent, Category(outgoing, memo, order, tripOrder));
    }

    private static string Category(bool outgoing, bool memo, bool order, bool tripOrder) =>
        tripOrder ? TripOrder.Folder : order ? OrganizationOrder.Folder : memo ? Memo.Folder : outgoing ? OutgoingFolder : IncomingFolder;

    internal static async Task<string> ReadParent(JournalDbContext db)
    {
        var root = await db.RegisteredMailSettings.Where(s => s.Id == 1).Select(s => s.Root).SingleOrDefaultAsync();
        return ConfiguredParent(root);
    }

    private static string ConfiguredParent(string? root)
    {
        // Keep the SQLite representation and reuse a previous setting only when its layout already matches.
        if (string.IsNullOrEmpty(root)) return "";
        try
        {
            root = SaveDestination.SharedPath(root);
            return IncomingFolder.Equals(Path.GetFileName(root), StringComparison.OrdinalIgnoreCase) ? ParentPath(Path.GetDirectoryName(root)!) : "";
        }
        catch (Exception ex) when (ex is ApiError or ArgumentException) { return ""; }
    }

    private static string ParentPath(string parent)
    {
        if (string.IsNullOrWhiteSpace(parent)) return "";
        parent = SaveDestination.SharedPath(parent, allowRoot: true);
        RejectCategoryParent(parent);
        return parent;
    }

    private static void RejectCategoryParent(string parent)
    {
        parent = parent.TrimEnd('\\');
        var name = parent[(parent.LastIndexOf('\\') + 1)..]; // Path.GetFileName omits UNC share roots.
        if (new[] { IncomingFolder, OutgoingFolder, Memo.Folder, OrganizationOrder.Folder, TripOrder.Folder }.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new ApiError(400, "Выберите общую родительскую папку, а не папку одного из разделов.");
    }

    public async Task SetRoot(string parent, AuditActor actor)
    {
        parent = ParentPath(parent);
        var root = parent.Length == 0 ? "" : Path.Combine(parent, IncomingFolder);
        await using var db = source.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var setting = await db.RegisteredMailSettings.FindAsync(1);
        var before = ConfiguredParent(setting?.Root);
        if (before.Length == 0) before = setting?.Root ?? "";
        if (setting is null) db.RegisteredMailSettings.Add(setting = new RegisteredMailSetting());
        setting.Root = root;
        db.AddAudit(actor, "Папка зарегистрированной почты", new { Before = before, After = parent });
        await db.SaveChangesAsync(); await tx.CommitAsync();
    }

    public async Task<string?> Confirm(Guid id, int version, string expectedRoot, AuditActor actor)
    {
        expectedRoot = string.IsNullOrWhiteSpace(expectedRoot) ? "" : SaveDestination.SharedPath(expectedRoot);
        await using var db = source.CreateDbContext();
        var (preview, _, alreadyBound) = await CheckConfirmation();
        if (alreadyBound) return null;

        SaveDestination target;
        try { target = OpenParentForCopy(expectedRoot, preview.Year); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Не удалось проверить общую родительскую папку. Карточка не привязана: восстановите подключение или исправьте путь в настройках и подтвердите копирование заново. " + ex.Message;
        }

        using (target)
        {
            // Keep verified directories pinned through commit without waiting on SMB inside a SQLite write transaction.
            await using var tx = await db.Database.BeginTransactionAsync();
            var (document, parent, bound) = await CheckConfirmation();
            if (!bound)
            {
                var folder = new RegisteredMailFolder { DocumentId = id, Root = expectedRoot, Year = document.Year, Number = document.Number,
                    NomenclatureCode = document.NomenclatureCode, IsMemo = document.IsMemo, IsOrder = document.IsOrder, IsTripOrder = document.IsTripOrder,
                    SiblingSourceRoot = parent, ResolvedRoot = target.Path };
                db.RegisteredMailFolders.Add(folder);
                db.AddAudit(actor, "Подтверждение общей копии", new { Folder = folder.Path }, document);
                await db.SaveChangesAsync();
            }
            await tx.CommitAsync(); // Persist ownership and intent before creating any copy folders.
        }
        return null;

        async Task<(DocumentDetail Document, string Parent, bool Bound)> CheckConfirmation()
        {
            var document = await DocumentStore.Read(db, id);
            DocumentStore.CheckVersion(document, version);
            var parent = await ReadParent(db);
            var root = parent.Length == 0 ? "" : Path.Combine(parent, Category(document.IsOutgoing, document.IsMemo, document.IsOrder, document.IsTripOrder));
            if (!root.Equals(expectedRoot, StringComparison.Ordinal))
                throw new ApiError(409, "Общая папка изменилась после показа пути. Проверьте новый путь и подтвердите копирование заново. Карточка сохранена локально.");
            if (root.Length == 0) throw new ApiError(400, "Карточка уже сохранена локально. Сначала выберите общую родительскую папку в настройках, затем подтвердите копирование в карточке.");
            var boundRoot = await db.RegisteredMailFolders.Where(f => f.DocumentId == id).Select(f => f.Root).SingleOrDefaultAsync();
            if (boundRoot is not null && !boundRoot.Equals(expectedRoot, StringComparison.Ordinal))
                throw new ApiError(409, "Карточка уже привязана к другому корню. Откройте её заново и проверьте путь; копирование по новому подтверждению не выполнялось.");
            return (document, parent, boundRoot is not null);
        }
    }

    public async Task<string?> TryCopy(Guid id, bool verifyCompleted, CancellationToken cancellationToken = default, bool queueOnly = false)
    {
        try
        {
            return await SharedFolderOperation.Run(source, id, () => CopyLocked(id, verifyCompleted, cancellationToken, queueOnly));
        }
        catch (Exception ex) when (ex is not ApiError { Status: 404 } &&
            (CopyFailure(ex) || ex is DbUpdateException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException))
        {
            // A failed status write must not turn a successfully committed local upload into a second upload.
            System.Diagnostics.Trace.TraceError("Registered mail copy remains pending for {0}: {1}", id, ex);
            return "Локальные данные сохранены; не удалось завершить или записать состояние общей копии. Обновите карточку и повторите копирование. " + ex.Message;
        }
    }

    private async Task<string?> CopyLocked(Guid id, bool verifyCompleted, CancellationToken cancellationToken, bool queueOnly = false)
    {
        await using var db = source.CreateDbContext();
        await DocumentStore.Read(db, id);
        var folder = await db.RegisteredMailFolders.SingleOrDefaultAsync(f => f.DocumentId == id);
        if (folder is null) return null;
        if (folder.MoveYear.HasValue) return "Подтверждённый перенос общей папки не завершён. Копирование не выполнялось; используйте отдельное действие «Повторить перенос папки…» на вкладке «Файлы».";
        if (queueOnly && folder.FolderReady && folder.LastError is null &&
            !await db.Attachments.AnyAsync(a => a.DocumentId == id && a.NetworkDeletion == NetworkDeletionState.None &&
                (a.CopiedAt == null || a.CopyError != null), cancellationToken)) return null;
        folder.LastAttemptAt = DateTimeOffset.UtcNow;
        folder.LastError = null;
        await db.SaveChangesAsync();
        try
        {
            var document = await db.Documents.AsNoTracking().SingleAsync(d => d.Id == id);
            if (document.IsTripOrder != folder.IsTripOrder || document.IsOrder != folder.IsOrder || document.IsMemo != folder.IsMemo || document.RegistrationYear != folder.Year || document.RegistrationNumber != folder.Number || document.NomenclatureCode != folder.NomenclatureCode)
                throw new IOException("Номер/год или код исходящего отличаются от привязанной папки. Нужен отдельно подтверждённый план переноса/переименования: «Перенести папку…» на вкладке «Файлы». Прежняя папка и её файлы остаются на месте. Копирование остановлено.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            var category = Category(document.IsOutgoing, document.IsMemo, document.IsOrder, document.IsTripOrder);
            using var root = OpenCopyRoot(folder, category);
            var resolvedRoot = Path.GetDirectoryName(root.Path)!;
            if (folder.ResolvedRoot is not null && !folder.ResolvedRoot.Equals(resolvedRoot, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Корневая папка теперь указывает на другой диск/ресурс. Копирование остановлено; восстановите прежнее подключение. Автоматического переноса нет.");
            folder.ResolvedRoot = resolvedRoot;
            // Persist before creating copy folders; null rules out a previously published source, even after a crash.
            await db.SaveChangesAsync();
            var yearPath = Path.Combine(resolvedRoot, folder.Year.ToString(System.Globalization.CultureInfo.InvariantCulture));
            EnsureCopyDirectory(yearPath);
            using var year = Safe(Path.Combine(yearPath, ".documentjournal-probe"), canonical: true);
            if (!yearPath.Equals(Path.GetDirectoryName(year.Path), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Путь папки года изменился. Копирование остановлено.");
            var folderPath = Path.Combine(yearPath, Registration.Folder(folder.NomenclatureCode, folder.Number, folder.IsTripOrder));
            await EnsureFolder(db, folder, folderPath, deadline.Token);
            using var ownerPath = Safe(Path.Combine(folderPath, OwnerFile), canonical: true);
            using var owner = ownerPath.OpenRead(exclusive: true) ?? throw ForeignFolder();
            var expectedOwner = Owner(folder);
            if (owner.Length != expectedOwner.Length) throw ForeignFolder();
            var ownerBytes = new byte[expectedOwner.Length];
            await owner.ReadExactlyAsync(ownerBytes, deadline.Token);
            if (!ownerBytes.AsSpan().SequenceEqual(expectedOwner)) throw ForeignFolder();
            // Keep marker and ancestor handles open: this directory cannot be swapped while copying.
            folder.FolderReady = true;
            await db.SaveChangesAsync();
            var attachments = await db.Attachments.AsNoTracking().Where(a => a.DocumentId == id &&
                a.NetworkDeletion == NetworkDeletionState.None &&
                (verifyCompleted || a.CopiedAt == null || a.CopyError != null))
                .OrderBy(a => a.CopiedAt != null && a.CopyError == null).ThenBy(a => a.CopiedAt != null)
                .ThenBy(a => a.AddedAt).ThenBy(a => a.Id).ToListAsync();
            foreach (var attachment in attachments)
            {
                if (deadline.IsCancellationRequested)
                {
                    folder.LastError ??= Error(new OperationCanceledException());
                    break;
                }
                try { await CopyFile(folder, folderPath, attachment.Id, deadline.Token); }
                catch (Exception ex) when (CopyFailure(ex))
                {
                    var message = Error(ex);
                    var cancelled = ex is OperationCanceledException;
                    // An expired verification budget must not promote healthy old copies ahead of new work next time.
                    await db.Attachments.Where(a => a.Id == attachment.Id && (!cancelled || a.CopiedAt == null || a.CopyError != null))
                        .ExecuteUpdateAsync(u => u.SetProperty(a => a.CopyError, message));
                    folder.LastError ??= message;
                    if (cancelled) break;
                }
            }
        }
        catch (Exception ex) when (CopyFailure(ex))
        {
            folder.FolderReady = false;
            folder.LastError = Error(ex);
        }
        await db.SaveChangesAsync();
        return folder.LastError;
    }

    internal async Task<bool> RevealFile(Guid documentId, Guid fileId, Func<string, Task<bool>> reveal, CancellationToken ct)
    {
        await using var db = source.CreateDbContext();
        var copy = await (from folder in db.RegisteredMailFolders.AsNoTracking()
                          join file in db.Attachments on folder.DocumentId equals file.DocumentId
                           where folder.DocumentId == documentId && folder.FolderReady && folder.MoveYear == null &&
                               folder.ResolvedRoot != null && file.Id == fileId && file.CopiedAt != null &&
                               file.CopyError == null && file.CopyName != null && file.CopyHash != null &&
                               file.NetworkDeletion == NetworkDeletionState.None
                          select new { Folder = folder, file.CopyName, file.CopyHash, file.Size }).SingleOrDefaultAsync(ct);
        if (copy is null) return false;
        try
        {
            var folder = copy.Folder;
            var path = folder.Path;
            var expectedDirectory = Path.Combine(folder.ResolvedRoot!, Path.GetRelativePath(folder.Root, path));
            using var directory = new SaveDestination(path, source.DatabasePath, storageRoot, allowNetwork: true, directoryTarget: true);
            if (!directory.Path.Equals(expectedDirectory, StringComparison.OrdinalIgnoreCase) || !directory.PinExistingDirectory(directory.Path)) return false;
            using var owner = await OpenOwner(directory, folder);
            var name = FileStore.ValidateName(copy.CopyName);
            var expected = Path.Combine(directory.Path, name);
            using var target = Safe(expected, canonical: true);
            if (!target.Path.Equals(expected, StringComparison.OrdinalIgnoreCase)) return false;
            return await target.WithVerifiedExplorerPath(copy.Size, copy.CopyHash!, reveal, ct);
        }
        catch (Exception ex) when (CopyFailure(ex)) { return false; }
    }

    internal async Task DeleteCopies(Guid documentId, Guid? fileId, NetworkCopyDeletion deletion, CancellationToken ct)
    {
        await using var db = source.CreateDbContext();
        var folder = await db.RegisteredMailFolders.SingleOrDefaultAsync(f => f.DocumentId == documentId, ct);
        if (folder?.MoveYear is not null)
            throw new IOException("Сначала завершите перенос общей папки на вкладке «Файлы».");
        var copies = await db.Attachments.Where(a => a.DocumentId == documentId && (!fileId.HasValue || a.Id == fileId) &&
            a.CopyName != null && a.NetworkDeletion != NetworkDeletionState.Confirmed).OrderBy(a => a.Id).ToListAsync(ct);
        if (copies.Count == 0) return;
        if (folder?.ResolvedRoot is null) throw ForeignFolder();
        ct.ThrowIfCancellationRequested();
        var expectedDirectory = Path.Combine(folder.ResolvedRoot, Path.GetRelativePath(folder.Root, folder.Path));
        using var directory = new SaveDestination(folder.Path, source.DatabasePath, storageRoot, allowNetwork: true, directoryTarget: true);
        if (!directory.Path.Equals(expectedDirectory, StringComparison.OrdinalIgnoreCase) || !directory.PinExistingDirectory(directory.Path))
            throw ForeignFolder();
        using var owner = await OpenOwner(directory, folder);
        foreach (var copy in copies)
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.Combine(directory.Path, FileStore.ValidateName(copy.CopyName!));
            using var target = Safe(path, canonical: true);
            if (!target.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) throw ForeignFolder();
            await deletion.Remove(target, copy.NetworkIdentity, copy.CopyHash, copy.Size, async state =>
            {
                copy.NetworkDeletion = state;
                copy.CopiedAt = null;
                copy.CopyError = state == NetworkDeletionState.Confirmed ? "Копия удалена." : "Удаление копии не подтверждено.";
                await db.SaveChangesAsync();
            }, ct);
        }
    }

    private SaveDestination Safe(string path, bool canonical = false) => new(path, source.DatabasePath, storageRoot, allowNetwork: true, canonical: canonical);

    private SaveDestination OpenParentForCopy(string root, int? year = null)
    {
        var target = new SaveDestination(root, source.DatabasePath, storageRoot, allowNetwork: true, directoryTarget: true);
        try
        {
            RejectCategoryParent(Path.GetDirectoryName(target.Path)!);
            if (year is { } number && target.PinExistingDirectory(target.Path))
                target.PinExistingDirectory(Path.Combine(target.Path, number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            return target;
        }
        catch { target.Dispose(); throw; }
    }

    private SaveDestination OpenCopyRoot(RegisteredMailFolder folder, string category)
    {
        if (folder.SiblingSourceRoot is { } parent && Path.Combine(parent, category).Equals(folder.Root, StringComparison.Ordinal))
        {
            // Pin the existing parent before creating a single child; never recreate a missing resource.
            using var target = OpenParentForCopy(folder.Root);
            if (folder.ResolvedRoot is not null && !folder.ResolvedRoot.Equals(target.Path, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Корневая папка теперь указывает на другой диск/ресурс. Восстановите прежнее подключение.");
            EnsureCopyDirectory(target.Path);
            var root = Safe(Path.Combine(target.Path, ".documentjournal-probe"), canonical: true);
            if (target.Path.Equals(Path.GetDirectoryName(root.Path), StringComparison.OrdinalIgnoreCase)) return root;
            root.Dispose();
            throw new IOException("Путь папки раздела изменился. Копирование остановлено.");
        }

        // Existing bindings keep their exact paths and original rules for creating an absent sibling.
        if (category != IncomingFolder && !Directory.Exists(folder.Root)) EnsureSiblingRoot(folder, category);
        return Safe(Path.Combine(folder.Root, ".documentjournal-probe"));
    }

    private static void EnsureCopyDirectory(string path)
    {
        if (Directory.Exists(path) || CreateDirectory(path, IntPtr.Zero)) return;
        var error = Marshal.GetLastWin32Error();
        if (error != 183) throw new IOException("Не удалось создать папку общей копии.", new Win32Exception(error));
    }

    private void EnsureSiblingRoot(RegisteredMailFolder folder, string name)
    {
        // Create only the agreed sibling, with the existing incoming root/ancestors pinned; never recreate a missing share.
        if (folder.SiblingSourceRoot is null || !Path.Combine(Path.GetDirectoryName(SaveDestination.SharedPath(folder.SiblingSourceRoot))!, name).Equals(folder.Root, StringComparison.Ordinal))
            throw new IOException("Не подтверждён исходный корень соседней папки. Копирование остановлено.");
        using var incoming = Safe(Path.Combine(folder.SiblingSourceRoot, ".documentjournal-probe"));
        using var target = DirectoryDestination(folder.Root);
        var canonicalSibling = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(incoming.Path)!)!, name);
        if (!canonicalSibling.Equals(target.Path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Соседняя папка теперь указывает на другой ресурс. Восстановите прежнее подключение.");
        if (folder.ResolvedRoot is not null && !folder.ResolvedRoot.Equals(target.Path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Корневая папка теперь указывает на другой диск/ресурс. Восстановите прежнее подключение.");
        EnsureCopyDirectory(target.Path);
    }

    private static byte[] Owner(RegisteredMailFolder folder)
    {
        var code = folder.OwnerCode ?? folder.NomenclatureCode;
        if (folder.IsTripOrder)
            return Encoding.UTF8.GetBytes(FormattableString.Invariant($"DocumentJournal/trip-order/1\n{folder.Token}\n{folder.DocumentId:D}\n{folder.OwnerYear ?? folder.Year}/{folder.OwnerNumber ?? folder.Number}-л\n"));
        if (folder.IsOrder)
            return Encoding.UTF8.GetBytes(FormattableString.Invariant($"DocumentJournal/order/1\n{folder.Token}\n{folder.DocumentId:D}\n{folder.OwnerYear ?? folder.Year}/{folder.OwnerNumber ?? folder.Number}\n"));
        if (folder.IsMemo)
            return Encoding.UTF8.GetBytes(FormattableString.Invariant($"DocumentJournal/memo/1\n{folder.Token}\n{folder.DocumentId:D}\n{folder.OwnerYear ?? folder.Year}/{folder.OwnerNumber ?? folder.Number}\n"));
        return Encoding.UTF8.GetBytes(code.Length == 0
            ? FormattableString.Invariant($"DocumentJournal/1\n{folder.Token}\n{folder.DocumentId:D}\n{folder.OwnerYear ?? folder.Year}/{folder.OwnerNumber ?? folder.Number}\n")
            : FormattableString.Invariant($"DocumentJournal/outgoing/1\n{folder.Token}\n{folder.DocumentId:D}\n{folder.OwnerYear ?? folder.Year}/{code}/{folder.OwnerNumber ?? folder.Number}\n"));
    }
    private static IOException ForeignFolder() => new("Папка с этим годом/номером уже существует, но её принадлежность этой карточке не подтверждена. Чужая папка и файлы не изменены. Обратитесь к администратору; автоматически объединять папки нельзя.");
    private static bool CopyFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or ApiError or ArgumentException or NotSupportedException or OperationCanceledException;
    private static string Error(Exception ex) => ex is OperationCanceledException ? "Время копирования истекло. Локальные вложения сохранены; повторите копирование." : ex.Message;

    private async Task EnsureFolder(JournalDbContext db, RegisteredMailFolder folder, string folderPath, CancellationToken ct)
    {
        // SharedFolderOperation excludes corrections/moves through publication, even if this folder is absent.
        if (Directory.Exists(folderPath)) return; // Never put a marker into a pre-existing directory.
        // Invalidate acknowledgements BEFORE recreating the directory, including across a crash after publication.
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            folder.FolderReady = false;
            await db.Attachments.Where(a => a.DocumentId == folder.DocumentId).ExecuteUpdateAsync(u => u.SetProperty(a => a.CopiedAt, (DateTimeOffset?)null), ct);
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        }
        ct.ThrowIfCancellationRequested();
        var stage = Path.Combine(Path.GetDirectoryName(folderPath)!, ".documentjournal-" + Guid.NewGuid().ToString("N"));
        if (!CreateDirectory(stage, IntPtr.Zero)) throw new IOException("Не удалось создать отдельную папку копирования.", new Win32Exception(Marshal.GetLastWin32Error()));
        using (var marker = Safe(Path.Combine(stage, OwnerFile), canonical: true))
        {
            await using var output = marker.CreateTemporary();
            var committed = false;
            try
            {
                await output.WriteAsync(Owner(folder), ct); output.Flush(flushToDisk: true); ct.ThrowIfCancellationRequested();
                marker.Validate(); marker.Commit(output.SafeFileHandle, replaceIfExists: false); committed = true;
            }
            finally { if (!committed) SaveDestination.Discard(output.SafeFileHandle); }
        }
        try { Directory.Move(stage, folderPath); } // Atomic no-replace publish of our NEW folder, not a move of user files.
        catch (IOException) when (Directory.Exists(folderPath)) { } // Validate the winner's marker before any file is written.
        // shortcut: interrupted staging folders/parts are retained; reconcile only with a separate approved cleanup plan.
    }

    private async Task CopyFile(RegisteredMailFolder folder, string folderPath, Guid attachmentId, CancellationToken ct)
    {
        await using var db = source.CreateDbContext();
        var attachment = await db.Attachments.AsNoTracking().SingleOrDefaultAsync(a => a.Id == attachmentId);
        if (attachment is null) return; // Explicit deletion won the race; do not recreate its local data.
        await using var input = new FileStream(files.Resolve(attachment.StorageKey), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        if (input.Length != attachment.Size) throw new IOException("Размер локального вложения изменён. Общая копия не перезаписана; проверьте локальное хранилище.");
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, ct));
        if (attachment.CopyHash is not null && attachment.CopyHash != hash) throw new IOException("Контрольная сумма локального вложения изменилась. Копирование остановлено; проверьте локальное хранилище.");
        // shortcut: at most 10000 name collisions per file; raise only for unusually large attachment directories.
        for (var suffix = 0; suffix < 10000; suffix++)
        {
            ct.ThrowIfCancellationRequested();
            var resume = false;
            // Reserve a name in a short transaction; never hold SQLite's writer lock during network I/O.
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                if (!await db.Documents.AnyAsync(d => d.Id == folder.DocumentId && d.IsTripOrder == folder.IsTripOrder && d.IsOrder == folder.IsOrder && d.IsMemo == folder.IsMemo && d.RegistrationYear == folder.Year && d.RegistrationNumber == folder.Number && d.NomenclatureCode == folder.NomenclatureCode, ct))
                    throw new IOException("Регистрация изменилась во время копирования. Прежняя папка не переносится; копирование остановлено.");
                if (!await db.RegisteredMailFolders.AnyAsync(f => f.DocumentId == folder.DocumentId && f.IsTripOrder == folder.IsTripOrder && f.IsOrder == folder.IsOrder && f.IsMemo == folder.IsMemo && f.MoveYear == null && f.Year == folder.Year && f.Number == folder.Number && f.NomenclatureCode == folder.NomenclatureCode && f.Token == folder.Token, ct))
                    throw new IOException("Начат перенос общей папки. Копирование остановлено; повторите его отдельно после завершения переноса.");
                attachment = await db.Attachments.SingleOrDefaultAsync(a => a.Id == attachmentId, ct);
                if (attachment is null) return;
                resume = attachment.CopyName is not null;
                if (attachment.CopyName is null)
                {
                    var used = (await db.Attachments.Where(a => a.DocumentId == folder.DocumentId && a.Id != attachmentId && a.CopyName != null).Select(a => a.CopyName!).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    used.Add(OwnerFile);
                    var number = suffix;
                    string name;
                    do
                    {
                        if (number >= 10000) throw new IOException("Не удалось подобрать свободное имя общей копии (10000 совпадений).");
                        name = CopyName(attachment.FileName, number++);
                    } while (used.Contains(name));
                    attachment.CopyName = name; attachment.CopyHash = hash; attachment.CopiedAt = null;
                    await db.SaveChangesAsync(ct);
                }
                await tx.CommitAsync(ct);
            }
            SaveDestination target;
            try { target = Safe(Path.Combine(folderPath, FileStore.ValidateName(attachment.CopyName)), canonical: true); }
            catch (ApiError)
            {
                // A directory/link at this leaf is also a name collision, never permission to follow or replace it.
                attachment.CopyName = null; attachment.CopiedAt = null; attachment.NetworkIdentity = null;
                await db.SaveChangesAsync(); continue;
            }
            using var targetLease = target;
            var exists = false;
            using (var existing = target.OpenRead())
            {
                if (existing is not null)
                {
                    exists = true;
                    if (resume && existing.Length == attachment.Size && Convert.ToHexString(await SHA256.HashDataAsync(existing, ct)) == hash)
                    {
                        attachment.CopiedAt = DateTimeOffset.UtcNow; attachment.CopyError = null;
                        await db.SaveChangesAsync(ct); return; // Also recovers a publish followed by a crash before the SQLite acknowledgement.
                    }
                }
            }
            if (exists)
            {
                attachment.CopyName = null; attachment.CopiedAt = null; attachment.NetworkIdentity = null;
                await db.SaveChangesAsync(); continue; // Preserve even a changed/partial external file; pick a suffix instead.
            }
            if (attachment.CopiedAt.HasValue)
            {
                attachment.CopiedAt = null; // Observed absence is pending even if the following write times out.
                await db.SaveChangesAsync();
            }
            ct.ThrowIfCancellationRequested();
            await using (var output = target.CreateTemporary(readWrite: true))
            {
                var committed = false;
                try
                {
                    input.Position = 0; await input.CopyToAsync(output, ct); output.Flush(flushToDisk: true); ct.ThrowIfCancellationRequested();
                    attachment.NetworkIdentity = NetworkCopyDeletion.PublicationIdentity(output.SafeFileHandle);
                    await db.SaveChangesAsync(ct);
                    target.Validate(); target.Commit(output.SafeFileHandle, replaceIfExists: false); committed = true;
                }
                finally { if (!committed) SaveDestination.Discard(output.SafeFileHandle); }
            }
            // Read back the published bytes before reporting success. No local blob is removed here.
            using var verify = target.OpenRead() ?? throw new IOException("Общая копия исчезла до проверки.");
            if (verify.Length != attachment.Size || Convert.ToHexString(await SHA256.HashDataAsync(verify, ct)) != hash) throw new IOException("Не удалось подтвердить контрольную сумму общей копии. Локальное вложение сохранено.");
            attachment.CopiedAt = DateTimeOffset.UtcNow; attachment.CopyError = null;
            await db.SaveChangesAsync(ct); return;
        }
        throw new IOException("Не удалось подобрать свободное имя общей копии (10000 совпадений). Файлы не перезаписаны.");
    }

    internal static string CopyName(string original, int suffix)
    {
        FileStore.ValidateName(original);
        if (suffix == 0) return original;
        var extension = Path.GetExtension(original);
        var addition = $" ({suffix})";
        var stem = original[..^extension.Length];
        // Prefer retaining the extension, but even a 254-character extension must leave space for a suffix.
        var extensionLength = Math.Min(extension.Length, 255 - addition.Length - 1);
        var stemLength = Math.Min(stem.Length, 255 - addition.Length - extensionLength);
        if (stemLength > 0 && char.IsHighSurrogate(stem[stemLength - 1])) stemLength--;
        if (extensionLength > 0 && char.IsHighSurrogate(extension[extensionLength - 1])) extensionLength--;
        return FileStore.ValidateName(stem[..stemLength] + addition + extension[..extensionLength].TrimEnd(' ', '.'));
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, IntPtr security);
}
