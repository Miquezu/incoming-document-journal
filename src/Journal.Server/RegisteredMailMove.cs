using Journal.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Journal.Data;

internal sealed partial class RegisteredMailStore
{
    public Task<string?> Move(Guid id, SharedFolderMove value, AuditActor actor) =>
        SharedFolderOperation.Run(source, id, () => MoveLocked(id, value, actor));

    private async Task<string?> MoveLocked(Guid id, SharedFolderMove value, AuditActor actor)
    {
        // Validate the exact UI paths, not normalized traversal/aliases supplied by a caller.
        var expectedSource = SaveDestination.SharedPath(value.SourceFolder);
        var expectedTarget = SaveDestination.SharedPath(value.TargetFolder);
        await using (var check = source.CreateDbContext())
        {
            var folder = await check.RegisteredMailFolders.AsNoTracking().SingleOrDefaultAsync(f => f.DocumentId == id);
            if (folder is { MoveYear: null })
            {
                try
                {
                    using var root = Safe(Path.Combine(folder.Root, ".documentjournal-probe"));
                    root.CheckMoveFileSystem();
                }
                catch (NotSupportedException ex) { throw new ApiError(400, ex.Message + " План переноса не создавался."); }
                catch (IOException) { } // An offline/unknown root still needs a durable intent and explicit retry below.
            }
        }
        RegisteredMailFolder plan;
        await using (var db = source.CreateDbContext())
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var document = await DocumentStore.Read(db, id);
            DocumentStore.CheckVersion(document, value.Version, allowArchived: true);
            plan = await db.RegisteredMailFolders.SingleOrDefaultAsync(f => f.DocumentId == id)
                ?? throw new ApiError(409, "Общая папка ещё не привязана. Перенос не требуется.");
            SaveDestination.SharedPath(plan.Root);
            if (plan.IsTripOrder != document.IsTripOrder || plan.IsOrder != document.IsOrder || plan.IsMemo != document.IsMemo ||
                (plan.IsTripOrder || plan.IsOrder || plan.IsMemo) && (plan.NomenclatureCode != "" || !string.IsNullOrEmpty(plan.OwnerCode) || !string.IsNullOrEmpty(plan.MoveCode)) ||
                plan.Year is < 1900 or > 9999 || plan.Number <= 0 || plan.OwnerYear is < 1900 or > 9999 || plan.OwnerNumber is <= 0 ||
                plan.MoveYear.HasValue != plan.MoveNumber.HasValue || plan.OwnerYear.HasValue != plan.OwnerNumber.HasValue ||
                !ValidFolderCode(plan.NomenclatureCode) || plan.OwnerCode is not null && !ValidFolderCode(plan.OwnerCode) ||
                plan.MoveCode is not null && !ValidFolderCode(plan.MoveCode))
                throw new ApiError(409, "Повреждены реквизиты привязки общей папки. Перенос запрещён; обратитесь к администратору.");
            var targetYear = plan.MoveYear ?? document.Year;
            var targetNumber = plan.MoveNumber ?? document.Number;
            var targetCode = plan.MoveCode ?? document.NomenclatureCode;
            if (targetYear != document.Year || targetNumber != document.Number || targetCode != document.NomenclatureCode ||
                !plan.Path.Equals(expectedSource, StringComparison.Ordinal) || !plan.PathFor(targetYear, targetNumber, targetCode).Equals(expectedTarget, StringComparison.Ordinal))
                throw new ApiError(409, "Пути или регистрация изменились после показа подтверждения. Откройте карточку заново и подтвердите актуальные пути. Ничего не перемещалось.");
            if (plan.Year == targetYear && plan.Number == targetNumber && plan.NomenclatureCode == targetCode)
                throw new ApiError(409, "Папка уже соответствует регистрации. Обновите карточку; повторный перенос не требуется.");
            if (!plan.MoveYear.HasValue)
            {
                plan.OwnerYear ??= plan.Year; plan.OwnerNumber ??= plan.Number;
                plan.OwnerCode ??= plan.NomenclatureCode;
                plan.MoveYear = targetYear; plan.MoveNumber = targetNumber; plan.MoveCode = targetCode;
                db.AddAudit(actor, "Подтверждение переноса общей папки", new { Source = expectedSource, Target = expectedTarget }, document);
            }
            plan.MoveAttemptAt = DateTimeOffset.UtcNow;
            plan.MoveError = null;
            await db.SaveChangesAsync(); await tx.CommitAsync();
        }

        try
        {
            if (plan.ResolvedRoot is null)
                throw new IOException("Нет подтверждённого канонического корня прежней папки. Даже если она ни разу не создавалась, создание новой папки при переносе не поддерживается: нельзя гарантировать владение новым каталогом без окна подмены. Нужен администратор; план и локальные вложения сохранены.");
            using var root = Safe(Path.Combine(plan.Root, ".documentjournal-probe"));
            root.CheckMoveFileSystem(); // Also check offline-created plans before creating anything on a newly available root.
            var resolved = Path.GetDirectoryName(root.Path)!;
            if (plan.ResolvedRoot is not null && !plan.ResolvedRoot.Equals(resolved, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Корень теперь указывает на другой диск/ресурс. Восстановите прежнее подключение; перенос остановлен.");
            var targetPath = Path.Combine(resolved, plan.MoveYear!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), Registration.Folder(plan.MoveCode ?? "", plan.MoveNumber!.Value, plan.IsTripOrder));
            var targetParent = Path.GetDirectoryName(targetPath)!;
            if (Directory.Exists(targetParent))
            {
                using var target = DirectoryDestination(targetPath);
                using var existing = target.OpenDirectoryForMove();
                if (existing is not null)
                {
                    // A matching marker alone could be a copied directory. Only acknowledge this exact renamed object.
                    if (plan.MoveDirectoryId is null || SaveDestination.DirectoryIdentity(existing) != plan.MoveDirectoryId)
                        throw new IOException("Папка назначения уже занята. В этой попытке ничего не перемещалось, не объединялось и не перезаписывалось. Освободите путь с администратором и повторите перенос.");
                    using var marker = await OpenMoveOwner(target, plan);
                    await CompleteMove(plan, actor, recovered: true);
                    return null;
                }
            }

            var sourcePath = Path.Combine(resolved, plan.Year.ToString(System.Globalization.CultureInfo.InvariantCulture), Registration.Folder(plan.NomenclatureCode, plan.Number, plan.IsTripOrder));
            if (!Directory.Exists(Path.GetDirectoryName(sourcePath))) throw MissingMoveSource();
            using var original = DirectoryDestination(sourcePath);
            using var directory = original.OpenDirectoryForMove()
                ?? throw MissingMoveSource();
            using var owner = await OpenMoveOwner(original, plan);
            var identity = SaveDestination.DirectoryIdentity(directory);
            if (plan.MoveDirectoryId is not null && plan.MoveDirectoryId != identity)
                throw new IOException("Прежний путь занят другим каталогом. Его маркера недостаточно: идентификатор не совпадает с планом. Ничего не перемещалось; восстановите исходный каталог.");
            await CaptureMoveIdentity(plan, identity, resolved);
            Directory.CreateDirectory(targetParent); // Only this numeric year, under the pinned, verified original root.
            using var destination = DirectoryDestination(targetPath);
            destination.Validate();
            owner.Dispose(); // Windows requires closing the child; the DELETE directory lease still excludes app copiers/movers.
            destination.Commit(directory, replaceIfExists: false);
            using var movedOwner = await OpenMoveOwner(destination, plan);
            // Never roll a rename back on a SQLite/SMB acknowledgement error. The durable plan identifies either location.
            await CompleteMove(plan, actor, recovered: false);
            return null;
        }
        catch (Exception ex) when (CopyFailure(ex) || ex is DbUpdateException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            var message = "Перенос не подтверждён. План и локальные вложения сохранены; копирование остановлено. Повторите перенос с теми же путями: после сбоя папка может уже находиться по новому пути. Не переименовывайте её/маркер вручную. " + ex.Message;
            try
            {
                await using var db = source.CreateDbContext();
                var updated = await db.RegisteredMailFolders.Where(f => f.DocumentId == id && f.MoveYear == plan.MoveYear && f.MoveNumber == plan.MoveNumber && f.MoveCode == plan.MoveCode)
                    .ExecuteUpdateAsync(u => u.SetProperty(f => f.MoveError, message));
                if (updated == 0 && await db.RegisteredMailFolders.AnyAsync(f => f.DocumentId == id && f.Token == plan.Token && f.Root == plan.Root &&
                    f.Year == plan.MoveYear && f.Number == plan.MoveNumber && f.NomenclatureCode == (plan.MoveCode ?? "") && f.MoveYear == null))
                    return null; // Another instance already verified and committed this exact transfer.
            }
            catch (Exception statusError) when (statusError is DbUpdateException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
            { System.Diagnostics.Trace.TraceError("Shared folder move remains pending for {0}: {1}; status: {2}", id, ex, statusError); }
            return message;
        }
    }

    private SaveDestination DirectoryDestination(string path) => new(path, source.DatabasePath, storageRoot, allowNetwork: true, canonical: true, directoryTarget: true);
    private static bool ValidFolderCode(string code) => code == "" || Registration.Codes.Contains(code);
    private static IOException MissingMoveSource() => new("Прежняя папка не найдена, а завершённый перенос не подтверждён. Нельзя доказать, что папка никогда не создавалась. Ничего не создано и не удалено. Восстановите прежнюю папку/подключение и повторите перенос; локальные вложения доступны.");

    private static async Task<FileStream> OpenMoveOwner(SaveDestination directory, RegisteredMailFolder plan)
    {
        var marker = directory.OpenChildRead(OwnerFile) ?? throw ForeignFolder();
        try
        {
            var expected = Owner(plan);
            if (marker.Length != expected.Length) throw ForeignFolder();
            var bytes = new byte[expected.Length];
            await marker.ReadExactlyAsync(bytes);
            if (!bytes.AsSpan().SequenceEqual(expected)) throw ForeignFolder();
            return marker;
        }
        catch { marker.Dispose(); throw; }
    }

    private async Task CaptureMoveIdentity(RegisteredMailFolder plan, string identity, string resolved)
    {
        await using var db = source.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var current = await ReadMovePlan(db, plan);
        if (current.MoveDirectoryId is not null && current.MoveDirectoryId != identity)
            throw new IOException("Идентификатор каталога в плане изменился. Обновите карточку и повторите перенос.");
        current.MoveDirectoryId = identity; current.ResolvedRoot = resolved;
        await db.SaveChangesAsync(); await tx.CommitAsync();
        plan.MoveDirectoryId = identity; plan.ResolvedRoot = resolved;
    }

    private static async Task<RegisteredMailFolder> ReadMovePlan(JournalDbContext db, RegisteredMailFolder plan)
    {
        var current = await db.RegisteredMailFolders.SingleOrDefaultAsync(f => f.DocumentId == plan.DocumentId);
        if (current is null || current.Token != plan.Token || current.Year != plan.Year || current.Number != plan.Number ||
            current.MoveYear != plan.MoveYear || current.MoveNumber != plan.MoveNumber || current.Root != plan.Root ||
            current.IsTripOrder != plan.IsTripOrder || current.IsOrder != plan.IsOrder || current.IsMemo != plan.IsMemo || current.NomenclatureCode != plan.NomenclatureCode || current.MoveCode != plan.MoveCode || current.OwnerCode != plan.OwnerCode ||
            current.OwnerYear != plan.OwnerYear || current.OwnerNumber != plan.OwnerNumber ||
            !await db.Documents.AnyAsync(d => d.Id == plan.DocumentId && d.IsTripOrder == plan.IsTripOrder && d.IsOrder == plan.IsOrder && d.IsMemo == plan.IsMemo && d.RegistrationYear == plan.MoveYear && d.RegistrationNumber == plan.MoveNumber && d.NomenclatureCode == (plan.MoveCode ?? "")))
            throw new IOException("План переноса изменился. Обновите карточку; файлы не перезаписывались.");
        return current;
    }

    private async Task CompleteMove(RegisteredMailFolder plan, AuditActor actor, bool recovered)
    {
        await using var db = source.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var current = await ReadMovePlan(db, plan);
        if (current.MoveDirectoryId != plan.MoveDirectoryId)
            throw new IOException("Идентификатор переноса изменился. Обновите карточку и повторите перенос.");
        var before = current.Path;
        current.Year = current.MoveYear!.Value; current.Number = current.MoveNumber!.Value;
        current.NomenclatureCode = current.MoveCode ?? "";
        current.MoveYear = null; current.MoveNumber = null; current.MoveCode = null; current.MoveDirectoryId = null; current.MoveError = null;
        current.FolderReady = true; current.LastError = null;
        await db.SaveChangesAsync();
        var document = await DocumentStore.Read(db, plan.DocumentId);
        db.AddAudit(actor, "Перенос общей папки", new { Source = before, Target = current.Path, DirectoryId = plan.MoveDirectoryId, Recovered = recovered }, document);
        await db.SaveChangesAsync(); await tx.CommitAsync();
    }
}
