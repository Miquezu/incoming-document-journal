using System.IO.Compression;
using System.Text.Json;
using Journal.Contracts;
using Journal.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class OrderDocumentTests(SqliteFixture f)
{
    private (Db Source, IConfiguration Config, string Root) NewData()
    {
        var root = Path.Combine(f.RunRoot, "orders_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Database"] = source.ConnectionString, ["Storage:Root"] = Path.Combine(root, "files") }).Build();
        return (source, config, root);
    }

    private static DocumentWrite Draft() => new() { Kind = JournalKind.Order, RegistrationDate = new(2026, 1, 1) };

    [Fact] public async Task Optional_topic_and_developer_support_employee_text_and_clearing_with_audit_and_role_validation()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var draft = Draft(); var d = await journal.Save(null, draft);
        Assert.True(d.IsOrder); Assert.False(d.IsMemo); Assert.False(d.IsOutgoing);
        Assert.Equal(1, d.Number); Assert.Empty(d.Title); Assert.Null(d.DeveloperId); Assert.Empty(d.Developer);
        await journal.SaveEmployee(null, new("Разработчик Ёлкин", true)); var developer = Assert.Single(await journal.Employees());
        draft.DeveloperId = developer.Id; draft.Title = "Об утверждении плана"; draft.Version = d.Version;
        d = await journal.Save(d.Id, draft);
        await journal.SaveEmployee(developer.Id, new(developer.FullName, false));
        draft.Version = d.Version; d = await journal.Save(d.Id, draft);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(null, draft))).Status);
        var row = Assert.Single(await journal.Rows(new() { Kind = JournalKind.Order, Text = "ёлкин", Developer = "РАЗРАБОТЧИК", Sort = "developer" }));
        Assert.Equal(d.Id, row.Id); Assert.Equal(developer.FullName, row.Developer);
        await using var db = data.Source.CreateDbContext();
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM employees WHERE id={developer.Id}"));
        draft.Version = d.Version; draft.DeveloperId = null; draft.Developer = "Внешний разработчик 100%_"; d = await journal.Save(d.Id, draft);
        Assert.Null(d.DeveloperId); Assert.Equal(draft.Developer, d.Developer);
        Assert.Equal(d.Id, Assert.Single(await journal.Rows(new() { Kind = JournalKind.Order, Developer = "100%_", Title = "ПЛАНА" })).Id);
        Assert.Empty(await journal.Rows(new() { Kind = JournalKind.Order, Text = "100__" }));
        var history = (await journal.History(new() { DocumentId = d.Id })).Items;
        Assert.All(history, a => { Assert.True(a.IsOrder); Assert.Equal(OrganizationOrder.Folder, a.Section); });
        using (var json = JsonDocument.Parse(history.First().Data))
        {
            Assert.Equal(developer.Id.ToString(), json.RootElement.GetProperty("Before").GetProperty("DeveloperId").GetString());
            Assert.Equal(draft.Developer, json.RootElement.GetProperty("After").GetProperty("Developer").GetString());
        }
        var path = Path.Combine(data.Root, "Приказы.xlsx");
        await journal.Export(new() { Kind = JournalKind.Order }, path);
        using (var zip = ZipFile.OpenRead(path))
        using (var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open()))
        {
            var xml = await reader.ReadToEndAsync();
            foreach (var text in new[] { "Тема приказа", "Разработчик", d.Title, d.Developer, "A1:G2" }) Assert.Contains(text, xml);
            foreach (var text in new[] { "Кому передана", "Тип", "Дата входящего", "Содержание" }) Assert.DoesNotContain(text, xml);
        }
        draft.Version = d.Version; draft.Developer = ""; draft.Title = null; d = await journal.Save(d.Id, draft);
        Assert.Empty(d.Developer); Assert.Empty(d.Title);
        draft.Version = d.Version; draft.DeveloperId = Guid.NewGuid();
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(d.Id, draft))).Status);
        draft.DeveloperId = null; draft.Kind = JournalKind.Incoming;
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(d.Id, draft))).Status);
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE documents SET is_order=0 WHERE id={d.Id}"));
        Assert.False(db.Database.HasPendingModelChanges());
        await Assert.ThrowsAsync<NotSupportedException>(() => db.GetService<IMigrator>().MigrateAsync("20261113112025_MemoDocuments"));
    }

    [Fact] public async Task Order_counters_and_reservations_are_permanent_and_fields_do_not_leak_to_other_sections()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var d = await journal.Save(null, Draft());
        Assert.Equal(1, (await journal.Save(null, new() { RegistrationDate = d.RegistrationDate })).Number);
        Assert.Equal(1, (await journal.Save(null, new() { Kind = JournalKind.Outgoing, NomenclatureCode = "01", RegistrationDate = d.RegistrationDate })).Number);
        await journal.SaveEmployee(null, new("Автор", true)); var author = Assert.Single(await journal.Employees());
        Assert.Equal(1, (await journal.Save(null, new() { Kind = JournalKind.Memo, MemoType = "report", AuthorId = author.Id, Title = "Докладная", RegistrationDate = d.RegistrationDate })).Number);
        Assert.Single(await journal.Rows(new())); Assert.Single(await journal.Rows(new() { Kind = JournalKind.Outgoing }));
        Assert.Single(await journal.Rows(new() { Kind = JournalKind.Memo })); Assert.Single(await journal.Rows(new() { Kind = JournalKind.Order }));
        DocumentWrite[] invalid = [
            new() { Kind = (JournalKind)(-1) }, new() { Kind = JournalKind.Order, NomenclatureCode = "01" },
            new() { Kind = JournalKind.Order, DeveloperId = author.Id, Developer = "Второе значение" },
            new() { Kind = JournalKind.Order, Developer = new string('Я', 501) }, new() { Kind = JournalKind.Order, Developer = "\0" },
            new() { DeveloperId = author.Id }, new() { Developer = "Чужой раздел" },
            new() { Kind = JournalKind.Order, Employees = [new(author.Id, null)] }, new() { Kind = JournalKind.Order, MemoType = "report" },
            new() { Kind = JournalKind.Order, Content = "Скрытое поле" }, new() { Kind = JournalKind.Order, IncomingDate = new(2026, 1, 1) }
        ];
        Assert.All(invalid, value => Assert.NotNull(Rules.Validate(value)));
        Assert.NotNull(Rules.Validate(new DocumentFilter { Kind = JournalKind.Order, TransferFrom = new(2026, 1, 1) }));
        await using var db = data.Source.CreateDbContext();
        foreach (var sql in new[] { "DELETE FROM order_annual_counters", "UPDATE order_annual_counters SET last_number=0",
            "UPDATE order_annual_counters SET year=2027", "DELETE FROM order_registration_reservations", "UPDATE order_registration_reservations SET number=2" })
            await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(sql));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE documents SET developer_id={author.Id},developer='Два значения' WHERE id={d.Id}"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE documents SET is_memo=1 WHERE id={d.Id}"));
        Assert.Equal(2, await journal.NextRegistrationNumber(2026, JournalKind.Order));
    }

    [Fact] public async Task Sibling_copy_uses_a_separate_immutable_marker_and_never_claims_foreign_or_cross_section_folders()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var parent = Path.Combine(data.Root, "Почта");
        await journal.SetRegisteredMailRoot(parent);
        var root = await journal.RegisteredMailRoot(JournalKind.Order);
        Assert.Equal(Path.Combine(parent, OrganizationOrder.Folder), root);
        var foreign = await journal.Save(null, Draft()); var folder = Path.Combine(root, "2026", "1");
        Assert.False(Directory.Exists(parent)); Directory.CreateDirectory(folder);
        var canary = Path.Combine(folder, "Чужое.txt"); await File.WriteAllTextAsync(canary, "Не менять");
        Assert.NotNull(await journal.ConfirmSharedCopy(foreign.Id, foreign.Version, root));
        Assert.NotNull(await journal.RetrySharedCopy(foreign.Id)); Assert.Equal(new[] { canary }, Directory.GetFiles(folder));
        await using (var db = data.Source.CreateDbContext())
        {
            var binding = (await db.RegisteredMailFolders.FindAsync(foreign.Id))!;
            var wrong = $"DocumentJournal/memo/1\n{binding.Token}\n{foreign.Id:D}\n2026/1\n";
            await File.WriteAllTextAsync(Path.Combine(folder, RegisteredMailStore.OwnerFile), wrong);
            Assert.NotNull(await journal.RetrySharedCopy(foreign.Id));
            Assert.Equal(wrong, await File.ReadAllTextAsync(Path.Combine(folder, RegisteredMailStore.OwnerFile)));
        }
        var d = await journal.Save(null, Draft());
        var original = Path.Combine(data.Root, "Приказ.bin"); await File.WriteAllBytesAsync(original, [1, 2, 255]);
        await journal.Upload(d.Id, d.Version, original); d = await journal.GetDocument(d.Id);
        Assert.Null(await journal.ConfirmSharedCopy(d.Id, d.Version, root)); d = await journal.GetDocument(d.Id);
        var previous = d.SharedCopy!.Folder;
        var marker = await File.ReadAllBytesAsync(Path.Combine(previous, RegisteredMailStore.OwnerFile));
        Assert.StartsWith("DocumentJournal/order/1\n", System.Text.Encoding.UTF8.GetString(marker));
        d = await journal.CorrectRegistration(d.Id, new(new(2027, 1, 1), 2027, 8, "Исправление", d.Version, true));
        Assert.NotNull(await journal.RetrySharedCopy(d.Id));
        var target = d.SharedCopy!.MoveTargetFolder!;
        Assert.Null(await journal.MoveSharedFolder(d.Id, new(d.Version, previous, target)));
        Assert.Equal(marker, await File.ReadAllBytesAsync(Path.Combine(target, RegisteredMailStore.OwnerFile)));
        Assert.Null(await journal.RetrySharedCopy(d.Id));
        Assert.Equal(new byte[] { 1, 2, 255 }, await File.ReadAllBytesAsync(Path.Combine(target, "Приказ.bin")));
        Assert.Equal(new byte[] { 1, 2, 255 }, await File.ReadAllBytesAsync(original));
        Assert.Equal("Не менять", await File.ReadAllTextAsync(canary)); Assert.False(Directory.Exists(Path.Combine(parent, "Зарегистрированная почта")));
    }
}
