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
public sealed class RegistrationCorrectionTests(SqliteFixture f)
{
    private static RegistrationCorrection Correction(DocumentDetail d, int year, long number, string reason = "Исправление опечатки") =>
        new(new DateOnly(year, 2, 3), year, number, reason, d.Version);

    private IConfiguration Configuration(Db source, string root) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["ConnectionStrings:Database"] = source.ConnectionString, ["Storage:Root"] = Path.Combine(root, "files") }).Build();

    [Theory]
    [InlineData(0, 23, 50, true)]
    [InlineData(1, 0, 0, true)]
    [InlineData(6, 23, 59, true)]
    [InlineData(7, 0, 0, false)]
    [InlineData(8, 12, 0, false)]
    public void Window_uses_seven_local_calendar_dates_not_168_hours(int days, int hour, int minute, bool allowed)
    {
        var created = new DateTimeOffset(new DateTime(2026, 12, 28, 23, 50, 0, DateTimeKind.Local));
        var now = new DateTimeOffset(new DateTime(2026, 12, 28, 0, 0, 0, DateTimeKind.Local).AddDays(days).AddHours(hour).AddMinutes(minute));
        Assert.Equal(allowed, Rules.CanCorrectRegistration(created.ToUniversalTime(), now.ToUniversalTime()));
        Assert.False(Rules.CanCorrectRegistration(created, created.AddTicks(-1)));
    }

    [Fact] public async Task Correction_changes_only_registration_version_and_timestamp_and_audits_old_new_actor_and_reason()
    {
        var employee = Guid.NewGuid();
        await f.Documents.SaveEmployee(employee, new("Назначенный сотрудник", true), true, f.Admin);
        var original = await f.Documents.Save(null, new() { RegistrationDate = new(2450, 5, 1), Title = "Название", Content = "Содержание",
            Sender = "Отправитель", IncomingNumber = "ВХ-1", Employees = [new(employee, null)] }, f.Admin);
        await using (var input = new MemoryStream([1, 2, 255])) await f.Files.Upload(original.Id, original.Version, "Данные.bin", input, 3, f.Admin, default);
        original = await f.Documents.Get(original.Id);
        var start = DateTimeOffset.UtcNow;
        var corrected = await f.Documents.CorrectRegistration(original.Id, Correction(original, 2451, 25, "  Ошибочный год и номер  "), f.Admin);
        Assert.Equal(2451, corrected.Year); Assert.Equal(25, corrected.Number); Assert.Equal(new DateOnly(2451, 2, 3), corrected.RegistrationDate);
        Assert.Equal(original.Version + 1, corrected.Version); Assert.Equal(original.CreatedAt, corrected.CreatedAt);
        Assert.Equal(original.Title, corrected.Title); Assert.Equal(original.Content, corrected.Content); Assert.Equal(original.Sender, corrected.Sender);
        Assert.Equal(original.IncomingNumber, corrected.IncomingNumber); Assert.Equal(original.IncomingDate, corrected.IncomingDate);
        Assert.Equal(original.Employees, corrected.Employees);
        Assert.Equal(original.Attachments, corrected.Attachments); Assert.Null(corrected.SharedCopy);
        var download = await f.Files.Download(original.Id, Assert.Single(original.Attachments).Id);
        Assert.Equal(new byte[] { 1, 2, 255 }, await File.ReadAllBytesAsync(download.Path));
        var history = await f.Documents.History(new() { DocumentId = original.Id });
        var audit = Assert.Single(history.Items, a => a.Action == "Исправление регистрации");
        Assert.InRange(audit.At, start, DateTimeOffset.UtcNow); Assert.Contains(f.Admin.Login, audit.Actor);
        using var json = JsonDocument.Parse(audit.Data);
        Assert.Equal(original.Number, json.RootElement.GetProperty("Before").GetProperty("Number").GetInt64());
        Assert.Equal(original.Year, json.RootElement.GetProperty("Before").GetProperty("Year").GetInt32());
        Assert.Equal("2450-05-01", json.RootElement.GetProperty("Before").GetProperty("RegistrationDate").GetString());
        Assert.Equal(25, json.RootElement.GetProperty("After").GetProperty("Number").GetInt64());
        Assert.Equal(2451, json.RootElement.GetProperty("After").GetProperty("Year").GetInt32());
        Assert.Equal("2451-02-03", json.RootElement.GetProperty("After").GetProperty("RegistrationDate").GetString());
        Assert.Equal("Ошибочный год и номер", json.RootElement.GetProperty("Reason").GetString());
        await using var db = f.Source.CreateDbContext();
        Assert.Equal(f.Admin.Id, (await db.Audit.SingleAsync(a => a.Id == audit.Id)).ActorId);
        Assert.Equal(1, (await db.AnnualCounters.FindAsync(2450))!.LastNumber);
        Assert.Equal(25, (await db.AnnualCounters.FindAsync(2451))!.LastNumber);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.CorrectRegistration(original.Id, Correction(corrected, original.Year, original.Number), f.Admin))).Status);
        Assert.Equal(26, (await f.Documents.Save(null, new() { RegistrationDate = new(2451, 1, 1) }, f.Admin)).Number);
        Assert.Equal(2, (await f.Documents.Save(null, new() { RegistrationDate = new(2450, 1, 1) }, f.Admin)).Number);
    }

    [Fact] public async Task Invalid_requests_and_ordinary_date_edits_do_not_change_anything()
    {
        var d = await f.Documents.Save(null, new() { RegistrationDate = new(2452, 1, 1) }, f.Admin);
        var valid = Correction(d, 2453, 10);
        var invalid = new[] { valid with { Reason = null! }, valid with { Reason = " \r\n" }, valid with { Reason = "bad\0text" },
            valid with { Reason = new string('x', 2001) }, valid with { Number = 0 }, valid with { Number = -1 }, valid with { Year = 1899 },
            valid with { Year = 10000 }, valid with { Year = 2454 }, valid with { RegistrationDate = default }, valid with { Version = 0 } };
        foreach (var request in invalid)
            Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.CorrectRegistration(d.Id, request, f.Admin))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.CorrectRegistration(d.Id,
            new(d.RegistrationDate, d.Year, d.Number, "Без изменений", d.Version), f.Admin))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.Save(d.Id,
            new() { RegistrationDate = d.RegistrationDate.AddDays(1), Version = d.Version }, f.Admin))).Status);
        await using var db = f.Source.CreateDbContext();
        Assert.False(await db.AnnualCounters.AnyAsync(c => c.Year == 2453)); Assert.False(await db.RegistrationReservations.AnyAsync(r => r.Year == 2453));
        Assert.Equal(1, (await f.Documents.History(new() { DocumentId = d.Id })).Total);
        Assert.Equal(d.RegistrationDate, (await f.Documents.Get(d.Id)).RegistrationDate);
        Assert.Equal(d.Version, (await f.Documents.Get(d.Id)).Version);
        var dateOnly = await f.Documents.CorrectRegistration(d.Id, new(d.RegistrationDate.AddDays(1), d.Year, d.Number, "Исправление дня", d.Version), f.Admin);
        Assert.Equal(d.Number, dateOnly.Number); Assert.Equal(d.Year, dateOnly.Year); Assert.Equal(d.Version + 1, dateOnly.Version);
        Assert.Equal(1, await db.RegistrationReservations.CountAsync(r => r.Year == d.Year));
    }

    [Fact] public async Task Correction_is_available_to_every_open_local_instance_without_an_account()
    {
        var root = Path.Combine(f.RunRoot, "correction_local_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root); var config = Configuration(source, root);
        using var first = new LocalJournal(config); await first.OpenLocal();
        var d = await first.Save(null, new()); var request = Correction(d, 2454, 5);
        using var second = new LocalJournal(config);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.CorrectRegistration(d.Id, request));
        await second.OpenLocal();
        var corrected = await second.CorrectRegistration(d.Id, request);
        Assert.Equal(5, corrected.Number); Assert.Equal(corrected.Version, (await first.GetDocument(d.Id)).Version);
        await using var db = source.CreateDbContext(); Assert.False(await db.Users.AnyAsync());
        Assert.Equal(first.Actor.Id, (await db.Audit.SingleAsync(a => a.Action == "Исправление регистрации")).ActorId);
    }

    [Fact] public async Task Deadline_comes_from_original_creation_not_registration_date_archive_or_last_edit()
    {
        await using var db = f.Source.CreateDbContext();
        var expired = new Document { RegistrationDate = DateOnly.FromDateTime(DateTime.Today), RegistrationYear = DateTime.Today.Year,
            RegistrationNumber = 800_000, CreatedAt = DateTimeOffset.Now.AddDays(-7), UpdatedAt = DateTimeOffset.Now };
        db.Documents.Add(expired); await db.SaveChangesAsync();
        var d = await f.Documents.Get(expired.Id);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.CorrectRegistration(d.Id, Correction(d, 2455, 1), f.Admin))).Status);
        await f.Documents.Save(d.Id, new() { RegistrationDate = d.RegistrationDate, Version = d.Version, Title = "Обычная правка после срока разрешена" }, f.Admin);
        d = await f.Documents.Get(d.Id);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.CorrectRegistration(d.Id, Correction(d, 2455, 1), f.Admin))).Status);
        var fresh = await f.Documents.Save(null, new() { RegistrationDate = new(1900, 1, 1) }, f.Admin);
        await f.Documents.Archive(fresh.Id, fresh.Version, true, f.Admin); fresh = await f.Documents.Get(fresh.Id);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.CorrectRegistration(fresh.Id, Correction(fresh, 2455, 1), f.Admin))).Status);
        await f.Documents.Archive(fresh.Id, fresh.Version, false, f.Admin); fresh = await f.Documents.Get(fresh.Id);
        fresh = await f.Documents.CorrectRegistration(fresh.Id, Correction(fresh, 2455, 1), f.Admin);
        Assert.Equal(2455, fresh.Year);
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE documents SET created_at={DateTimeOffset.UtcNow.UtcTicks} WHERE id={expired.Id}"));
    }

    [Fact] public async Task Used_numbers_remain_reserved_even_for_the_same_card_after_corrections_deletion_and_restart()
    {
        var d = await f.Documents.Save(null, new() { RegistrationDate = new(2456, 1, 1) }, f.Admin);
        var first = d.Number;
        d = await f.Documents.CorrectRegistration(d.Id, Correction(d, 2456, 10), f.Admin);
        d = await f.Documents.CorrectRegistration(d.Id, Correction(d, 2456, 5), f.Admin); // Unissued gap, not a reclaimed number.
        foreach (var number in new[] { first, 10L })
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.CorrectRegistration(d.Id, Correction(d, 2456, number), f.Admin))).Status);
        var other = await f.Documents.Save(null, new() { RegistrationDate = new(2456, 1, 1) }, f.Admin); Assert.Equal(11, other.Number);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.CorrectRegistration(other.Id, Correction(other, 2456, 5), f.Admin))).Status);
        await f.Documents.Archive(d.Id, d.Version, true, f.Admin); await f.Documents.Delete(d.Id, d.Version + 1, f.Admin);
        var restarted = new DocumentStore(new Db(f.ConnectionString));
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => restarted.CorrectRegistration(other.Id, Correction(other, 2456, 5), f.Admin))).Status);
        Assert.Equal(12, (await restarted.Save(null, new() { RegistrationDate = new(2456, 1, 1) }, f.Admin)).Number);
        await using var db = f.Source.CreateDbContext();
        Assert.Equal(new long[] { 1, 5, 10, 11, 12 }, await db.RegistrationReservations.Where(r => r.Year == 2456).OrderBy(r => r.Number).Select(r => r.Number).ToArrayAsync());
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM registration_reservations WHERE year=2456"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("UPDATE registration_reservations SET number=20 WHERE year=2456"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("UPDATE annual_counters SET last_number=1 WHERE year=2456"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM annual_counters WHERE year=2456"));
        var replacement = Guid.NewGuid();
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO documents(id,registration_year,registration_number,registration_date) VALUES({replacement},2456,5,{new DateOnly(2456, 1, 1)})"));
    }

    [Fact] public async Task Parallel_corrections_of_one_version_commit_once_and_stale_save_and_file_actions_cannot_overwrite()
    {
        var original = await f.Documents.Save(null, new() { RegistrationDate = new(2457, 1, 1), Title = "Не затирать" }, f.Admin);
        async Task<bool> Correct(long number)
        {
            try { await f.Documents.CorrectRegistration(original.Id, Correction(original, 2457, number), f.Admin); return true; }
            catch (ApiError e) when (e.Status == 409) { return false; }
        }
        var results = await Task.WhenAll(Task.Run(() => Correct(10)), Task.Run(() => Correct(20)));
        Assert.Single(results, value => value);
        var d = await f.Documents.Get(original.Id); Assert.Equal(original.Version + 1, d.Version);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.Save(d.Id, new() { RegistrationDate = original.RegistrationDate, Version = original.Version }, f.Admin))).Status);
        await using var input = new MemoryStream([1]);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Files.Upload(d.Id, original.Version, "stale.bin", input, 1, f.Admin, default))).Status);
        Assert.Equal(2, (await f.Documents.History(new() { DocumentId = d.Id })).Total);
        var loser = d.Number == 10 ? 20 : 10;
        await using var db = f.Source.CreateDbContext();
        Assert.False(await db.RegistrationReservations.AnyAsync(r => r.Year == 2457 && r.Number == loser));
        d = await f.Documents.CorrectRegistration(d.Id, Correction(d, 2457, loser), f.Admin);
        Assert.Equal(loser, d.Number); Assert.Equal("Не затирать", d.Title); Assert.Empty(d.Attachments);
    }

    [Fact] public async Task Two_documents_cannot_claim_the_same_new_number_concurrently()
    {
        var first = await f.Documents.Save(null, new() { RegistrationDate = new(2458, 1, 1) }, f.Admin);
        var second = await f.Documents.Save(null, new() { RegistrationDate = new(2458, 1, 1) }, f.Admin);
        async Task<bool> Correct(DocumentDetail d)
        {
            try { await f.Documents.CorrectRegistration(d.Id, Correction(d, 2458, 50), f.Admin); return true; }
            catch (ApiError e) when (e.Status == 409) { return false; }
        }
        Assert.Single(await Task.WhenAll(Task.Run(() => Correct(first)), Task.Run(() => Correct(second))), success => success);
        Assert.Single((await f.Documents.Search(new() { Year = 2458, Number = 50 })).Items);
        Assert.Equal(51, (await f.Documents.Save(null, new() { RegistrationDate = new(2458, 1, 1) }, f.Admin)).Number);
    }

    [Fact] public async Task Automatic_numbering_and_manual_correction_cannot_issue_the_same_number_concurrently()
    {
        var original = await f.Documents.Save(null, new() { RegistrationDate = new(2468, 1, 1) }, f.Admin);
        async Task Correct()
        {
            try { await f.Documents.CorrectRegistration(original.Id, Correction(original, 2468, 2), f.Admin); }
            catch (ApiError e) when (e.Status == 409) { }
        }
        await Task.WhenAll(Task.Run(Correct), Task.Run(() => f.Documents.Save(null, new() { RegistrationDate = new(2468, 1, 1) }, f.Admin)));
        var rows = (await f.Documents.Search(new() { Year = 2468 })).Items;
        Assert.Equal(2, rows.Count); Assert.Equal(2, rows.Select(r => r.Number).Distinct().Count());
        await using var db = f.Source.CreateDbContext();
        Assert.Equal(rows.Max(r => r.Number), (await db.AnnualCounters.FindAsync(2468))!.LastNumber);
        Assert.True(await db.RegistrationReservations.AnyAsync(r => r.Year == 2468 && r.Number == 2));
    }

    [Fact] public async Task Max_number_never_wraps_or_lowers_the_counter_after_a_downward_correction()
    {
        var d = await f.Documents.Save(null, new() { RegistrationDate = new(2459, 1, 1) }, f.Admin);
        d = await f.Documents.CorrectRegistration(d.Id, Correction(d, 2459, long.MaxValue), f.Admin);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.Save(null, new() { RegistrationDate = new(2459, 1, 1) }, f.Admin))).Status);
        d = await f.Documents.CorrectRegistration(d.Id, Correction(d, 2459, 500), f.Admin);
        await using var db = f.Source.CreateDbContext(); Assert.Equal(long.MaxValue, (await db.AnnualCounters.FindAsync(2459))!.LastNumber);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.CorrectRegistration(d.Id, Correction(d, 2459, long.MaxValue), f.Admin))).Status);
    }

    [Fact] public async Task Audit_failure_rolls_back_registration_counter_reservation_and_version()
    {
        var root = Path.Combine(f.RunRoot, "correction_rollback_" + Guid.NewGuid().ToString("N")); var source = new Db("Data Source=journal.db", root);
        await source.Initialize();
        var admin = f.Admin; var store = new DocumentStore(source);
        var d = await store.Save(null, new() { RegistrationDate = new(2460, 1, 1) }, admin);
        await using var db = source.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_correction_audit BEFORE INSERT ON audit WHEN NEW.action='Исправление регистрации' BEGIN SELECT RAISE(ABORT,'Test audit failure'); END");
        await Assert.ThrowsAsync<DbUpdateException>(() => store.CorrectRegistration(d.Id, Correction(d, 2461, 100), admin));
        Assert.Equal(d.Number, (await store.Get(d.Id)).Number); Assert.Equal(d.Year, (await store.Get(d.Id)).Year);
        Assert.Equal(d.Version, (await store.Get(d.Id)).Version);
        Assert.False(await db.AnnualCounters.AnyAsync(c => c.Year == 2461)); Assert.False(await db.RegistrationReservations.AnyAsync(r => r.Year == 2461));
        Assert.Equal(1, (await store.History(new() { DocumentId = d.Id })).Total);
    }

    [Fact] public async Task Migration_preserves_existing_data_and_reserves_deleted_and_legacy_ranges_without_expanding_them()
    {
        var root = Path.Combine(f.RunRoot, "correction_migration_" + Guid.NewGuid().ToString("N")); var source = new Db("Data Source=journal.db", root);
        var user = Guid.NewGuid(); var document = Guid.NewGuid(); var file = Guid.NewGuid(); var employee = Guid.NewGuid(); var deleted = Guid.NewGuid();
        var hash = "opaque-legacy-hash"; var created = DateTimeOffset.UtcNow.AddDays(-2); var updated = created.AddHours(1);
        var key = $"{document:N}/{file:N}"; var token = Guid.NewGuid().ToString("N");
        var share = Path.Combine(root, "Общая папка"); var folder = Path.Combine(share, "2024", "12"); Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, "canary.bin"), [9, 8]);
        await using (var old = source.CreateDbContext())
        {
            await old.GetService<IMigrator>().MigrateAsync("20261112102842_RegisteredMailCopies");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO users(id,login,full_name,password_hash,is_admin) VALUES({user},{"admin"},{"Существующий администратор"},{hash},1)");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO documents(id,registration_year,registration_number,registration_date,title,content,version,created_at,updated_at,all_users) VALUES({document},2024,12,{new DateOnly(2024, 3, 4)},{"Существующая карточка"},{"Содержание"},8,{created.UtcTicks},{updated.UtcTicks},0)");
            await old.Database.ExecuteSqlRawAsync("INSERT INTO annual_counters(year,last_number) VALUES(2024,100),(2022,9223372036854775807)");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO employees(id,full_name) VALUES({employee},{"Назначенный сотрудник"})");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO document_employees(document_id,employee_id) VALUES({document},{employee})");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO document_users(document_id,user_id) VALUES({document},{user})");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO attachments(id,document_id,file_name,storage_key,size,copy_name,copy_hash,copied_at) VALUES({file},{document},{"Старое.bin"},{key},3,{"Старое.bin"},{new string('A', 64)},{updated.UtcTicks})");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO audit(actor_id,actor,action,data,document_id,registration_year,registration_number) VALUES({user},{"Автор"},{"Прежняя история"},{"{}"},{document},2024,12)");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO audit(actor_id,actor,action,data,document_id,registration_year,registration_number) VALUES({user},{"Автор"},{"Удалённый документ"},{"{}"},{deleted},2023,9)");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO registered_mail_settings(id,root) VALUES(1,{share})");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO registered_mail_folders(document_id,root,registration_year,registration_number,token,folder_ready) VALUES({document},{share},2024,12,{token},1)");
        }
        var storage = Path.Combine(root, "files", document.ToString("N")); Directory.CreateDirectory(storage); await File.WriteAllBytesAsync(Path.Combine(storage, file.ToString("N")), [1, 2, 3]);
        using var journal = new LocalJournal(Configuration(source, root)); await journal.OpenLocal();
        var d = await journal.GetDocument(document);
        Assert.Equal(12, d.Number); Assert.Equal(2024, d.Year); Assert.Equal(8, d.Version); Assert.Equal(created, d.CreatedAt);
        Assert.Equal(new DateOnly(2024, 3, 4), d.RegistrationDate); Assert.Equal("Существующая карточка", d.Title); Assert.Equal("Содержание", d.Content);
        Assert.Equal(employee, Assert.Single(d.Employees).EmployeeId); Assert.Null(d.Employees[0].TransferDate);
        Assert.Equal(file, Assert.Single(d.Attachments).Id); Assert.Equal("Старое.bin", d.Attachments[0].CopyName);
        Assert.False(d.SharedCopy!.RegistrationMismatch); Assert.Equal(folder, d.SharedCopy.Folder); Assert.True(d.SharedCopy.FolderReady);
        Assert.Equal(new byte[] { 9, 8 }, await File.ReadAllBytesAsync(Path.Combine(folder, "canary.bin")));
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(Path.Combine(storage, file.ToString("N"))));
        await using var db = source.CreateDbContext(); Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal(user, (await db.DocumentUsers.SingleAsync()).UserId); Assert.False((await db.Documents.SingleAsync()).AllUsers);
        Assert.Equal(hash, (await db.Users.FindAsync(user))!.PasswordHash); Assert.Equal(updated, (await db.Documents.FindAsync(document))!.UpdatedAt);
        Assert.Equal(key, (await db.Attachments.FindAsync(file))!.StorageKey); Assert.Equal(token, (await db.RegisteredMailFolders.FindAsync(document))!.Token);
        Assert.Equal(100, (await db.AnnualCounters.FindAsync(2024))!.ReservedThrough); Assert.Equal(9, (await db.AnnualCounters.FindAsync(2023))!.ReservedThrough);
        Assert.Equal(long.MaxValue, (await db.AnnualCounters.FindAsync(2022))!.ReservedThrough); Assert.Equal(2, await db.RegistrationReservations.CountAsync());
        Assert.Equal(2, await db.Audit.CountAsync()); Assert.Equal("{}", (await db.Audit.SingleAsync(a => a.DocumentId == deleted)).Data);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.CorrectRegistration(document, Correction(d, 2024, 50) with { KeepExistingFolder = true }))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.CorrectRegistration(document, Correction(d, 2023, 5) with { KeepExistingFolder = true }))).Status);
        Assert.Equal(101, (await journal.Save(null, new() { RegistrationDate = new(2024, 1, 1) })).Number);
        await journal.OpenLocal(); Assert.Equal(100, (await db.AnnualCounters.AsNoTracking().SingleAsync(c => c.Year == 2024)).ReservedThrough);
        Assert.Equal(new[] { "canary.bin" }, Directory.GetFiles(folder).Select(Path.GetFileName));
    }
}
