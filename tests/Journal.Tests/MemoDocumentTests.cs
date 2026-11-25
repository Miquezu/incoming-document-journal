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
public sealed class MemoDocumentTests(SqliteFixture f)
{
    private (Db Source, IConfiguration Config, string Root) NewData()
    {
        var root = Path.Combine(f.RunRoot, "memos_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Database"] = source.ConnectionString, ["Storage:Root"] = Path.Combine(root, "files") }).Build();
        return (source, config, root);
    }

    private static DocumentWrite Draft(Guid author, string type = "payment", int year = 2026) => new()
    {
        IsMemo = true, MemoType = type, AuthorId = author, RegistrationDate = new(year, 1, 1),
        PaymentRecipient = type == "payment" ? "ООО Ёлка; ИП Петров" : "", AmountKopecks = type == "payment" ? 12345 : null,
        Title = type == "report" ? "О выполнении задания" : ""
    };

    private static async Task<Guid> Employee(LocalJournal journal, string name = "Семёнов Пётр")
    {
        await journal.SaveEmployee(null, new(name, true));
        return (await journal.Employees()).Single(e => e.FullName == name).Id;
    }

    private static RegistrationCorrection Correct(DocumentDetail d, long number, int year = 2026, bool keep = false) =>
        new(new(year, 1, 1), year, number, "Исправление опечатки", d.Version, keep);

    [Theory]
    [InlineData("0,01", 1L)] [InlineData("123.45", 12345L)] [InlineData(" 123,4 ", 12340L)]
    [InlineData("92233720368547758,07", long.MaxValue)]
    public void Rubles_parse_exactly_without_floating_point_or_rounding(string text, long expected)
    {
        Assert.Equal(expected, Memo.ParseAmount(text));
        Assert.Equal(expected, Memo.ParseAmount(Memo.Amount(expected)));
    }

    [Theory]
    [InlineData("")] [InlineData("0")] [InlineData("-1")] [InlineData("1,001")] [InlineData("1.234")]
    [InlineData("1e2")] [InlineData("NaN")] [InlineData("1 000,00")] [InlineData("1,2.3")]
    [InlineData("92233720368547758,08")] [InlineData("999999999999999999999999999999999")]
    public void Ambiguous_fractional_nonpositive_and_overflow_amounts_are_rejected(string text) =>
        Assert.Throws<ArgumentException>(() => Memo.ParseAmount(text));

    [Fact] public async Task Both_types_share_one_atomic_yearly_sequence_independent_of_other_journals_and_deleted_numbers()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var author = await Employee(journal);
        var first = await journal.Save(null, Draft(author));
        Assert.Equal(1, first.Number); Assert.Equal("1", first.DisplayNumber); Assert.Equal("1", first.FolderName);
        Assert.Equal(1, (await journal.Save(null, new() { RegistrationDate = first.RegistrationDate })).Number);
        Assert.Equal(1, (await journal.Save(null, new() { IsOutgoing = true, NomenclatureCode = "07", RegistrationDate = first.RegistrationDate })).Number);
        var parallel = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => journal.Save(null, Draft(author, i % 2 == 0 ? "report" : "payment"))));
        Assert.Equal(Enumerable.Range(2, 10).Select(n => (long)n), parallel.Select(d => d.Number).Order());
        Assert.Equal(1, (await journal.Save(null, Draft(author, "report", 2027))).Number);
        await journal.Archive(first.Id, first.Version, true); await journal.Delete(first.Id, first.Version + 1);
        Assert.Equal(12, (await journal.Save(null, Draft(author))).Number);
        await using var db = data.Source.CreateDbContext();
        Assert.Equal(12, (await db.MemoAnnualCounters.FindAsync(2026))!.LastNumber);
        Assert.Equal(12, await db.MemoRegistrationReservations.CountAsync(r => r.Year == 2026));
        Assert.Equal(1, (await db.AnnualCounters.FindAsync(2026))!.LastNumber);
        Assert.Equal(1, (await db.OutgoingAnnualCounters.FindAsync(2026))!.LastNumber);
        var deleted = Assert.Single((await journal.History(new() { DocumentId = first.Id })).Items, a => a.Action == "Окончательное удаление");
        Assert.True(deleted.IsMemo); Assert.Equal(Memo.Folder, deleted.Section); Assert.Equal("1", deleted.DisplayNumber);
    }

    [Fact] public async Task Money_is_nullable_only_for_reports_and_stored_as_exact_SQLite_integer()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal(); var author = await Employee(journal);
        var draft = Draft(author); draft.AmountKopecks = long.MaxValue;
        var d = await journal.Save(null, draft);
        Assert.Equal(long.MaxValue, (await journal.GetDocument(d.Id)).AmountKopecks);
        await using var db = data.Source.CreateDbContext();
        Assert.Equal("integer", await db.Database.SqlQueryRaw<string>("SELECT typeof(amount_kopecks) AS Value FROM documents WHERE is_memo=1").SingleAsync());
        Assert.Equal(long.MaxValue, (await db.Documents.FindAsync(d.Id))!.AmountKopecks);
        var report = await journal.Save(null, Draft(author, "report")); Assert.Null(report.AmountKopecks);
        foreach (var amount in new long?[] { null, 0, -1 })
        {
            draft.AmountKopecks = amount;
            Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(null, draft))).Status);
        }
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE documents SET amount_kopecks=1.5 WHERE id={d.Id}"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE documents SET amount_kopecks=NULL WHERE id={d.Id}"));
        Assert.Equal(long.MaxValue, (await journal.GetDocument(d.Id)).AmountKopecks);
    }

    [Fact] public async Task Transfers_are_employee_or_free_text_without_dates_and_disabled_references_keep_the_existing_role()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var author = await Employee(journal); var recipient = await Employee(journal, "Иванова Анна");
        var draft = Draft(author); draft.TransferredToId = recipient;
        var d = await journal.Save(null, draft); Assert.Equal(recipient, d.TransferredToId); Assert.Empty(d.TransferredTo); Assert.Empty(d.Employees);
        await using (var check = data.Source.CreateDbContext())
            await Assert.ThrowsAsync<SqliteException>(() => check.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM employees WHERE id={recipient}"));
        await journal.SaveEmployee(author, new("Семёнов Пётр", false)); await journal.SaveEmployee(recipient, new("Иванова Анна", false));
        draft.Version = d.Version; d = await journal.Save(d.Id, draft); // Same disabled references remain valid.
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(null, draft))).Status);
        await journal.SaveEmployee(author, new("Семёнов Пётр", true));
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(null, draft))).Status); // Disabled transfer recipient.
        draft.Version = d.Version; draft.TransferredToId = null; draft.TransferredTo = "Канцелярия / курьер";
        d = await journal.Save(d.Id, draft); Assert.Null(d.TransferredToId); Assert.Equal(draft.TransferredTo, d.TransferredTo);
        var row = Assert.Single(await journal.Rows(new() { IsMemo = true, TransferredTo = "КУРЬЕР" }));
        Assert.Equal(draft.TransferredTo, row.TransferredTo);
        draft.Version = d.Version; draft.TransferredToId = recipient;
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(d.Id, draft))).Status); // No two simultaneous representations.
        draft.TransferredTo = ""; draft.TransferredToId = Guid.NewGuid();
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(d.Id, draft))).Status);
        draft.TransferredToId = null; draft.Employees = [new(author, new(2026, 1, 2))];
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(d.Id, draft))).Status);
        await using var db = data.Source.CreateDbContext();
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM employees WHERE id={author}"));
        var history = Assert.Single((await journal.History(new() { DocumentId = d.Id })).Items, a => a.Action == "Изменение документа" && a.Data.Contains("Канцелярия"));
        using var json = JsonDocument.Parse(history.Data);
        Assert.Equal(recipient.ToString(), json.RootElement.GetProperty("Before").GetProperty("TransferredToId").GetString());
        Assert.Equal("Канцелярия / курьер", json.RootElement.GetProperty("After").GetProperty("TransferredTo").GetString());
    }

    [Fact] public async Task Validation_isolation_filters_archive_history_and_Excel_use_only_memo_fields()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var author = await Employee(journal); var draft = Draft(author); draft.PaymentRecipient += "_%";
        draft.TransferredToId = author; var payment = await journal.Save(null, draft);
        var report = await journal.Save(null, Draft(author, "report"));
        await journal.Save(null, new() { Title = report.Title, Sender = draft.PaymentRecipient, RegistrationDate = payment.RegistrationDate });
        await journal.Save(null, new() { IsOutgoing = true, NomenclatureCode = "01", Title = report.Title, RegistrationDate = payment.RegistrationDate });
        foreach (var text in new[] { "ёлка", "_%", "семЁнов" })
            Assert.Contains((await journal.Search(new() { IsMemo = true, Text = text })).Items, r => r.Id == payment.Id);
        Assert.Empty((await journal.Search(new() { IsMemo = true, Text = "Ёлка%" })).Items);
        Assert.Single((await journal.Search(new())).Items); Assert.Single((await journal.Search(new() { IsOutgoing = true })).Items);
        Assert.Equal(report.Id, Assert.Single(await journal.Rows(new() { IsMemo = true, MemoType = "report", Title = "ЗАДАНИЯ" })).Id);
        var filter = new DocumentFilter { IsMemo = true, MemoType = "payment", AuthorId = author, TransferredTo = "ПЁТР", PaymentRecipient = "_%", AmountKopecks = 12345, Sort = "amount", PageSize = 1 };
        var row = Assert.Single(await journal.Rows(filter));
        Assert.Equal(payment.Id, row.Id); Assert.Equal("123,45", row.AmountRubles); Assert.Equal("Семёнов Пётр", row.Author); Assert.Equal(row.Author, row.TransferredTo);
        var path = Path.Combine(data.Root, "Записки.xlsx"); await journal.Export(filter, path);
        using (var zip = new ZipArchive(File.OpenRead(path)))
        using (var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open()))
        {
            var xml = await reader.ReadToEndAsync();
            foreach (var text in new[] { "Тип", "Автор", "Кому передана", "Общая сумма, руб.", "123,45", draft.PaymentRecipient }) Assert.Contains(text, xml);
            Assert.DoesNotContain("Дата входящего", xml); Assert.DoesNotContain("Дата передачи", xml); Assert.Contains("A1:K2", xml);
        }
        await journal.Archive(payment.Id, payment.Version, true); Assert.Empty(await journal.Rows(filter));
        filter.Archive = "archived"; Assert.Single(await journal.Rows(filter));
        await journal.Archive(payment.Id, payment.Version + 1, false);
        Assert.All((await journal.History(new() { DocumentId = payment.Id })).Items, a => Assert.True(a.IsMemo));
        draft.Version = payment.Version; Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(payment.Id, draft))).Status);
        foreach (var type in new[] { "", "other", null! })
        {
            var invalid = Draft(author); invalid.MemoType = type;
            Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(null, invalid))).Status);
        }
        var noAuthor = Draft(author); noAuthor.AuthorId = null; Assert.NotNull(Rules.Validate(noAuthor));
        var noTopic = Draft(author, "report"); noTopic.Title = " "; Assert.NotNull(Rules.Validate(noTopic));
        var bothSections = Draft(author); bothSections.IsOutgoing = true; Assert.NotNull(Rules.Validate(bothSections));
        var legacy = new DocumentWrite { AmountKopecks = 1 }; Assert.NotNull(Rules.Validate(legacy));
        await using var db = data.Source.CreateDbContext();
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE documents SET is_memo=0 WHERE id={payment.Id}"));
        Assert.Equal(2, await db.MemoRegistrationReservations.CountAsync());
    }

    [Fact] public async Task Corrections_reserve_numbers_for_both_types_and_failed_audit_rolls_back_everything()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal(); var author = await Employee(journal);
        var d = await journal.Save(null, Draft(author)); var created = d.CreatedAt;
        var ordinary = Draft(author); ordinary.Version = d.Version; ordinary.RegistrationDate = ordinary.RegistrationDate.AddDays(1);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(d.Id, ordinary))).Status);
        d = await journal.CorrectRegistration(d.Id, Correct(d, 10));
        d = await journal.CorrectRegistration(d.Id, Correct(d, 5));
        Assert.Equal(created, d.CreatedAt); Assert.Equal(5, d.Number);
        var report = await journal.Save(null, Draft(author, "report")); Assert.Equal(11, report.Number);
        foreach (var number in new long[] { 1, 5, 10 })
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.CorrectRegistration(report.Id, Correct(report, number)))).Status);
        await using var db = data.Source.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_memo_audit BEFORE INSERT ON audit WHEN NEW.action='Исправление регистрации' BEGIN SELECT RAISE(ABORT,'Synthetic audit failure'); END");
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.CorrectRegistration(d.Id, Correct(d, 100, 2028)))).Status);
        Assert.Equal(5, (await journal.GetDocument(d.Id)).Number);
        Assert.False(await db.MemoAnnualCounters.AnyAsync(c => c.Year == 2028));
        Assert.False(await db.MemoRegistrationReservations.AnyAsync(r => r.Year == 2028));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM memo_registration_reservations"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("UPDATE memo_annual_counters SET last_number=1"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM memo_annual_counters"));
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.CorrectRegistration(report.Id,
            Correct(report, 11) with { NomenclatureCode = "01" }))).Status);
    }

    [Fact] public async Task Confirmation_after_restart_copies_to_sibling_and_keeps_local_sources_and_immutable_marker_on_move()
    {
        var data = NewData(); var parent = Path.Combine(data.Root, "Ресурс");
        var root = Path.Combine(parent, Memo.Folder);
        var source = Path.Combine(data.Root, "Записка.bin"); await File.WriteAllBytesAsync(source, [1, 2, 255]); Guid id;
        using (var journal = new LocalJournal(data.Config))
        {
            await journal.OpenLocal(); var author = await Employee(journal); await journal.SetRegisteredMailRoot(parent);
            var d = await journal.Save(null, Draft(author)); id = d.Id;
            await journal.Upload(id, d.Version, source); d = await journal.GetDocument(id);
            Assert.Equal(root, await journal.RegisteredMailRoot(memo: true));
            Assert.NotNull(await journal.ConfirmSharedCopy(id, d.Version, root)); Assert.False(Directory.Exists(root));
            Assert.Null((await journal.GetDocument(id)).SharedCopy);
            var download = Path.Combine(data.Root, "Локальная.bin"); await journal.Download(id, d.Attachments[0].Id, download);
            Assert.Equal(new byte[] { 1, 2, 255 }, File.ReadAllBytes(download));
        }
        using var restarted = new LocalJournal(data.Config); await restarted.OpenLocal(); Assert.False(Directory.Exists(root));
        Assert.False(Directory.Exists(parent)); Directory.CreateDirectory(parent);
        var loaded = await restarted.GetDocument(id);
        Assert.Null(await restarted.ConfirmSharedCopy(id, loaded.Version, root));
        loaded = await restarted.GetDocument(id); var folder = Path.Combine(root, "2026", "1");
        Assert.Equal(folder, loaded.SharedCopy!.Folder); Assert.False(loaded.SharedCopy.NeedsRetry);
        var marker = File.ReadAllBytes(Path.Combine(folder, RegisteredMailStore.OwnerFile));
        Assert.Contains("DocumentJournal/memo/1", System.Text.Encoding.UTF8.GetString(marker));
        Assert.False(Directory.Exists(Path.Combine(parent, "Зарегистрированная почта")));
        Assert.Null(await restarted.Upload(id, loaded.Version, source)); loaded = await restarted.GetDocument(id);
        Assert.Equal(2, loaded.SharedCopy!.Copied); Assert.Equal(new byte[] { 1, 2, 255 }, File.ReadAllBytes(Path.Combine(folder, "Записка (1).bin")));
        var files = Directory.GetFiles(folder).Order().ToArray(); Assert.Null(await restarted.RetrySharedCopy(id)); Assert.Equal(files, Directory.GetFiles(folder).Order());
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => restarted.CorrectRegistration(id, Correct(loaded, 3)))).Status);
        loaded = await restarted.CorrectRegistration(id, Correct(loaded, 3, keep: true));
        Assert.True(loaded.SharedCopy!.RegistrationMismatch); Assert.NotNull(await restarted.RetrySharedCopy(id));
        var target = loaded.SharedCopy.MoveTargetFolder!; Assert.Equal(Path.Combine(root, "2026", "3"), target);
        Assert.Null(await restarted.MoveSharedFolder(id, new(loaded.Version, folder, target)));
        Assert.Equal(marker, File.ReadAllBytes(Path.Combine(target, RegisteredMailStore.OwnerFile)));
        Assert.Null(await restarted.RetrySharedCopy(id)); Assert.Equal(new byte[] { 1, 2, 255 }, File.ReadAllBytes(source));
    }

    [Fact] public async Task Foreign_folders_wrong_roots_and_cross_section_markers_are_not_claimed_or_modified()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal(); var author = await Employee(journal);
        var incomingRoot = Path.Combine(data.Root, "Зарегистрированная почта"); Directory.CreateDirectory(incomingRoot);
        await journal.SetRegisteredMailRoot(data.Root); var root = await journal.RegisteredMailRoot(memo: true);
        var d = await journal.Save(null, Draft(author, "report"));
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.ConfirmSharedCopy(d.Id, d.Version, incomingRoot))).Status);
        Assert.Null((await journal.GetDocument(d.Id)).SharedCopy);
        var folder = Path.Combine(root, "2026", "1"); Directory.CreateDirectory(folder);
        var canary = Path.Combine(folder, "Чужое.bin"); await File.WriteAllBytesAsync(canary, [9, 8]);
        Assert.NotNull(await journal.ConfirmSharedCopy(d.Id, d.Version, root));
        Assert.NotNull(await journal.RetrySharedCopy(d.Id));
        Assert.Equal(new[] { canary }, Directory.GetFiles(folder)); Assert.Equal(new byte[] { 9, 8 }, File.ReadAllBytes(canary));
        await using var db = data.Source.CreateDbContext(); var binding = (await db.RegisteredMailFolders.FindAsync(d.Id))!;
        var wrongMarker = $"DocumentJournal/1\n{binding.Token}\n{d.Id:D}\n2026/1\n";
        File.WriteAllText(Path.Combine(folder, RegisteredMailStore.OwnerFile), wrongMarker);
        Assert.NotNull(await journal.RetrySharedCopy(d.Id));
        Assert.Equal(wrongMarker, File.ReadAllText(Path.Combine(folder, RegisteredMailStore.OwnerFile)));
        Assert.False((await journal.GetDocument(d.Id)).SharedCopy!.FolderReady);
        Assert.Empty(Directory.GetFileSystemEntries(incomingRoot));
    }

    [Fact] public async Task Additive_migration_preserves_incoming_outgoing_legacy_audit_blobs_links_and_pending_folder_move()
    {
        var data = NewData(); var incoming = Guid.NewGuid(); var outgoing = Guid.NewGuid(); var user = Guid.NewGuid(); var employee = Guid.NewGuid();
        var file = Guid.NewGuid(); var key = $"{outgoing:N}/{file:N}"; var created = DateTimeOffset.UtcNow.AddDays(-1);
        var root = Path.Combine(data.Root, "Исходящая почта"); var folder = Path.Combine(root, "2025", "01-2");
        Directory.CreateDirectory(folder); var canary = Path.Combine(folder, "Копия.bin"); File.WriteAllBytes(canary, [9, 8]);
        var token = Guid.NewGuid().ToString("N");
        long documentRootPage, auditRootPage;
        await using (var old = data.Source.CreateDbContext())
        {
            await old.GetService<IMigrator>().MigrateAsync("20261113091731_OutgoingDocuments");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO users(id,login,full_name,password_hash,is_admin) VALUES({user},{"legacy"},{"Прежний автор"},{"opaque-hash"},1)");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO employees(id,full_name,is_active) VALUES({employee},{"Отключённый сотрудник"},0)");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO documents(id,registration_year,registration_number,registration_date,title,version,created_at,updated_at,all_users) VALUES({incoming},2026,4,{new DateOnly(2026, 1, 1)},{"Входящий"},8,{created.UtcTicks},{created.UtcTicks},0)");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO documents(id,is_outgoing,nomenclature_code,recipient,executor,registration_year,registration_number,registration_date,title,version,created_at,updated_at) VALUES({outgoing},1,'07',{"Адресат"},{"Исполнитель"},2026,4,{new DateOnly(2026, 1, 1)},{"Исходящий"},9,{created.UtcTicks},{created.UtcTicks})");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO document_users(document_id,user_id) VALUES({incoming},{user})");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO document_employees(document_id,employee_id,transfer_date) VALUES({outgoing},{employee},{new DateOnly(2026, 1, 3)})");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO attachments(id,document_id,file_name,storage_key,size,copy_name,copy_hash,copied_at) VALUES({file},{outgoing},{"Старое.bin"},{key},3,{"Старое.bin"},{new string('A', 64)},{created.UtcTicks})");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO audit(actor_id,actor,action,data,document_id,is_outgoing,nomenclature_code,registration_year,registration_number) VALUES({user},{"Прежний автор"},{"Старая история"},{"{\"Before\":null}"},{outgoing},1,'07',2026,4)");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO registered_mail_folders(document_id,root,registration_year,registration_number,nomenclature_code,owner_code,move_code,token,folder_ready,owner_year,owner_number,move_year,move_number,move_directory_id,move_error) VALUES({outgoing},{root},2025,2,'01','01','07',{token},1,2025,2,2026,4,{"original-id"},{"Ошибка переноса"})");
            documentRootPage = await old.Database.SqlQueryRaw<long>("SELECT rootpage AS Value FROM sqlite_schema WHERE name='documents'").SingleAsync();
            auditRootPage = await old.Database.SqlQueryRaw<long>("SELECT rootpage AS Value FROM sqlite_schema WHERE name='audit'").SingleAsync();
        }
        var blob = Path.Combine(data.Root, "files", outgoing.ToString("N"), file.ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(blob)!); File.WriteAllBytes(blob, [1, 2, 3]);
        using var journal = new LocalJournal(data.Config); await journal.OpenLocal(); await journal.OpenLocal();
        var oldIncoming = await journal.GetDocument(incoming); var oldOutgoing = await journal.GetDocument(outgoing);
        Assert.False(oldIncoming.IsMemo); Assert.False(oldIncoming.IsOutgoing); Assert.Equal(8, oldIncoming.Version);
        Assert.False(oldOutgoing.IsMemo); Assert.True(oldOutgoing.IsOutgoing); Assert.Equal("07/4", oldOutgoing.DisplayNumber);
        Assert.Equal("Адресат", oldOutgoing.Recipient); Assert.Equal("Исполнитель", oldOutgoing.Executor);
        Assert.Equal(created, oldOutgoing.CreatedAt); Assert.Null(oldOutgoing.AuthorId); Assert.Null(oldOutgoing.AmountKopecks);
        Assert.Equal(employee, Assert.Single(oldOutgoing.Employees).EmployeeId); Assert.Equal(file, Assert.Single(oldOutgoing.Attachments).Id);
        Assert.True(oldOutgoing.SharedCopy!.MovePending); Assert.Equal(folder, oldOutgoing.SharedCopy.Folder);
        var audit = Assert.Single((await journal.History(new() { DocumentId = outgoing })).Items);
        Assert.Equal("{\"Before\":null}", audit.Data); Assert.Equal("Прежний автор", audit.Actor); Assert.True(audit.IsOutgoing); Assert.False(audit.IsMemo);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(blob)); Assert.Equal(new byte[] { 9, 8 }, File.ReadAllBytes(canary));
        await using var db = data.Source.CreateDbContext(); Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal(documentRootPage, await db.Database.SqlQueryRaw<long>("SELECT rootpage AS Value FROM sqlite_schema WHERE name='documents'").SingleAsync());
        Assert.Equal(auditRootPage, await db.Database.SqlQueryRaw<long>("SELECT rootpage AS Value FROM sqlite_schema WHERE name='audit'").SingleAsync());
        Assert.Equal(new[] { "author_id", "developer_id", "transferred_to_id" }, await db.Database.SqlQueryRaw<string>(
            """SELECT "from" AS Value FROM pragma_foreign_key_list('documents') WHERE "table"='employees' AND on_delete='RESTRICT' ORDER BY "from" """).ToArrayAsync());
        Assert.Equal("opaque-hash", (await db.Users.FindAsync(user))!.PasswordHash); Assert.False((await db.Documents.FindAsync(incoming))!.AllUsers);
        Assert.Equal(user, (await db.DocumentUsers.SingleAsync()).UserId);
        var binding = (await db.RegisteredMailFolders.FindAsync(outgoing))!;
        Assert.Equal(token, binding.Token); Assert.Equal("original-id", binding.MoveDirectoryId); Assert.Equal("07", binding.MoveCode); Assert.Equal("Ошибка переноса", binding.MoveError);
        Assert.Equal(key, (await db.Attachments.FindAsync(file))!.StorageKey);
        Assert.True(await db.RegistrationReservations.AnyAsync(r => r.Year == 2026 && r.Number == 4));
        Assert.True(await db.OutgoingRegistrationReservations.AnyAsync(r => r.Year == 2026 && r.Number == 4));
        Assert.Empty(await db.MemoAnnualCounters.ToListAsync());
        Assert.Equal(5, (await journal.Save(null, new() { RegistrationDate = new(2026, 1, 1) })).Number);
        Assert.Equal(5, (await journal.Save(null, new() { IsOutgoing = true, NomenclatureCode = "01", RegistrationDate = new(2026, 1, 1) })).Number);
        Assert.Equal(1, (await journal.Save(null, Draft(await Employee(journal)))).Number);
        await Assert.ThrowsAsync<NotSupportedException>(() => db.GetService<IMigrator>().MigrateAsync("20261113091731_OutgoingDocuments"));
        Assert.Equal(new[] { "ok" }, await db.Database.SqlQueryRaw<string>("SELECT integrity_check AS Value FROM pragma_integrity_check").ToArrayAsync());
        Assert.Equal(0, await db.Database.SqlQueryRaw<long>("SELECT count(*) AS Value FROM pragma_foreign_key_check").SingleAsync());
    }
}
