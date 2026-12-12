using System.Text;
using Journal.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Journal.Data;

public sealed class DocumentStore(Db source)
{
    internal const string NumberUnavailable = "Этот номер за указанный год уже использован или зарезервирован. Повторная выдача запрещена, даже после исправления или удаления карточки. Введённый номер не заменён: выберите другой или запросите следующее предложение.";

    internal static JournalKind KindOf(bool outgoing, bool memo, bool order, bool tripOrder) =>
        (outgoing, memo, order, tripOrder) switch
        {
            (false, false, false, false) => JournalKind.Incoming,
            (true, false, false, false) => JournalKind.Outgoing,
            (false, true, false, false) => JournalKind.Memo,
            (false, false, true, false) => JournalKind.Order,
            (false, false, false, true) => JournalKind.TripOrder,
            _ => throw new InvalidDataException("У документа несколько разделов журнала.")
        };

    private static async Task<long> NextNumber(JournalDbContext db, int year, JournalKind kind)
    {
        var last = kind switch
        {
            JournalKind.TripOrder => (await db.TripOrderAnnualCounters.FindAsync(year))?.LastNumber,
            JournalKind.Order => (await db.OrderAnnualCounters.FindAsync(year))?.LastNumber,
            JournalKind.Memo => (await db.MemoAnnualCounters.FindAsync(year))?.LastNumber,
            JournalKind.Outgoing => (await db.OutgoingAnnualCounters.FindAsync(year))?.LastNumber,
            JournalKind.Incoming => (await db.AnnualCounters.FindAsync(year))?.LastNumber,
            _ => throw new ApiError(400, "Неизвестный раздел журнала.")
        } ?? 0;
        if (last == long.MaxValue) throw new ApiError(409, "Автоматические номера за этот год исчерпаны. Можно указать ранее не выданный положительный номер вручную.");
        return last + 1;
    }

    public async Task<long> NextRegistrationNumber(int year, JournalKind kind = JournalKind.Incoming)
    {
        if (year is < 1900 or > 9999)
            throw new ApiError(400, "Некорректный год или раздел регистрации.");
        await using var db = source.CreateDbContext();
        // A suggestion is only a read: opening/changing/closing a draft must not consume a number.
        return await NextNumber(db, year, kind);
    }

    private static Task<bool> NumberUsed(JournalDbContext db, int year, long number, JournalKind kind) => kind switch
    {
        JournalKind.TripOrder => db.TripOrderRegistrationReservations.AnyAsync(r => r.Year == year && r.Number == number),
        JournalKind.Order => db.OrderRegistrationReservations.AnyAsync(r => r.Year == year && r.Number == number),
        JournalKind.Memo => db.MemoRegistrationReservations.AnyAsync(r => r.Year == year && r.Number == number),
        JournalKind.Outgoing => db.OutgoingRegistrationReservations.AnyAsync(r => r.Year == year && r.Number == number),
        JournalKind.Incoming => IncomingNumberUsed(db, year, number),
        _ => throw new ApiError(400, "Неизвестный раздел журнала.")
    };

    private static async Task<bool> IncomingNumberUsed(JournalDbContext db, int year, long number) =>
        await db.AnnualCounters.AnyAsync(c => c.Year == year && c.ReservedThrough >= number) ||
        await db.RegistrationReservations.AnyAsync(r => r.Year == year && r.Number == number);

    public async Task<Page<DocumentRow>> Search(DocumentFilter filter, bool all = false)
    {
        if (filter.IsTripOrder) return await SearchTrips(filter, all);
        await using var db = source.CreateDbContext();
        var q = DocumentQuery.Build(db.Documents.AsNoTracking().Include(d => d.Author).Include(d => d.TransferredToEmployee).Include(d => d.DeveloperEmployee), filter);
        await using var tx = db.ReadSnapshot();
        var count = await q.LongCountAsync();
        if (all && count > 10000) throw new ApiError(422, "Для экспорта/печати выберите не более 10000 документов. Уточните фильтр.");
        long chars = 0;
        var documents = new List<Document>();
        var offset = ((long)filter.Page - 1) * filter.PageSize;
        // EF Skip takes int; a page beyond that range is empty, not an overflowing offset.
        if (!all && offset > int.MaxValue) return new Page<DocumentRow>([], count, filter.Page, filter.PageSize);
        await foreach (var document in q.Skip(all ? 0 : (int)offset).Take(all ? 10000 : filter.PageSize).AsAsyncEnumerable())
        {
            chars += document.Content.Length + document.Title.Length + document.Sender.Length + document.Recipient.Length + document.Executor.Length +
                document.PaymentRecipient.Length + document.TransferredTo.Length + (document.Author?.FullName.Length ?? 0) + (document.TransferredToEmployee?.FullName.Length ?? 0) +
                document.Developer.Length + (document.DeveloperEmployee?.FullName.Length ?? 0);
            if (all && chars > 10_000_000) throw new ApiError(422, "Слишком большой журнал для экспорта/печати. Уточните фильтр (лимит 10 млн символов).");
            documents.Add(document);
        }
        var ids = documents.Select(d => d.Id).ToArray();
        var copyStates = await ReadSharedCopyStates(db, ids);
        var employees = new Dictionary<Guid, StringBuilder>();
        var employeeNames = new Dictionary<Guid, StringBuilder>();
        await foreach (var assignment in db.DocumentEmployees.AsNoTracking().Where(a => ids.Contains(a.DocumentId))
            .OrderBy(a => a.Employee.FullName).ThenBy(a => a.EmployeeId)
            .Select(a => new { a.DocumentId, a.Employee.FullName, a.TransferDate }).AsAsyncEnumerable())
        {
            if (!employees.TryGetValue(assignment.DocumentId, out var text)) employees[assignment.DocumentId] = text = new StringBuilder();
            if (!employeeNames.TryGetValue(assignment.DocumentId, out var names)) employeeNames[assignment.DocumentId] = names = new StringBuilder();
            var entry = assignment.FullName + (assignment.TransferDate.HasValue ? " — " + assignment.TransferDate.Value.ToString("dd.MM.yyyy") : "");
            chars += entry.Length + (text.Length > 0 ? 2 : 0);
            if (all && chars > 10_000_000) throw new ApiError(422, "Слишком большой журнал для экспорта/печати. Уточните фильтр (лимит 10 млн символов).");
            if (text.Length > 0) text.Append("; ");
            text.Append(entry);
            if (names.Length > 0) names.Append("; ");
            names.Append(assignment.FullName);
        }
        var rows = documents.Select(d => new DocumentRow(d.Id, d.RegistrationNumber, d.RegistrationYear, d.RegistrationDate,
            d.IncomingDate, d.IncomingNumber, d.Sender, d.Title, d.Content, employees.GetValueOrDefault(d.Id)?.ToString() ?? "", d.IsArchived, d.Version)
            { SharedCopyState = copyStates[d.Id].State, AttachmentCount = copyStates[d.Id].Files,
                Kind = filter.Kind, Developer = d.DeveloperEmployee?.FullName ?? d.Developer,
                EmployeeNames = employeeNames.GetValueOrDefault(d.Id)?.ToString() ?? "",
                NomenclatureCode = d.NomenclatureCode, Recipient = d.Recipient, Executor = d.Executor,
                MemoType = d.MemoType, Author = d.Author?.FullName ?? "",
                TransferredTo = d.TransferredToEmployee?.FullName ?? d.TransferredTo, PaymentRecipient = d.PaymentRecipient, AmountKopecks = d.AmountKopecks }).ToList();
        await tx.CommitAsync();
        return new Page<DocumentRow>(rows, count, all ? 1 : filter.Page, all ? rows.Count : filter.PageSize);
    }

    private async Task<Page<DocumentRow>> SearchTrips(DocumentFilter filter, bool all)
    {
        await using var db = source.CreateDbContext();
        var q = DocumentQuery.TripRows(db.Documents.AsNoTracking(), filter);
        await using var tx = db.ReadSnapshot();
        var count = await q.LongCountAsync();
        if (all && count > 10000) throw new ApiError(422, "Для экспорта/печати выберите не более 10000 строк поездок. Уточните фильтр.");
        var offset = ((long)filter.Page - 1) * filter.PageSize;
        if (!all && offset > int.MaxValue) return new Page<DocumentRow>([], count, filter.Page, filter.PageSize);
        var rows = new List<DocumentRow>();
        long chars = 0;
        await foreach (var row in q.Skip(all ? 0 : (int)offset).Take(all ? 10000 : filter.PageSize)
            .Select(r => new DocumentRow(r.Document.Id, r.Document.RegistrationNumber, r.Document.RegistrationYear, r.Document.RegistrationDate,
                null, "", "", r.Document.Title, "", "", r.Document.IsArchived, r.Document.Version)
            {
                Kind = JournalKind.TripOrder,
                TripEmployee = r.Trip == null ? "" : r.Trip.EmployeeId.HasValue ? r.Trip.Employee!.FullName : r.Trip.FullName,
                TripFrom = r.Trip == null ? null : r.Trip.From, TripTo = r.Trip == null ? null : r.Trip.To,
                TripCity = r.Trip == null ? "" : r.Trip.City, TripOrganization = r.Trip == null ? "" : r.Trip.Organization
            }).AsAsyncEnumerable())
        {
            chars += row.Title.Length + row.TripEmployee.Length + row.TripCity.Length + row.TripOrganization.Length;
            if (all && chars > 10_000_000) throw new ApiError(422, "Слишком большой журнал для экспорта/печати. Уточните фильтр (лимит 10 млн символов).");
            rows.Add(row);
        }
        var copyStates = await ReadSharedCopyStates(db, rows.Select(r => r.Id).Distinct().ToArray());
        for (var i = 0; i < rows.Count; i++)
        {
            var (state, files) = copyStates[rows[i].Id];
            rows[i] = rows[i] with { SharedCopyState = state, AttachmentCount = files };
        }
        await tx.CommitAsync();
        return new Page<DocumentRow>(rows, count, all ? 1 : filter.Page, all ? rows.Count : filter.PageSize);
    }

    private static Task<Dictionary<Guid, (string State, int Files)>> ReadSharedCopyStates(JournalDbContext db, Guid[] ids) =>
        DocumentQuery.CopyStates(db.Documents.AsNoTracking().Where(d => ids.Contains(d.Id)))
            .Select(s => new { s.Document.Id, s.State, Files = s.Document.Attachments.Count })
            .ToDictionaryAsync(s => s.Id, s => (s.State, s.Files));

    internal static async Task<DocumentDetail> Read(JournalDbContext db, Guid id)
    {
        var d = await db.Documents.AsNoTracking().Include(d => d.Assignments).Include(d => d.Trips)
            .Include(d => d.Attachments).Include(d => d.CopyFolder).AsSplitQuery().SingleOrDefaultAsync(d => d.Id == id)
            ?? throw new ApiError(404, "Документ не найден.");
        return new DocumentDetail
        {
            Id = d.Id, Number = d.RegistrationNumber, Year = d.RegistrationYear, RegistrationDate = d.RegistrationDate,
            Kind = KindOf(d.IsOutgoing, d.IsMemo, d.IsOrder, d.IsTripOrder),
            Trips = d.Trips.OrderBy(t => t.Position).Select(t => new BusinessTrip(t.EmployeeId, t.FullName, t.From, t.To, t.City, t.Organization)).ToList(),
            DeveloperId = d.DeveloperId, Developer = d.Developer,
            MemoType = d.MemoType, AuthorId = d.AuthorId, TransferredToId = d.TransferredToId,
            TransferredTo = d.TransferredTo, PaymentRecipient = d.PaymentRecipient, AmountKopecks = d.AmountKopecks,
            NomenclatureCode = d.NomenclatureCode, Recipient = d.Recipient, Executor = d.Executor,
            IncomingDate = d.IncomingDate, IncomingNumber = d.IncomingNumber, Sender = d.Sender, Title = d.Title, Content = d.Content,
            IsArchived = d.IsArchived, Version = d.Version, CreatedAt = d.CreatedAt,
            Employees = d.Assignments.OrderBy(a => a.EmployeeId).Select(a => new Assignment(a.EmployeeId, a.TransferDate)).ToList(),
            Attachments = d.Attachments.OrderBy(a => a.AddedAt).ThenBy(a => a.Id).Select(a => new AttachmentInfo(a.Id, a.FileName, a.Size, a.AddedAt)
            {
                CopyName = a.CopyName, CopyError = a.CopyError,
                CopyStatus = a.NetworkDeletion switch
                {
                    NetworkDeletionState.Pending => "Удаление копии не подтверждено",
                    NetworkDeletionState.Confirmed => "Сетевая копия удалена",
                    _ => a.CopyError is not null ? "Ошибка — повторите копирование" : a.CopiedAt.HasValue ? "Скопировано" : d.CopyFolder is not null ? "Ожидает копирования" : "Только локально"
                }
            }).ToList(),
            SharedCopy = d.CopyFolder is { } folder ? new SharedCopyInfo(folder.Path, folder.FolderReady,
                d.Attachments.Count(a => a.NetworkDeletion == NetworkDeletionState.None && a.CopiedAt.HasValue && a.CopyError is null), d.Attachments.Count,
                folder.LastError, folder.LastAttemptAt)
                {
                    Deletions = d.Attachments.Count(a => a.NetworkDeletion != NetworkDeletionState.None),
                    RegistrationMismatch = folder.IsTripOrder != d.IsTripOrder || folder.IsOrder != d.IsOrder || folder.IsMemo != d.IsMemo || folder.Year != d.RegistrationYear || folder.Number != d.RegistrationNumber || folder.NomenclatureCode != d.NomenclatureCode,
                    MoveTargetFolder = folder.PathFor(folder.MoveYear ?? d.RegistrationYear, folder.MoveNumber ?? d.RegistrationNumber, folder.MoveCode ?? d.NomenclatureCode),
                    MovePending = folder.MoveYear.HasValue, MoveAttemptAt = folder.MoveAttemptAt,
                    MoveError = folder.MoveError
                } : null
        };
    }

    public async Task<DocumentDetail> Get(Guid id)
    {
        await using var db = source.CreateDbContext();
        await using var tx = db.ReadSnapshot();
        var result = await Read(db, id);
        await tx.CommitAsync();
        return result;
    }

    internal static void CheckVersion(DocumentDetail document, int version, bool allowArchived = false)
    {
        if (document.Version != version) throw new ApiError(409, "Документ уже изменён другим пользователем. Откройте его заново.");
        if (document.IsArchived && !allowArchived) throw new ApiError(409, "Сначала восстановите документ из архива.");
    }

    private static async Task Links(JournalDbContext db, Guid id, DocumentWrite value, DocumentDetail? old)
    {
        if (value.IsMemo || value.IsOrder)
        {
            // Disabled employees may remain only in the same existing role, as with legacy assignments.
            foreach (var (employeeId, previous) in new[] { (value.AuthorId, old?.AuthorId), (value.TransferredToId, old?.TransferredToId), (value.DeveloperId, old?.DeveloperId) })
                if (employeeId.HasValue && !await db.Employees.AnyAsync(e => e.Id == employeeId && (e.IsActive || e.Id == previous)))
                    throw new ApiError(400, "Сотрудник не существует или отключён. Ранее выбранного отключённого сотрудника можно сохранить.");
        }
        var employeeIds = value.Employees.Select(e => e.EmployeeId).ToArray();
        var existing = old?.Employees.Select(e => e.EmployeeId).ToArray() ?? [];
        var validEmployees = await db.Employees.CountAsync(e => employeeIds.Contains(e.Id) && (e.IsActive || existing.Contains(e.Id)));
        if (validEmployees != employeeIds.Length) throw new ApiError(400, "Некоторые сотрудники не существуют или отключены.");
        await db.DocumentEmployees.Where(a => a.DocumentId == id).ExecuteDeleteAsync();
        db.DocumentEmployees.AddRange(value.Employees.Select(a => new DocumentEmployee { DocumentId = id, EmployeeId = a.EmployeeId, TransferDate = a.TransferDate }));
        var tripIds = value.Trips.Where(t => t.EmployeeId.HasValue).Select(t => t.EmployeeId!.Value).Distinct().ToArray();
        var previousTripIds = old?.Trips.Where(t => t.EmployeeId.HasValue).Select(t => t.EmployeeId!.Value).ToArray() ?? [];
        var people = await db.Employees.Where(e => tripIds.Contains(e.Id) && (e.IsActive || previousTripIds.Contains(e.Id)))
            .ToDictionaryAsync(e => e.Id, e => e.FullName);
        if (people.Count != tripIds.Length) throw new ApiError(400, "Некоторые командируемые не существуют или отключены.");
        var names = value.Trips.Select(t => t.EmployeeId.HasValue ? people[t.EmployeeId.Value] : t.FullName)
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(TripOrder.PersonKey).ToArray();
        if (names.Distinct().Count() != names.Length) throw new ApiError(400, "Один человек не может повторяться в приказе (включая сотрудника и свободное ФИО).");
        await db.DocumentTrips.Where(t => t.DocumentId == id).ExecuteDeleteAsync();
        db.DocumentTrips.AddRange(value.Trips.Select((t, position) => new DocumentTrip { DocumentId = id, Position = position,
            EmployeeId = t.EmployeeId, FullName = TripOrder.PersonName(t.FullName), From = t.From, To = t.To, City = t.City.Trim(), Organization = t.Organization.Trim() }));
    }

    public async Task<DocumentDetail> Save(Guid? id, DocumentWrite value, AuditActor actor)
    {
        if (Rules.Validate(value) is { } error) throw new ApiError(400, error);
        await using var db = source.CreateDbContext();
        // SQLite starts BEGIN IMMEDIATE: serialize writers before reading counters/versions, not after.
        await using var tx = await db.Database.BeginTransactionAsync();
        DocumentDetail? before = null;
        var docId = id ?? Guid.NewGuid();
        if (id.HasValue)
        {
            before = await Read(db, docId);
            CheckVersion(before, value.Version);
            if (value.Kind != before.Kind)
                throw new ApiError(400, "Раздел зарегистрированного документа изменять нельзя.");
            if (Rules.Validate(value, before.Year) is { } yearError) throw new ApiError(400, yearError);
            if (value.RegistrationDate != before.RegistrationDate || value.NomenclatureCode != before.NomenclatureCode ||
                value.RegistrationNumber.HasValue && value.RegistrationNumber != before.Number)
                throw new ApiError(400, "Для изменения даты регистрации, номера или кода используйте отдельное действие «Исправить регистрацию» с указанием причины.");
        }
        Document document;
        if (id is null)
        {
            var number = value.RegistrationNumber ?? await NextNumber(db, value.RegistrationDate.Year, value.Kind);
            if (await NumberUsed(db, value.RegistrationDate.Year, number, value.Kind))
                throw new ApiError(409, NumberUnavailable);
            // SQLite triggers reserve the identity and raise the counter in the same transaction.
            document = new Document { Id = docId, IsOutgoing = value.IsOutgoing, IsMemo = value.IsMemo, IsOrder = value.IsOrder, IsTripOrder = value.IsTripOrder, NomenclatureCode = value.NomenclatureCode,
                RegistrationYear = value.RegistrationDate.Year, RegistrationNumber = number };
            db.Documents.Add(document);
        }
        else
        {
            document = await db.Documents.SingleAsync(d => d.Id == docId);
            document.Version++;
            document.UpdatedAt = DateTimeOffset.UtcNow;
        }
        document.RegistrationDate = value.RegistrationDate;
        document.IncomingDate = value.IncomingDate;
        document.IncomingNumber = value.IncomingNumber?.Trim() ?? "";
        document.Sender = value.Sender?.Trim() ?? "";
        document.Title = value.Title?.Trim() ?? "";
        document.Content = value.Content ?? "";
        document.Recipient = value.Recipient?.Trim() ?? "";
        document.Executor = value.Executor?.Trim() ?? "";
        document.DeveloperId = value.DeveloperId; document.Developer = value.Developer?.Trim() ?? "";
        document.MemoType = value.MemoType; document.AuthorId = value.AuthorId;
        document.TransferredToId = value.TransferredToId; document.TransferredTo = value.TransferredTo?.Trim() ?? "";
        document.PaymentRecipient = value.PaymentRecipient?.Trim() ?? ""; document.AmountKopecks = value.AmountKopecks;
        await Links(db, docId, value, before);
        await db.SaveChangesAsync();
        var after = await Read(db, docId);
        db.AddAudit(actor, id is null ? "Создание документа" : "Изменение документа", new { Before = before, After = after }, after);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return after;
    }

    public Task<DocumentDetail> CorrectRegistration(Guid id, RegistrationCorrection value, AuditActor actor)
    {
        if (Rules.Validate(value) is { } error) throw new ApiError(400, error);
        return SharedFolderOperation.Run(source, id, () => CorrectRegistrationLocked(id, value, actor));
    }

    private async Task<DocumentDetail> CorrectRegistrationLocked(Guid id, RegistrationCorrection value, AuditActor actor)
    {
        await using var db = source.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var before = await Read(db, id);
        CheckVersion(before, value.Version);
        if (before.SharedCopy?.MovePending == true)
            throw new ApiError(409, "Сначала завершите подтверждённый перенос общей папки на вкладке «Файлы». Новое исправление регистрации пока запрещено.");
        var now = DateTimeOffset.UtcNow;
        if (!Rules.CanCorrectRegistration(before.CreatedAt, now))
            throw new ApiError(409, "Срок исправления истёк: доступны семь календарных дат по местному времени, день создания — первый. Изменение даты регистрации срок не продлевает.");
        if (!before.IsOutgoing && value.NomenclatureCode is not null)
            throw new ApiError(400, "Код номенклатуры есть только у исходящих документов.");
        var code = value.NomenclatureCode ?? before.NomenclatureCode;
        var sequenceChanged = before.Year != value.Year || before.Number != value.Number;
        var identityChanged = sequenceChanged || before.NomenclatureCode != code;
        if (!identityChanged && before.RegistrationDate == value.RegistrationDate)
            throw new ApiError(400, "Регистрационные реквизиты не изменены.");
        if (identityChanged && before.SharedCopy is not null && !value.KeepExistingFolder)
            throw new ApiError(409, "Карточка привязана к общей папке. Подтвердите сохранение прежней папки с остановкой копирования. Перенос затем подтверждается отдельно на вкладке «Файлы».");
        if (sequenceChanged && await NumberUsed(db, value.Year, value.Number, before.Kind))
            throw new ApiError(409, NumberUnavailable);
        var document = await db.Documents.SingleAsync(d => d.Id == id);
        document.RegistrationDate = value.RegistrationDate;
        document.RegistrationYear = value.Year;
        document.RegistrationNumber = value.Number;
        document.NomenclatureCode = code;
        document.Version++;
        document.UpdatedAt = now;
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        connection.CreateFunction("registration_correction_allowed", () => true);
        try { await db.SaveChangesAsync(); }
        finally { connection.CreateFunction("registration_correction_allowed", () => false); }
        var after = await Read(db, id);
        db.AddAudit(actor, "Исправление регистрации", new { Before = before, After = after, Reason = value.Reason.Trim(), value.KeepExistingFolder }, after);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return after;
    }

    public async Task Archive(Guid id, int version, bool archive, AuditActor actor)
    {
        await using var db = source.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var before = await Read(db, id);
        CheckVersion(before, version, true);
        if (before.IsArchived == archive) throw new ApiError(409, "Состояние документа уже изменено.");
        var document = await db.Documents.SingleAsync(d => d.Id == id);
        document.IsArchived = archive;
        document.Version++;
        document.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        var after = await Read(db, id);
        db.AddAudit(actor, archive ? "Архивация" : "Восстановление", new { Before = before, After = after }, after);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public Task Delete(Guid id, int version, AuditActor actor) =>
        SharedFolderOperation.Run(source, id, () => DeleteLocked(id, version, actor));

    internal static async Task<DocumentDetail> CheckDeletion(JournalDbContext db, Guid id, int version)
    {
        var before = await Read(db, id);
        CheckVersion(before, version, true);
        if (!before.IsArchived) throw new ApiError(409, "Для окончательного удаления сначала отправьте документ в архив.");
        if (before.SharedCopy?.MovePending == true)
            throw new ApiError(409, "Сначала завершите перенос общей папки на вкладке «Файлы»: удаление карточки потеряло бы план восстановления.");
        return before;
    }

    internal async Task DeleteLocked(Guid id, int version, AuditActor actor, bool deleteNetworkCopies = false)
    {
        await using var db = source.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var before = await CheckDeletion(db, id, version);
        db.AddAudit(actor, "Окончательное удаление", new { Before = before, DeleteNetworkCopies = deleteNetworkCopies }, before);
        var keys = await db.Attachments.Where(a => a.DocumentId == id).Select(a => a.StorageKey).ToListAsync();
        db.FileDeletions.AddRange(keys.Select(key => new FileDeletion { StorageKey = key }));
        await db.Documents.Where(d => d.Id == id).ExecuteDeleteAsync();
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public async Task<List<EmployeeInfo>> Employees()
    {
        await using var db = source.CreateDbContext();
        return await db.Employees.AsNoTracking().OrderBy(e => e.FullName).ThenBy(e => e.Id).Select(e => new EmployeeInfo(e.Id, e.FullName, e.IsActive)).ToListAsync();
    }

    public async Task SaveEmployee(Guid id, EmployeeWrite value, bool creating, AuditActor actor)
    {
        if (string.IsNullOrWhiteSpace(value.FullName) || value.FullName.Length > 200 || value.FullName.Any(char.IsControl)) throw new ApiError(400, "Укажите ФИО сотрудника (до 200 символов, без управляющих символов).");
        await using var db = source.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var employee = creating ? new Employee { Id = id } : await db.Employees.FindAsync(id) ?? throw new ApiError(404, "Сотрудник не найден.");
        var before = creating ? null : employee.Info();
        if (creating) db.Employees.Add(employee);
        var personKey = TripOrder.PersonKey(value.FullName);
        if (!creating && personKey != TripOrder.PersonKey(employee.FullName))
            await foreach (var trip in db.DocumentTrips.Where(t => t.EmployeeId != id && t.Document.Trips.Any(other => other.EmployeeId == id))
                .Select(t => new { Name = t.EmployeeId.HasValue ? t.Employee!.FullName : t.FullName, t.Document.RegistrationYear, t.Document.RegistrationNumber }).AsAsyncEnumerable())
                if (TripOrder.PersonKey(trip.Name) == personKey)
                    throw new ApiError(409, $"Переименование создаст повтор командируемого в приказе № {Registration.Display("", trip.RegistrationNumber, true)} за {trip.RegistrationYear} год. Исправьте строки приказа или укажите другое ФИО.");
        employee.FullName = value.FullName.Trim();
        employee.IsActive = value.IsActive;
        db.AddAudit(actor, creating ? "Создание сотрудника" : "Изменение сотрудника", new { Before = before, After = employee.Info() });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public async Task<Page<AuditRow>> History(AuditFilter f)
    {
        if (f.Page < 1 || f.PageSize is < 1 or > 200 || f.From > f.To || f.Text?.Length > 500 || f.Text?.Contains('\0') == true)
            throw new ApiError(400, "Некорректный фильтр истории.");
        await using var db = source.CreateDbContext();
        var q = db.Audit.AsNoTracking().AsQueryable();
        if (f.DocumentId.HasValue) q = q.Where(a => a.DocumentId == f.DocumentId);
        if (f.From.HasValue)
        {
            var from = new DateTimeOffset(f.From.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            q = q.Where(a => a.At >= from);
        }
        if (f.To.HasValue)
        {
            var to = new DateTimeOffset(f.To.Value.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc));
            q = q.Where(a => a.At <= to);
        }
        if (!string.IsNullOrWhiteSpace(f.Text))
        {
            var text = f.Text.Trim().ToLowerInvariant();
            q = q.Where(a => (a.Actor + " " + a.Action + " " + a.RegistrationYear + " " + a.RegistrationNumber + " " + a.DocumentId + " " + a.Data).ToLower().Contains(text));
        }
        await using var tx = db.ReadSnapshot();
        var total = await q.LongCountAsync();
        var offset = ((long)f.Page - 1) * f.PageSize;
        var rows = offset > int.MaxValue ? [] : await q.OrderByDescending(a => a.Id).Skip((int)offset).Take(f.PageSize)
            .Select(a => new AuditRow(a.Id, a.DocumentId, a.RegistrationYear, a.RegistrationNumber, a.At, a.Actor, a.Action, a.Data)
                { Kind = KindOf(a.IsOutgoing, a.IsMemo, a.IsOrder, a.IsTripOrder), NomenclatureCode = a.NomenclatureCode }).ToListAsync();
        await tx.CommitAsync();
        return new Page<AuditRow>(rows, total, f.Page, f.PageSize);
    }
}
