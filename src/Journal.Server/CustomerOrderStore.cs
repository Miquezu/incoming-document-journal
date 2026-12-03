using System.Linq.Expressions;
using Journal.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Journal.Data;

internal sealed class CustomerOrderStore(IDbContextFactory<JournalDbContext> source)
{
    private const int PageSize = 50;
    private static readonly Expression<Func<Document, CustomerOrderDocumentRow>> MailRow = d => new(
        d.Id, d.IsOutgoing, d.RegistrationNumber, d.RegistrationYear, d.NomenclatureCode, d.RegistrationDate,
        d.IsOutgoing ? d.Recipient : d.Sender, d.Title, d.IsArchived);

    internal async Task<Page<CustomerOrderInfo>> Search(string? text, int page)
    {
        await using var db = source.CreateDbContext();
        var query = db.CustomerOrders.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(text))
        {
            var term = text.Trim().ToLowerInvariant();
            if (term.Length > CustomerOrderWrite.DescriptionLimit) throw new ApiError(400, "Слишком длинный запрос поиска проектов.");
            query = query.Where(o => o.Title.ToLower().Contains(term) || o.Customer.ToLower().Contains(term) ||
                o.Number.ToLower().Contains(term) || o.Description.ToLower().Contains(term) ||
                db.CustomerOrderAttachments.Any(f => f.OrderId == o.Id && f.FileName.ToLower().Contains(term)));
        }
        return await ReadPage(db, query.OrderBy(o => EF.Functions.Collate(o.Title, "UNICODE_NOCASE")).ThenBy(o => o.Id)
            .Select(o => new CustomerOrderInfo(o.Id, o.Version, o.Title, o.Customer, o.Number, o.Description)), page);
    }

    internal async Task<CustomerOrderInfo> Save(Guid? id, int version, CustomerOrderWrite value)
    {
        static string Field(string text, int maximum, string label, bool required = false)
        {
            text = text?.Trim() ?? "";
            if (required && text.Length == 0) throw new ApiError(400, $"Укажите {label.ToLowerInvariant()}.");
            if (!ValidText(text, maximum, required)) throw new ApiError(400, $"{label}: не более {maximum} символов, без нулевых символов.");
            return text;
        }

        var title = Field(value.Title, CustomerOrderWrite.TitleLimit, "Название", required: true);
        var customer = Field(value.Customer, CustomerOrderWrite.CustomerLimit, "Заказчик");
        var number = Field(value.Number, CustomerOrderWrite.NumberLimit, "Номер");
        var description = Field(value.Description, CustomerOrderWrite.DescriptionLimit, "Описание");
        await using var db = source.CreateDbContext();
        var order = id is { } key ? await db.CustomerOrders.FindAsync(key) ?? throw NotFound() : new CustomerOrder();
        if (id is null) db.CustomerOrders.Add(order);
        else
        {
            if (order.Version != version) throw new ApiError(409, "Проект уже изменён. Откройте его заново.");
            order.Version = checked(order.Version + 1);
        }
        order.Title = title; order.Customer = customer; order.Number = number; order.Description = description;
        await db.SaveChangesAsync();
        return order.Info();
    }

    internal async Task<List<CustomerOrderDocumentRow>> Documents(Guid orderId)
    {
        await using var db = source.CreateDbContext();
        return await db.CustomerOrderDocuments.AsNoTracking().Where(x => x.OrderId == orderId).Select(x => x.Document)
            .OrderByDescending(d => d.RegistrationDate).ThenByDescending(d => d.RegistrationNumber).ThenBy(d => d.Id)
            .Select(MailRow).ToListAsync();
    }

    internal async Task<Page<CustomerOrderDocumentRow>> Candidates(Guid orderId, bool outgoing, string? text, int page)
    {
        await using var db = source.CreateDbContext();
        var available = db.Documents.AsNoTracking().Where(d => !db.CustomerOrderDocuments.Any(l => l.OrderId == orderId && l.DocumentId == d.Id));
        var query = DocumentQuery.Build(available, new DocumentFilter { IsOutgoing = outgoing, Text = text, Archive = "all", Page = page });
        return await ReadPage(db, query.Select(MailRow), page);
    }

    internal async Task Link(Guid orderId, Guid documentId)
    {
        await using var db = source.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        if (!await db.CustomerOrders.AnyAsync(o => o.Id == orderId)) throw NotFound();
        var eligible = await db.Documents.Where(d => d.Id == documentId)
            .Select(d => (bool?)(!d.IsMemo && !d.IsOrder && !d.IsTripOrder)).SingleOrDefaultAsync();
        if (eligible is null) throw new ApiError(404, "Документ не найден.");
        if (!eligible.Value) throw new ApiError(400, "К проекту можно привязать только входящий или исходящий документ.");
        if (await db.CustomerOrderDocuments.FindAsync(orderId, documentId) is null)
        {
            db.CustomerOrderDocuments.Add(new CustomerOrderDocument { OrderId = orderId, DocumentId = documentId });
            var attachments = await db.Attachments.Where(a => a.DocumentId == documentId).Select(a => a.Id).ToListAsync();
            await ProjectNetworkCopy.Enqueue(db, orderId, fromDocument: true, attachments);
            await db.SaveChangesAsync();
        }
        await tx.CommitAsync();
    }

    internal async Task Unlink(Guid orderId, Guid documentId)
    {
        await using var db = source.CreateDbContext();
        await db.CustomerOrderDocuments.Where(l => l.OrderId == orderId && l.DocumentId == documentId).ExecuteDeleteAsync();
    }

    internal static async Task<CustomerOrder> CheckDeletion(JournalDbContext db, Guid orderId, int version)
    {
        var order = await db.CustomerOrders.FindAsync(orderId) ?? throw NotFound();
        if (order.Version != version) throw new ApiError(409, "Проект уже изменён. Откройте его заново.");
        return order;
    }

    internal async Task DeleteLocked(Guid orderId, int version, AuditActor actor, bool deleteNetworkCopies)
    {
        await using var db = source.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var order = await CheckDeletion(db, orderId, version);
        var files = await db.CustomerOrderAttachments.Where(f => f.OrderId == orderId).ToListAsync();
        foreach (var file in files)
        {
            if (file.StorageKey != $"{FileStore.ProjectPrefix}{orderId:N}/{file.Id:N}")
                throw new ApiError(409, "Не удалось подтвердить ключ локального файла проекта. Проект сохранён.");
            db.FileDeletions.Add(new FileDeletion
            {
                StorageKey = file.StorageKey, LocalIdentity = file.LocalIdentity, LocalSize = file.Size, LocalHash = file.Hash
            });
        }
        db.CustomerOrderAttachments.RemoveRange(files);
        db.AddAudit(actor, "Удаление проекта", new { Project = order.Info(), DeleteNetworkCopies = deleteNetworkCopies });
        await db.SaveChangesAsync();
        await db.CustomerOrders.Where(o => o.Id == orderId).ExecuteDeleteAsync();
        await tx.CommitAsync();
    }

    private static ApiError NotFound() => new(404, "Проект не найден.");

    internal static bool ValidText(string text, int maximum, bool required = false) =>
        text.Length <= maximum && (!required || text.Length > 0) && !text.Contains('\0') && text == text.Trim();

    private static async Task<Page<T>> ReadPage<T>(JournalDbContext db, IQueryable<T> query, int page)
    {
        if (page < 1) throw new ApiError(400, "Некорректный номер страницы.");
        var offset = ((long)page - 1) * PageSize;
        await db.Database.OpenConnectionAsync();
        // A deferred read shares one snapshot without taking SQLite's writer lock.
        await using var tx = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        await using var enlisted = await db.Database.UseTransactionAsync(tx);
        var total = await query.LongCountAsync();
        var items = offset > int.MaxValue ? [] : await query.Skip((int)offset).Take(PageSize).ToListAsync();
        await tx.CommitAsync();
        return new(items, total, page, PageSize);
    }
}
