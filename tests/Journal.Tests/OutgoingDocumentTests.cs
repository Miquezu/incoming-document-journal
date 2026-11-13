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
public sealed class OutgoingDocumentTests(SqliteFixture f)
{
    private (Db Source, IConfiguration Config, string Root) NewData()
    {
        var root = Path.Combine(f.RunRoot, "outgoing_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Database"] = source.ConnectionString, ["Storage:Root"] = Path.Combine(root, "files") }).Build();
        return (source, config, root);
    }

    private static DocumentWrite Draft(string code = "01", int year = 2026) => new()
        { IsOutgoing = true, NomenclatureCode = code, RegistrationDate = new(year, 1, 1) };
    private static RegistrationCorrection Correct(DocumentDetail d, long number, string? code = null, bool keep = false) =>
        new(d.RegistrationDate, d.Year, number, "Исправление опечатки", d.Version, keep) { NomenclatureCode = code };
    private static string Folder(string root, DocumentDetail d) => Path.Combine(root, d.Year.ToString(), d.FolderName);

    [Fact] public async Task All_seven_codes_share_one_atomic_annual_sequence_independent_of_incoming_and_deletion()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var first = await journal.Save(null, Draft()); Assert.Equal("01/1", first.DisplayNumber); Assert.Equal("01-1", first.FolderName);
        var incoming = await journal.Save(null, new() { RegistrationDate = first.RegistrationDate }); Assert.Equal(1, incoming.Number);
        var parallel = await Task.WhenAll(Enumerable.Range(0, 13).Select(i => journal.Save(null, Draft(Registration.Codes[i % 7]))));
        Assert.Equal(Enumerable.Range(2, 13).Select(n => (long)n), parallel.Select(d => d.Number).Order());
        Assert.Equal(1, (await journal.Save(null, Draft("07", 2027))).Number);
        await journal.Archive(first.Id, first.Version, true); await journal.Delete(first.Id, first.Version + 1);
        Assert.Equal(15, (await journal.Save(null, Draft("07"))).Number);
        Assert.Equal(2, (await journal.Save(null, new() { RegistrationDate = first.RegistrationDate })).Number);
        await using var db = data.Source.CreateDbContext();
        Assert.Equal(15, (await db.OutgoingAnnualCounters.FindAsync(2026))!.LastNumber);
        Assert.Equal(15, await db.OutgoingRegistrationReservations.CountAsync(r => r.Year == 2026));
        Assert.Equal(2, (await db.AnnualCounters.FindAsync(2026))!.LastNumber);
        Assert.Equal("01/1", Assert.Single((await journal.History(new() { DocumentId = first.Id })).Items, a => a.Action == "Окончательное удаление").DisplayNumber);
    }

    [Fact] public async Task Invalid_codes_section_switch_and_ordinary_registration_edits_are_rejected_in_data_and_SQL()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        foreach (var code in new[] { "", "1", "00", "08", "01/1", "../01", "01\0", null! })
            Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(null, Draft(code)))).Status);
        var d = await journal.Save(null, Draft());
        var edit = Draft("02"); edit.Version = d.Version;
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(d.Id, edit))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(d.Id, new() { RegistrationDate = d.RegistrationDate, Version = d.Version }))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.CorrectRegistration(d.Id, Correct(d, 2, "08")))).Status);
        await using var db = data.Source.CreateDbContext();
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE documents SET nomenclature_code='02' WHERE id={d.Id}"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE documents SET is_outgoing=0,nomenclature_code='' WHERE id={d.Id}"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("UPDATE outgoing_annual_counters SET last_number=0"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM outgoing_annual_counters"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM outgoing_registration_reservations"));
        var bad = Guid.NewGuid();
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO documents(id,is_outgoing,nomenclature_code,registration_year,registration_number,registration_date) VALUES({bad},1,'08',2026,2,{d.RegistrationDate})"));
        Assert.Equal(1, (await journal.GetDocument(d.Id)).Version);
        Assert.Equal(2, (await journal.Save(null, Draft("07"))).Number);
    }

    [Fact] public async Task Search_archive_restore_export_and_history_use_outgoing_fields_and_never_mix_sections()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var draft = Draft("07"); draft.Recipient = "Комитет Ёлка_%"; draft.Executor = "Семёнов Пётр"; draft.Title = "О согласовании";
        var d = await journal.Save(null, draft);
        await journal.Save(null, new() { Sender = draft.Recipient, Title = draft.Title, RegistrationDate = d.RegistrationDate });
        Assert.Single((await journal.Search(new())).Items);
        foreach (var text in new[] { "ёлка_%", "семЁнов", "СОГЛАСОВАНИИ", "07/1" })
            Assert.Equal(d.Id, Assert.Single((await journal.Search(new() { IsOutgoing = true, Text = text })).Items).Id);
        Assert.Empty((await journal.Search(new() { IsOutgoing = true, Text = "ёлка%" })).Items);
        Assert.Empty((await journal.Search(new() { IsOutgoing = true, NomenclatureCode = "01" })).Items);
        var filter = new DocumentFilter { IsOutgoing = true, NomenclatureCode = "07", Recipient = "КОМИТЕТ", Executor = "пётр", Sort = "executor" };
        var row = Assert.Single(await journal.Rows(filter)); Assert.Equal("07/1", row.DisplayNumber); Assert.Equal(draft.Executor, row.Executor);
        var path = Path.Combine(data.Root, "Исходящие.xlsx"); await journal.Export(filter, path);
        using (var zip = new ZipArchive(File.OpenRead(path)))
        using (var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open()))
        {
            var xml = await reader.ReadToEndAsync();
            foreach (var text in new[] { "Кому", "ФИО исполнителя", "Тема", "07/1", draft.Recipient, draft.Executor }) Assert.Contains(text, xml);
            Assert.DoesNotContain("Дата входящего", xml);
        }
        await journal.Archive(d.Id, d.Version, true);
        Assert.Empty((await journal.Search(filter)).Items);
        filter.Archive = "archived"; Assert.Equal(d.Id, Assert.Single(await journal.Rows(filter)).Id);
        await journal.Archive(d.Id, d.Version + 1, false);
        var history = await journal.History(new() { DocumentId = d.Id });
        Assert.Equal(3, history.Total); Assert.All(history.Items, a => { Assert.True(a.IsOutgoing); Assert.Equal("07/1", a.DisplayNumber); });
        Assert.Contains(history.Items, a => a.Action == "Восстановление");
        draft.Version = d.Version; draft.Title = "Устаревшая правка";
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(d.Id, draft))).Status);
        Assert.Equal("О согласовании", (await journal.GetDocument(d.Id)).Title);
    }

    [Fact] public async Task Corrections_audit_code_date_and_number_reserve_serial_across_codes_and_never_lower_counter()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var d = await journal.Save(null, Draft()); var created = d.CreatedAt;
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.CorrectRegistration(d.Id, Correct(d, 1, "02") with { Reason = " " }))).Status);
        d = await journal.CorrectRegistration(d.Id, Correct(d, 1, "02")); Assert.Equal("02/1", d.DisplayNumber);
        var h = Assert.Single((await journal.History(new() { DocumentId = d.Id })).Items, a => a.Action == "Исправление регистрации");
        using (var json = JsonDocument.Parse(h.Data))
        {
            Assert.Equal("01", json.RootElement.GetProperty("Before").GetProperty("NomenclatureCode").GetString());
            Assert.Equal("02", json.RootElement.GetProperty("After").GetProperty("NomenclatureCode").GetString());
            Assert.Equal("Исправление опечатки", json.RootElement.GetProperty("Reason").GetString());
        }
        Assert.Contains("Локальный пользователь", h.Actor); Assert.Equal(created, d.CreatedAt);
        d = await journal.CorrectRegistration(d.Id, Correct(d, 10, "07"));
        d = await journal.CorrectRegistration(d.Id, Correct(d, 5, "03") with { RegistrationDate = d.RegistrationDate.AddDays(1) });
        Assert.Equal(created, d.CreatedAt); Assert.Equal(5, d.Number);
        foreach (var number in new long[] { 1, 10 })
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.CorrectRegistration(d.Id, Correct(d, number, "04")))).Status);
        var next = await journal.Save(null, Draft("02")); Assert.Equal(11, next.Number);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.CorrectRegistration(next.Id, Correct(next, 5, "06")))).Status);
        await journal.Archive(d.Id, d.Version, true); await journal.Delete(d.Id, d.Version + 1);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.CorrectRegistration(next.Id, Correct(next, 5)))).Status);
        Assert.Equal(12, (await journal.Save(null, Draft())).Number);
    }

    [Fact] public async Task Failed_audit_rolls_back_outgoing_correction_and_its_counter_reservation()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var d = await journal.Save(null, Draft());
        await using var db = data.Source.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_outgoing_audit BEFORE INSERT ON audit WHEN NEW.action='Исправление регистрации' BEGIN SELECT RAISE(ABORT,'Synthetic audit failure'); END");
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.CorrectRegistration(d.Id,
            new(new(2027, 1, 1), 2027, 100, "Опечатка", d.Version) { NomenclatureCode = "07" }))).Status);
        Assert.Equal("01/1", (await journal.GetDocument(d.Id)).DisplayNumber);
        Assert.Equal(d.Version, (await journal.GetDocument(d.Id)).Version);
        Assert.False(await db.OutgoingAnnualCounters.AnyAsync(c => c.Year == 2027));
        Assert.False(await db.OutgoingRegistrationReservations.AnyAsync(r => r.Year == 2027));
        Assert.Equal(1, (await journal.History(new() { DocumentId = d.Id })).Total);
    }

    [Fact] public async Task Offline_copy_is_durable_retries_into_the_sibling_after_restart_and_later_files_keep_sources()
    {
        var data = NewData(); var incomingRoot = Path.Combine(data.Root, "Сеть недоступна", "Зарегистрированная почта");
        var outgoingRoot = Path.Combine(data.Root, "Сеть недоступна", "Исходящая почта");
        var source = Path.Combine(data.Root, "Письмо.bin"); await File.WriteAllBytesAsync(source, [1, 2, 255]); Guid id;
        using (var journal = new LocalJournal(data.Config))
        {
            await journal.OpenLocal(); await journal.SetRegisteredMailRoot(incomingRoot);
            var d = await journal.Save(null, Draft()); id = d.Id;
            await journal.Upload(id, d.Version, source); d = await journal.GetDocument(id);
            Assert.Equal(outgoingRoot, await journal.RegisteredMailRoot(true));
            Assert.NotNull(await journal.ConfirmSharedCopy(id, d.Version, outgoingRoot));
            Assert.False(Directory.Exists(outgoingRoot));
            d = await journal.GetDocument(id); Assert.NotNull(d.SharedCopy!.LastError); Assert.Single(d.Attachments);
            var download = Path.Combine(data.Root, "Локально.bin"); await journal.Download(id, d.Attachments[0].Id, download);
            Assert.Equal(new byte[] { 1, 2, 255 }, await File.ReadAllBytesAsync(download));
        }
        using var restarted = new LocalJournal(data.Config); await restarted.OpenLocal();
        Assert.False(Directory.Exists(outgoingRoot)); // Opening never touches the network or auto-retries.
        Directory.CreateDirectory(incomingRoot);
        Assert.Null(await restarted.RetrySharedCopy(id));
        var loaded = await restarted.GetDocument(id); var folder = Folder(outgoingRoot, loaded);
        Assert.Equal(Path.Combine(outgoingRoot, "2026", "01-1"), loaded.SharedCopy!.Folder);
        Assert.False(loaded.SharedCopy.NeedsRetry); Assert.Empty(Directory.GetFileSystemEntries(incomingRoot));
        await restarted.SetRegisteredMailRoot(Path.Combine(data.Root, "Другая папка"));
        Assert.Null(await restarted.Upload(id, loaded.Version, source)); loaded = await restarted.GetDocument(id);
        Assert.Equal(2, loaded.SharedCopy!.Copied); Assert.Equal(folder, loaded.SharedCopy.Folder);
        Assert.Equal(new byte[] { 1, 2, 255 }, File.ReadAllBytes(Path.Combine(folder, "Письмо (1).bin")));
        var names = Directory.GetFiles(folder).Order().ToArray(); Assert.Null(await restarted.RetrySharedCopy(id));
        Assert.Equal(names, Directory.GetFiles(folder).Order()); Assert.Equal(new byte[] { 1, 2, 255 }, File.ReadAllBytes(source));
    }

    [Fact] public async Task Foreign_outgoing_number_directory_and_changed_confirmation_root_are_never_claimed()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var incomingRoot = Path.Combine(data.Root, "Зарегистрированная почта"); Directory.CreateDirectory(incomingRoot);
        await journal.SetRegisteredMailRoot(incomingRoot); var root = await journal.RegisteredMailRoot(true);
        var d = await journal.Save(null, Draft());
        var wrongRoot = incomingRoot;
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.ConfirmSharedCopy(d.Id, d.Version, wrongRoot))).Status);
        Assert.Null((await journal.GetDocument(d.Id)).SharedCopy);
        var folder = Folder(root, d); Directory.CreateDirectory(folder);
        var canary = Path.Combine(folder, "Чужое.bin"); await File.WriteAllBytesAsync(canary, [9, 8]);
        Assert.NotNull(await journal.ConfirmSharedCopy(d.Id, d.Version, root)); Assert.NotNull(await journal.RetrySharedCopy(d.Id));
        Assert.Equal(new[] { canary }, Directory.GetFiles(folder)); Assert.Equal(new byte[] { 9, 8 }, await File.ReadAllBytesAsync(canary));
        Assert.False((await journal.GetDocument(d.Id)).SharedCopy!.FolderReady);
        Assert.Empty(Directory.GetFileSystemEntries(incomingRoot));
    }

    [Fact] public async Task Code_only_correction_stops_copy_and_a_pending_no_replace_move_retries_with_immutable_marker_after_restart()
    {
        var data = NewData(); Guid id; string oldFolder; string target; byte[] marker;
        using (var journal = new LocalJournal(data.Config))
        {
            await journal.OpenLocal(); var incomingRoot = Path.Combine(data.Root, "Зарегистрированная почта"); Directory.CreateDirectory(incomingRoot);
            await journal.SetRegisteredMailRoot(incomingRoot); var root = await journal.RegisteredMailRoot(true);
            var d = await journal.Save(null, Draft()); id = d.Id;
            Assert.Null(await journal.ConfirmSharedCopy(id, d.Version, root)); oldFolder = Folder(root, d);
            marker = File.ReadAllBytes(Path.Combine(oldFolder, RegisteredMailStore.OwnerFile));
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.CorrectRegistration(id, Correct(d, 1, "07")))).Status);
            d = await journal.CorrectRegistration(id, Correct(d, 1, "07", keep: true));
            Assert.True(d.SharedCopy!.RegistrationMismatch); target = d.SharedCopy.MoveTargetFolder!;
            Assert.Equal(Path.Combine(root, "2026", "07-1"), target);
            Assert.NotNull(await journal.RetrySharedCopy(id)); Assert.False(Directory.Exists(target));
            Directory.CreateDirectory(target); File.WriteAllBytes(Path.Combine(target, "Чужое.bin"), [9]);
            Assert.NotNull(await journal.MoveSharedFolder(id, new(d.Version, oldFolder, target)));
            d = await journal.GetDocument(id); Assert.True(d.SharedCopy!.MovePending);
            Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(Path.Combine(target, "Чужое.bin")));
            Assert.Equal(marker, File.ReadAllBytes(Path.Combine(oldFolder, RegisteredMailStore.OwnerFile)));
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.CorrectRegistration(id, Correct(d, 2)))).Status);
            Directory.Move(target, target + ".retained-test"); // Move only our synthetic canary, without deleting it.
        }
        using var restarted = new LocalJournal(data.Config); await restarted.OpenLocal();
        var loaded = await restarted.GetDocument(id); Assert.True(loaded.SharedCopy!.MovePending); Assert.Equal(target, loaded.SharedCopy.MoveTargetFolder);
        Assert.Null(await restarted.MoveSharedFolder(id, new(loaded.Version, oldFolder, target)));
        loaded = await restarted.GetDocument(id); Assert.False(loaded.SharedCopy!.RegistrationMismatch); Assert.False(loaded.SharedCopy.MovePending);
        Assert.Equal(target, loaded.SharedCopy.Folder); Assert.False(Directory.Exists(oldFolder));
        Assert.Equal(marker, File.ReadAllBytes(Path.Combine(target, RegisteredMailStore.OwnerFile)));
        Assert.Null(await restarted.RetrySharedCopy(id));
        loaded = await restarted.CorrectRegistration(id, Correct(loaded, 10, "02", keep: true));
        Assert.Null(await restarted.MoveSharedFolder(id, new(loaded.Version, target, loaded.SharedCopy!.MoveTargetFolder!)));
        loaded = await restarted.GetDocument(id);
        Assert.EndsWith(Path.Combine("2026", "02-10"), loaded.SharedCopy!.Folder);
        Assert.Equal(marker, File.ReadAllBytes(Path.Combine(loaded.SharedCopy.Folder, RegisteredMailStore.OwnerFile)));
    }

    [Fact] public async Task Migration_from_previous_release_preserves_legacy_data_blobs_audit_reservations_and_pending_incoming_move()
    {
        var data = NewData(); var id = Guid.NewGuid(); var user = Guid.NewGuid(); var file = Guid.NewGuid();
        var key = $"{id:N}/{file:N}"; var created = DateTimeOffset.UtcNow.AddDays(-1); var token = Guid.NewGuid().ToString("N");
        var incomingRoot = Path.Combine(data.Root, "Зарегистрированная почта"); var folder = Path.Combine(incomingRoot, "2024", "2");
        Directory.CreateDirectory(folder); var canary = Path.Combine(folder, "Чужое.bin"); File.WriteAllBytes(canary, [9, 8]);
        await using (var old = data.Source.CreateDbContext())
        {
            await old.GetService<IMigrator>().MigrateAsync("20261112145045_RegisteredMailMoves");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO users(id,login,full_name,password_hash,is_admin) VALUES({user},{"legacy"},{"Прежний автор"},{"opaque-hash"},1)");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO documents(id,registration_year,registration_number,registration_date,title,version,created_at,updated_at,all_users) VALUES({id},2025,3,{new DateOnly(2025, 1, 1)},{"Входящий документ"},8,{created.UtcTicks},{created.UtcTicks},0)");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO document_users(document_id,user_id) VALUES({id},{user})");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO attachments(id,document_id,file_name,storage_key,size,copy_name,copy_hash,copied_at) VALUES({file},{id},{"Старое.bin"},{key},3,{"Старое.bin"},{new string('A', 64)},{created.UtcTicks})");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO audit(actor_id,actor,action,data,document_id,registration_year,registration_number) VALUES({user},{"Прежний автор"},{"Старая история"},{"{\"Before\":null}"},{id},2025,3)");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO registered_mail_settings(id,root) VALUES(1,{incomingRoot})");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO registered_mail_folders(document_id,root,registration_year,registration_number,token,folder_ready,owner_year,owner_number,move_year,move_number,move_directory_id,move_error) VALUES({id},{incomingRoot},2024,2,{token},1,2024,2,2025,3,{"original-id"},{"Ошибка переноса"})");
        }
        var blob = Path.Combine(data.Root, "files", id.ToString("N"), file.ToString("N")); Directory.CreateDirectory(Path.GetDirectoryName(blob)!); File.WriteAllBytes(blob, [1, 2, 3]);
        using var journal = new LocalJournal(data.Config); await journal.OpenLocal(); await journal.OpenLocal();
        var d = await journal.GetDocument(id); Assert.False(d.IsOutgoing); Assert.Equal("", d.NomenclatureCode);
        Assert.Equal(3, d.Number); Assert.Equal(8, d.Version); Assert.Equal(created, d.CreatedAt); Assert.Equal("Входящий документ", d.Title);
        Assert.Equal(file, Assert.Single(d.Attachments).Id); Assert.Equal(folder, d.SharedCopy!.Folder);
        Assert.True(d.SharedCopy.MovePending); Assert.Equal(Path.Combine(incomingRoot, "2025", "3"), d.SharedCopy.MoveTargetFolder);
        Assert.Equal(new byte[] { 9, 8 }, File.ReadAllBytes(canary)); Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(blob));
        var audit = Assert.Single((await journal.History(new() { DocumentId = id })).Items);
        Assert.Equal("{\"Before\":null}", audit.Data); Assert.Equal("Прежний автор", audit.Actor); Assert.False(audit.IsOutgoing);
        await using var db = data.Source.CreateDbContext(); Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal("opaque-hash", (await db.Users.FindAsync(user))!.PasswordHash); Assert.False((await db.Documents.FindAsync(id))!.AllUsers);
        Assert.Equal(user, (await db.DocumentUsers.SingleAsync()).UserId); Assert.Equal(key, (await db.Attachments.FindAsync(file))!.StorageKey);
        var binding = (await db.RegisteredMailFolders.FindAsync(id))!; Assert.Equal(token, binding.Token); Assert.Equal("original-id", binding.MoveDirectoryId);
        Assert.Equal("Ошибка переноса", binding.MoveError); Assert.Null(binding.MoveCode); Assert.Null(binding.OwnerCode);
        Assert.Equal(3, (await db.AnnualCounters.FindAsync(2025))!.LastNumber); Assert.True(await db.RegistrationReservations.AnyAsync(r => r.Year == 2025 && r.Number == 3));
        Assert.Empty(await db.OutgoingAnnualCounters.ToListAsync());
        Assert.Equal(4, (await journal.Save(null, new() { RegistrationDate = new(2025, 1, 1) })).Number);
        Assert.Equal(1, (await journal.Save(null, Draft("07", 2025))).Number);
        await Assert.ThrowsAsync<NotSupportedException>(() => db.GetService<IMigrator>().MigrateAsync("20261112145045_RegisteredMailMoves"));
        Assert.Equal(new[] { "ok" }, await db.Database.SqlQueryRaw<string>("SELECT integrity_check AS Value FROM pragma_integrity_check").ToArrayAsync());
        Assert.Equal(0, await db.Database.SqlQueryRaw<long>("SELECT count(*) AS Value FROM pragma_foreign_key_check").SingleAsync());
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(blob));
    }
}
