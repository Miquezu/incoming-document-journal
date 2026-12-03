using System.Data.Common;
using Journal.Contracts;
using Journal.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class CustomerOrderTests(SqliteFixture f)
{
    private const string PreviousMigration = "20261116104243_TripOrders";

    private (Db Source, IConfiguration Config, string Root) NewData()
    {
        var root = Path.Combine(f.RunRoot, "customer-orders_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["ConnectionStrings:Database"] = source.ConnectionString, ["Storage:Root"] = Path.Combine(root, "files") }).Build();
        return (source, config, root);
    }

    [Fact] public async Task Save_search_and_edit_order_fields_without_reserving_document_numbers()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var value = new CustomerOrderWrite("  Ёжик  ", "Заказчик", "К-001", "Описание 100%_");
        var order = await journal.SaveCustomerOrder(null, 0, value);
        Assert.Equal("Ёжик", order.Title);
        foreach (var search in new[] { "ёжик", "ЗАКАЗЧИК", "к-001", "100%_", "ОПИСАНИЕ" })
            Assert.Equal(order, Assert.Single((await journal.SearchCustomerOrders(search)).Items));
        Assert.Empty((await journal.SearchCustomerOrders("100__")).Items);
        Assert.Equal(1, (await journal.SearchCustomerOrders("", 2)).Total);
        Assert.Empty((await journal.SearchCustomerOrders("", 2)).Items);
        Assert.Equal(1, await journal.NextRegistrationNumber(DateTime.Today.Year));
        var edited = await journal.SaveCustomerOrder(order.Id, order.Version, value with { Title = "Новое название" });
        Assert.Equal(order.Version + 1, edited.Version);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.SaveCustomerOrder(order.Id, order.Version, value))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.SaveCustomerOrder(null, 0, value with { Title = " \t " }))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.SaveCustomerOrder(null, 0, value with { Number = "N\0" }))).Status);
    }

    [Fact] public async Task Sqlite_and_backup_require_the_same_trimmed_nonempty_title()
    {
        var data = NewData();
        await data.Source.Initialize();
        var order = await new CustomerOrderStore(data.Source).Save(null, 0, new("Заказ", "", "", ""));
        await using var db = data.Source.CreateDbContext();
        foreach (var space in Enumerable.Range(char.MinValue, char.MaxValue + 1).Select(c => (char)c).Where(char.IsWhiteSpace))
        {
            foreach (var title in new[] { $"{space}", $"{space}Заказ", $"Заказ{space}" })
            {
                Assert.False(CustomerOrderStore.ValidText(title, CustomerOrderWrite.TitleLimit, required: true));
                var error = await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE customer_orders SET title={title} WHERE id={order.Id}"));
                Assert.Equal(275, error.SqliteExtendedErrorCode);
            }
        }
        const string valid = "Внутренний\tпробел\u00A0разрешён";
        Assert.True(CustomerOrderStore.ValidText(valid, CustomerOrderWrite.TitleLimit, required: true));
        Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE customer_orders SET title={valid} WHERE id={order.Id}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Count_and_page_share_a_snapshot_while_another_connection_writes(bool candidates)
    {
        var data = NewData();
        await data.Source.Initialize();
        var store = new CustomerOrderStore(data.Source);
        var order = await store.Save(null, 0, new("Заказ", "", "", ""));
        var document = await new DocumentStore(data.Source).Save(null, new(), f.Admin);
        var interceptor = new BeforePage(() => candidates
            ? store.Link(order.Id, document.Id)
            : store.Save(null, 0, new("А", "", "", "")));
        var reader = new CustomerOrderStore(new InterceptedSource(data.Source, interceptor));
        if (candidates)
        {
            var result = await reader.Candidates(order.Id, false, "", 1);
            Assert.Equal(1, result.Total);
            Assert.Equal(document.Id, Assert.Single(result.Items).Id);
            Assert.Empty((await store.Candidates(order.Id, false, "", 1)).Items);
        }
        else
        {
            var result = await reader.Search("", 1);
            Assert.Equal(1, result.Total);
            Assert.Equal(order, Assert.Single(result.Items));
            Assert.Equal(2, (await store.Search("", 1)).Total);
        }
    }

    private sealed class InterceptedSource(Db source, DbCommandInterceptor interceptor) : IDbContextFactory<JournalDbContext>
    {
        public JournalDbContext CreateDbContext() => new(new DbContextOptionsBuilder<JournalDbContext>().UseSqlite(source.ConnectionString)
            .AddInterceptors(new UnicodeSqliteInterceptor(), interceptor).Options);
    }

    private sealed class BeforePage(Func<Task> write) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("LIMIT", StringComparison.Ordinal))
                await Task.Run(write, cancellationToken).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            return result;
        }
    }

    [Fact] public async Task Shared_documents_unlink_and_cascade_relationships_without_removing_project_copies()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var root = Path.Combine(data.Root, "registered"); Directory.CreateDirectory(root);
        await journal.SetRegisteredMailRoot(root);
        var a = await journal.SaveCustomerOrder(null, 0, new("Первый", "", "", ""));
        var b = await journal.SaveCustomerOrder(null, 0, new("Второй", "", "", ""));
        var incoming = await journal.Save(null, new() { Title = "Входящий" });
        var outgoing = await journal.Save(null, new() { IsOutgoing = true, NomenclatureCode = "02", Title = "Исходящий" });
        var organizationOrder = await journal.Save(null, new() { IsOrder = true, Title = "Приказ" });
        var path = Path.Combine(data.Root, "document.bin"); await File.WriteAllBytesAsync(path, [1, 2, 3]);
        Assert.Null(await journal.Upload(incoming.Id, incoming.Version, path));
        incoming = await journal.GetDocument(incoming.Id);
        var attachment = Assert.Single(incoming.Attachments);
        var history = (await journal.History(new())).Total;
        Assert.Equal(incoming.Id, Assert.Single((await journal.CustomerOrderCandidates(a.Id, false, "ВХОДЯЩИЙ")).Items).Id);
        Assert.Equal(outgoing.DisplayNumber, Assert.Single((await journal.CustomerOrderCandidates(a.Id, true, "02/")).Items).DisplayNumber);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.LinkCustomerOrderDocument(a.Id, organizationOrder.Id))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<ApiError>(() => journal.LinkCustomerOrderDocument(a.Id, Guid.NewGuid()))).Status);
        await journal.LinkCustomerOrderDocument(a.Id, incoming.Id);
        await journal.LinkCustomerOrderDocument(a.Id, incoming.Id);
        await journal.LinkCustomerOrderDocument(a.Id, outgoing.Id);
        await journal.LinkCustomerOrderDocument(b.Id, incoming.Id);
        Assert.Empty((await journal.CustomerOrderCandidates(a.Id, false, "")).Items);
        Assert.Equal(2, (await journal.CustomerOrderDocuments(a.Id)).Count);
        Assert.Equal(incoming.Id, Assert.Single(await journal.CustomerOrderDocuments(b.Id)).Id);

        await using var db = data.Source.CreateDbContext();
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE customer_order_documents SET document_id={organizationOrder.Id} WHERE order_id={a.Id} AND document_id={outgoing.Id}"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO customer_order_documents(order_id,document_id) VALUES({b.Id},{organizationOrder.Id})"));
        await journal.UnlinkCustomerOrderDocument(a.Id, incoming.Id);
        Assert.Equal(outgoing.Id, Assert.Single(await journal.CustomerOrderDocuments(a.Id)).Id);
        Assert.Equal(incoming.Id, Assert.Single(await journal.CustomerOrderDocuments(b.Id)).Id);
        Assert.Equal(incoming.Version, (await journal.GetDocument(incoming.Id)).Version);
        var storage = Assert.Single(Directory.GetFiles(data.Config["Storage:Root"]!, "*", SearchOption.AllDirectories));
        Assert.Equal(attachment.Id.ToString("N"), Path.GetFileName(storage));
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(storage));
        Assert.Empty(await db.FileDeletions.ToListAsync());
        var projectCopies = Directory.GetFiles(Path.Combine(root, "Проекты"), "*-document.bin", SearchOption.AllDirectories);
        Assert.Equal(2, projectCopies.Length);
        Assert.Equal(history, (await journal.History(new())).Total);
        Assert.Equal(0, await db.RegisteredMailFolders.CountAsync());

        await journal.Archive(incoming.Id, incoming.Version, true);
        var archived = Assert.Single((await journal.CustomerOrderCandidates(a.Id, false, "")).Items);
        Assert.True(archived.IsArchived);
        await journal.LinkCustomerOrderDocument(a.Id, archived.Id);
        await journal.Delete(incoming.Id, incoming.Version + 1);
        await new FileStore(data.Source, data.Config).Purge(default);
        Assert.False(File.Exists(storage));
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(path));
        Assert.All(projectCopies, copy => Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(copy)));
        Assert.Empty(await journal.CustomerOrderDocuments(b.Id));
        Assert.Equal(outgoing.Id, Assert.Single(await journal.CustomerOrderDocuments(a.Id)).Id);
        Assert.Equal(2, (await journal.SearchCustomerOrders()).Total);
    }

    [Fact] public async Task Additive_migration_preserves_existing_registered_rows_history_and_attachment_keys_and_rejects_downgrade()
    {
        var data = NewData();
        await using (var db = data.Source.CreateDbContext()) await db.GetService<IMigrator>().MigrateAsync(PreviousMigration);
        var documents = new DocumentStore(data.Source);
        var original = await documents.Save(null, new() { Title = "До обновления" }, f.Admin);
        var files = new FileStore(data.Source, data.Config);
        await files.Upload(original.Id, original.Version, "before.bin", new MemoryStream([0, 255]), 2, f.Admin, default);
        var before = await documents.Get(original.Id);
        var beforeAudit = (await documents.History(new())).Items;
        var attachment = Assert.Single(before.Attachments);
        var beforePath = (await files.Download(original.Id, attachment.Id)).Path;

        using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        Assert.Equal(before.Version, (await journal.GetDocument(original.Id)).Version);
        Assert.Equal(beforeAudit, (await journal.History(new())).Items);
        Assert.Equal(beforePath, (await files.Download(original.Id, attachment.Id)).Path);
        Assert.Equal(new byte[] { 0, 255 }, await File.ReadAllBytesAsync(beforePath));
        Assert.Equal(original.Number + 1, await journal.NextRegistrationNumber(original.Year));
        Assert.Empty((await journal.SearchCustomerOrders()).Items);
        await using var verify = data.Source.CreateDbContext();
        Assert.False(verify.Database.HasPendingModelChanges());
        await Assert.ThrowsAsync<NotSupportedException>(() => verify.GetService<IMigrator>().MigrateAsync(PreviousMigration));
    }
}
