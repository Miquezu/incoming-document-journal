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

    public async Task<string> Root(bool outgoing = false, bool memo = false, bool order = false, bool tripOrder = false)
    {
        await using var db = source.CreateDbContext();
        // Settings must still open for correction when a previous version saved an invalid incoming root.
        var root = await db.RegisteredMailSettings.Where(s => s.Id == 1).Select(s => s.Root).SingleOrDefaultAsync() ?? "";
        return tripOrder ? SiblingRoot(root, TripOrder.Folder) : order ? SiblingRoot(root, OrganizationOrder.Folder) : memo ? SiblingRoot(root, Memo.Folder) : outgoing ? SiblingRoot(root, "Исходящая почта") : root;
    }

    private static string SiblingRoot(string incomingRoot, string name)
    {
        incomingRoot = IncomingRoot(incomingRoot);
        if (incomingRoot.Length == 0) return "";
        return Path.Combine(Path.GetDirectoryName(incomingRoot)!, name);
    }

    private static string IncomingRoot(string root)
    {
        root = string.IsNullOrWhiteSpace(root) ? "" : SaveDestination.SharedPath(root);
        if (new[] { "Исходящая почта", Memo.Folder, OrganizationOrder.Folder, TripOrder.Folder }.Contains(Path.GetFileName(root), StringComparer.OrdinalIgnoreCase))
            throw new ApiError(400, "Корень входящих не может быть самой папкой исходящих, записок или приказов. Выберите отдельную папку входящих.");
        return root;
    }

    public async Task SetRoot(string root, AuditActor actor)
    {
        root = IncomingRoot(root);
        await using var db = source.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var setting = await db.RegisteredMailSettings.FindAsync(1);
        var before = setting?.Root ?? "";
        if (setting is null) db.RegisteredMailSettings.Add(setting = new RegisteredMailSetting());
        setting.Root = root;
        db.AddAudit(actor, "Папка зарегистрированной почты", new { Before = before, After = root });
        await db.SaveChangesAsync(); await tx.CommitAsync();
    }

    public async Task Confirm(Guid id, int version, string expectedRoot, AuditActor actor)
    {
        await using var db = source.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var document = await DocumentStore.Read(db, id);
        DocumentStore.CheckVersion(document, version);
        expectedRoot = string.IsNullOrWhiteSpace(expectedRoot) ? "" : SaveDestination.SharedPath(expectedRoot);
        var incomingRoot = IncomingRoot(await db.RegisteredMailSettings.Where(s => s.Id == 1).Select(s => s.Root).SingleOrDefaultAsync() ?? "");
        var root = document.IsTripOrder ? SiblingRoot(incomingRoot, TripOrder.Folder) : document.IsOrder ? SiblingRoot(incomingRoot, OrganizationOrder.Folder) : document.IsMemo ? SiblingRoot(incomingRoot, Memo.Folder) : document.IsOutgoing ? SiblingRoot(incomingRoot, "Исходящая почта") : incomingRoot;
        if (!root.Equals(expectedRoot, StringComparison.Ordinal))
            throw new ApiError(409, "Общая папка изменилась после показа пути. Проверьте новый путь и подтвердите копирование заново. Карточка сохранена локально.");
        if (root.Length == 0) throw new ApiError(400, "Карточка уже сохранена локально. Сначала выберите папку «Зарегистрированная почта» в настройках, затем подтвердите копирование в карточке.");
        var existing = await db.RegisteredMailFolders.SingleOrDefaultAsync(f => f.DocumentId == id);
        if (existing is not null && !existing.Root.Equals(expectedRoot, StringComparison.Ordinal))
            throw new ApiError(409, "Карточка уже привязана к другому корню. Откройте её заново и проверьте путь; копирование по новому подтверждению не выполнялось.");
        if (existing is null)
        {
            var folder = new RegisteredMailFolder { DocumentId = id, Root = expectedRoot, Year = document.Year, Number = document.Number,
                NomenclatureCode = document.NomenclatureCode, IsMemo = document.IsMemo, IsOrder = document.IsOrder, IsTripOrder = document.IsTripOrder,
                SiblingSourceRoot = document.IsOutgoing || document.IsMemo || document.IsOrder || document.IsTripOrder ? incomingRoot : null };
            db.RegisteredMailFolders.Add(folder);
            db.AddAudit(actor, "Подтверждение общей копии", new { Folder = folder.Path }, document);
            await db.SaveChangesAsync();
        }
        await tx.CommitAsync(); // Persist ownership and intent before touching the share.
    }

    public async Task<string?> TryCopy(Guid id, bool verifyCompleted, CancellationToken cancellationToken = default)
    {
        try
        {
            return await SharedFolderOperation.Run(source, id, () => CopyLocked(id, verifyCompleted, cancellationToken));
        }
        catch (Exception ex) when (ex is not ApiError { Status: 404 } &&
            (CopyFailure(ex) || ex is DbUpdateException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException))
        {
            // A failed status write must not turn a successfully committed local upload into a second upload.
            System.Diagnostics.Trace.TraceError("Registered mail copy remains pending for {0}: {1}", id, ex);
            return "Локальные данные сохранены; не удалось завершить или записать состояние общей копии. Обновите карточку и повторите копирование. " + ex.Message;
        }
    }

    private async Task<string?> CopyLocked(Guid id, bool verifyCompleted, CancellationToken cancellationToken)
    {
        await using var db = source.CreateDbContext();
        await DocumentStore.Read(db, id);
        var folder = await db.RegisteredMailFolders.SingleOrDefaultAsync(f => f.DocumentId == id);
        if (folder is null) return null;
        if (folder.MoveYear.HasValue) return "Подтверждённый перенос общей папки не завершён. Копирование не выполнялось; используйте отдельное действие «Повторить перенос папки…» на вкладке «Файлы».";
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
            if ((document.IsOutgoing || document.IsMemo || document.IsOrder || document.IsTripOrder) && !Directory.Exists(folder.Root)) EnsureSiblingRoot(folder);
            using var root = Safe(Path.Combine(folder.Root, ".documentjournal-probe")); // Root must already exist; never create a missing/mistyped share.
            var resolvedRoot = Path.GetDirectoryName(root.Path)!;
            if (folder.ResolvedRoot is not null && !folder.ResolvedRoot.Equals(resolvedRoot, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Корневая папка теперь указывает на другой диск/ресурс. Копирование остановлено; восстановите прежнее подключение. Автоматического переноса нет.");
            folder.ResolvedRoot = resolvedRoot;
            // Persist before creating copy folders; null rules out a previously published source, even after a crash.
            await db.SaveChangesAsync();
            var yearPath = Path.Combine(resolvedRoot, folder.Year.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Directory.CreateDirectory(yearPath);
            using var year = Safe(Path.Combine(yearPath, ".documentjournal-probe"), canonical: true);
            var folderPath = Path.Combine(Path.GetDirectoryName(year.Path)!, Registration.Folder(folder.NomenclatureCode, folder.Number, folder.IsTripOrder));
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

    private SaveDestination Safe(string path, bool canonical = false) => new(path, source.DatabasePath, storageRoot, allowNetwork: true, canonical: canonical);

    private void EnsureSiblingRoot(RegisteredMailFolder folder)
    {
        // Create only the agreed sibling, with the existing incoming root/ancestors pinned; never recreate a missing share.
        var name = folder.IsTripOrder ? TripOrder.Folder : folder.IsOrder ? OrganizationOrder.Folder : folder.IsMemo ? Memo.Folder : "Исходящая почта";
        if (folder.SiblingSourceRoot is null || !SiblingRoot(folder.SiblingSourceRoot, name).Equals(folder.Root, StringComparison.Ordinal))
            throw new IOException("Не подтверждён исходный корень соседней папки. Копирование остановлено.");
        using var incoming = Safe(Path.Combine(folder.SiblingSourceRoot, ".documentjournal-probe"));
        using var target = DirectoryDestination(folder.Root);
        var canonicalSibling = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(incoming.Path)!)!, name);
        if (!canonicalSibling.Equals(target.Path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Соседняя папка теперь указывает на другой ресурс. Восстановите прежнее подключение.");
        if (folder.ResolvedRoot is not null && !folder.ResolvedRoot.Equals(target.Path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Корневая папка теперь указывает на другой диск/ресурс. Восстановите прежнее подключение.");
        Directory.CreateDirectory(target.Path);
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
                attachment.CopyName = null; attachment.CopiedAt = null;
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
                attachment.CopyName = null; attachment.CopiedAt = null;
                await db.SaveChangesAsync(); continue; // Preserve even a changed/partial external file; pick a suffix instead.
            }
            if (attachment.CopiedAt.HasValue)
            {
                attachment.CopiedAt = null; // Observed absence is pending even if the following write times out.
                await db.SaveChangesAsync();
            }
            ct.ThrowIfCancellationRequested();
            await using (var output = target.CreateTemporary())
            {
                var committed = false;
                try
                {
                    input.Position = 0; await input.CopyToAsync(output, ct); output.Flush(flushToDisk: true); ct.ThrowIfCancellationRequested();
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
