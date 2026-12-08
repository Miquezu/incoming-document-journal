using System.IO.Compression;
using System.Xml.Linq;
using Journal.Contracts;
using Journal.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class LocalJournalTests(SqliteFixture f)
{
    private IConfiguration NewConfiguration()
    {
        var root = Path.Combine(f.RunRoot, "desktop_" + Guid.NewGuid().ToString("N"));
        return new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Database"] = $"Data Source={Path.Combine(root, "journal.db")}", ["Storage:Root"] = Path.Combine(root, "files") }).Build();
    }

    [Fact] public async Task Opens_without_accounts_and_restart_preserves_schema_files_numbers_and_history()
    {
        var config = NewConfiguration();
        Guid id; Guid file; long number; long historyCount;
        using (var journal = new LocalJournal(config))
        {
            await journal.OpenLocal();
            await using var db = new Db(config.GetConnectionString("Database")!).CreateDbContext();
            Assert.False(await db.Users.AnyAsync()); Assert.False(await db.Sessions.AnyAsync()); Assert.False(await db.Audit.AnyAsync());
            var employee = Guid.NewGuid();
            await new DocumentStore(new Db(config.GetConnectionString("Database")!)).SaveEmployee(employee, new("Петров Ё. И.", true), true, journal.Actor);
            var document = await journal.Save(null, new() { RegistrationDate = new(2190, 5, 1), Title = "Письмо Ёлке", Employees = [new(employee, null)] });
            id = document.Id; number = document.Number;
            var input = Path.Combine(Path.GetDirectoryName(journal.DatabasePath)!, "Исходное.bin");
            await File.WriteAllBytesAsync(input, [0, 1, 255]);
            await journal.Upload(id, document.Version, input);
            document = await journal.GetDocument(id); file = Assert.Single(document.Attachments).Id;
            historyCount = await db.Audit.LongCountAsync();
            Assert.All(await db.Audit.ToListAsync(), a => Assert.Equal(journal.Actor.Id, a.ActorId));
        }
        using var restarted = new LocalJournal(config);
        await restarted.OpenLocal();
        var loaded = await restarted.GetDocument(id);
        Assert.Equal(number, loaded.Number); Assert.Equal("Письмо Ёлке", loaded.Title);
        Assert.Null(Assert.Single(loaded.Employees).TransferDate);
        var copy = Path.Combine(Path.GetDirectoryName(restarted.DatabasePath)!, "Копия.bin");
        await restarted.Download(id, file, copy);
        Assert.Equal(new byte[] { 0, 1, 255 }, await File.ReadAllBytesAsync(copy));
        await using var verify = new Db(config.GetConnectionString("Database")!).CreateDbContext();
        Assert.Equal(verify.Database.GetMigrations(), await verify.Database.GetAppliedMigrationsAsync());
        Assert.False(verify.Database.HasPendingModelChanges());
        Assert.False(await verify.Users.AnyAsync()); Assert.False(await verify.Sessions.AnyAsync());
        Assert.Equal(historyCount, await verify.Audit.LongCountAsync());
        Assert.Equal(number + 1, (await restarted.Save(null, new() { RegistrationDate = loaded.RegistrationDate })).Number);
        Assert.Equal(id, Assert.Single((await restarted.Search(new() { Year = 2190, Text = "ёлке" })).Items).Id);
    }

    [Fact] public async Task Legacy_accounts_sessions_visibility_and_history_are_preserved_but_never_limit_local_access()
    {
        var config = NewConfiguration(); var source = new Db(config.GetConnectionString("Database")!);
        await source.Initialize();
        var localId = new Guid("6de8b317-2fe0-44b0-ac12-646cd1d7f555");
        var legacy = new User { Id = localId, Login = "old-demo", FullName = "Старая тестовая запись", IsActive = false, IsAdmin = false,
            IsLocalTest = true, PasswordHash = "opaque-legacy-hash", FailedAttempts = 4, LockedUntil = DateTimeOffset.UtcNow.AddDays(1) };
        var document = new Document { RegistrationDate = new(2192, 1, 1), RegistrationYear = 2192, RegistrationNumber = 12, Title = "Существующий документ", AllUsers = false };
        var session = new Session { TokenHash = new string('A', 64), UserId = legacy.Id, ExpiresAt = DateTimeOffset.UtcNow.AddDays(-1) };
        await using (var db = source.CreateDbContext())
        {
            db.Users.Add(legacy); db.Sessions.Add(session); db.Documents.Add(document);
            db.DocumentUsers.Add(new DocumentUser { DocumentId = document.Id, UserId = legacy.Id });
            db.Audit.Add(new AuditEntry { ActorId = legacy.Id, Actor = "Прежний автор", Action = "Прежняя история", Data = "{\"legacy\":true}", DocumentId = document.Id });
            await db.SaveChangesAsync();
        }
        using (var journal = new LocalJournal(config))
        {
            await journal.OpenLocal();
            Assert.Equal(document.Title, (await journal.GetDocument(document.Id)).Title);
            Assert.Single((await journal.Search(new())).Items);
            var oldHistory = Assert.Single((await journal.History(new())).Items);
            Assert.Equal("Прежний автор", oldHistory.Actor); Assert.Equal("{\"legacy\":true}", oldHistory.Data);
            var changed = await journal.Save(document.Id, new() { RegistrationDate = document.RegistrationDate, Version = document.Version, Title = "Доступен всем локально" });
            changed = await journal.CorrectRegistration(document.Id, new(new(2192, 2, 3), 2192, 25, "Проверка локального доступа", changed.Version));
            await journal.Archive(document.Id, changed.Version, true);
            changed = await journal.GetDocument(document.Id); Assert.True(changed.IsArchived);
            await journal.Archive(document.Id, changed.Version, false);
            await journal.SaveEmployee(null, new("Новый сотрудник", true));
            var latest = (await journal.History(new() { DocumentId = document.Id })).Items.First();
            Assert.StartsWith("Локальный пользователь (local-", latest.Actor);
        }
        using var restarted = new LocalJournal(config); await restarted.OpenLocal();
        Assert.Equal("Доступен всем локально", (await restarted.GetDocument(document.Id)).Title);
        await using var verify = source.CreateDbContext();
        var kept = Assert.Single(await verify.Users.ToListAsync());
        Assert.Equal(legacy.Id, kept.Id); Assert.Equal(legacy.Login, kept.Login); Assert.Equal(legacy.FullName, kept.FullName);
        Assert.Equal(legacy.PasswordHash, kept.PasswordHash); Assert.False(kept.IsActive); Assert.False(kept.IsAdmin); Assert.True(kept.IsLocalTest);
        Assert.Equal(legacy.FailedAttempts, kept.FailedAttempts); Assert.Equal(legacy.LockedUntil, kept.LockedUntil);
        var keptSession = Assert.Single(await verify.Sessions.ToListAsync());
        Assert.Equal(session.TokenHash, keptSession.TokenHash); Assert.Equal(session.UserId, keptSession.UserId); Assert.Equal(session.ExpiresAt, keptSession.ExpiresAt);
        Assert.False((await verify.Documents.SingleAsync()).AllUsers);
        Assert.Equal(legacy.Id, (await verify.DocumentUsers.SingleAsync()).UserId);
        Assert.Contains(await verify.Audit.ToListAsync(), a => a.Actor == "Прежний автор" && a.Data == "{\"legacy\":true}");
    }

    [Fact] public async Task Concurrent_first_launches_need_no_administrator_and_do_not_create_accounts_or_sessions()
    {
        var config = NewConfiguration();
        using var first = new LocalJournal(config); using var second = new LocalJournal(config);
        await Task.WhenAll(first.OpenLocal(), second.OpenLocal());
        await first.Save(null, new()); await second.Save(null, new());
        Assert.Equal(first.Actor, second.Actor);
        await using var db = new Db(config.GetConnectionString("Database")!).CreateDbContext();
        Assert.False(await db.Users.AnyAsync()); Assert.False(await db.Sessions.AnyAsync());
        Assert.Equal(2, await db.Documents.CountAsync()); Assert.Equal(2, await db.Audit.CountAsync());
    }

    [Fact] public async Task Rows_and_excel_include_legacy_restricted_rows_and_all_filtered_rows_not_just_the_page()
    {
        var config = NewConfiguration();
        using var journal = new LocalJournal(config); await journal.OpenLocal();
        for (var i = 0; i < 3; i++) await journal.Save(null, new() { RegistrationDate = new(2191, 1, 1), Title = "Строка " + i });
        var restricted = await journal.Save(null, new() { RegistrationDate = new(2191, 1, 1), Title = "Прежняя скрытая строка" });
        await using (var db = new Db(config.GetConnectionString("Database")!).CreateDbContext())
            await db.Documents.Where(d => d.Id == restricted.Id).ExecuteUpdateAsync(u => u.SetProperty(d => d.AllUsers, false));
        using var other = new LocalJournal(config); await other.OpenLocal();
        var filter = new DocumentFilter { Year = 2191, Text = "строка", Page = 2, PageSize = 1 };
        Assert.Single((await other.Search(filter)).Items);
        Assert.Equal(4, (await other.Rows(filter)).Count);
        var path = Path.Combine(Path.GetDirectoryName(journal.DatabasePath)!, "export.xlsx");
        await other.Export(filter, path);
        using var zip = ZipFile.OpenRead(path);
        using var stream = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var sheet = XDocument.Load(stream); XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        Assert.Equal(5, sheet.Descendants(ns + "row").Count());
        Assert.Contains("Прежняя скрытая строка", sheet.ToString());
    }

    [Fact] public async Task Incoming_duplicate_check_compares_bytes_including_archive_but_not_other_journals()
    {
        using var journal = new LocalJournal(NewConfiguration());
        await journal.OpenLocal();
        var root = Path.GetDirectoryName(journal.DatabasePath)!;
        var original = Path.Combine(root, "first.bin");
        var renamed = Path.Combine(root, "second.bin");
        File.WriteAllBytes(original, [1, 0, 7]); File.WriteAllBytes(renamed, [1, 0, 7]);
        var outgoing = await journal.Save(null, new() { IsOutgoing = true, NomenclatureCode = "01", RegistrationDate = new(2026, 1, 1) });
        await journal.Upload(outgoing.Id, outgoing.Version, original);
        Assert.Null(await journal.FindIncomingDuplicate(renamed, 3, default));
        var document = await journal.Save(null, new() { RegistrationDate = new(2026, 1, 1) });
        await journal.Upload(document.Id, document.Version, original);
        await journal.Archive(document.Id, (await journal.GetDocument(document.Id)).Version, true);
        Assert.Equal(document.Id, await journal.FindIncomingDuplicate(renamed, 3, default));
        File.WriteAllBytes(renamed, [1, 0, 8]);
        Assert.Null(await journal.FindIncomingDuplicate(renamed, 3, default));
    }

    [Fact] public async Task Queue_lists_only_recorded_work_and_retries_only_the_selected_document()
    {
        var config = NewConfiguration();
        using var journal = new LocalJournal(config);
        await journal.OpenLocal();
        var root = Path.GetDirectoryName(journal.DatabasePath)!;
        var share = Directory.CreateDirectory(Path.Combine(root, "common")).FullName;
        await journal.SetRegisteredMailRoot(share);
        var file = Path.Combine(root, "sample.txt");
        await File.WriteAllTextAsync(file, "Тест");
        var pending = new List<Guid>();
        for (var i = 0; i < 2; i++)
        {
            var card = await journal.Save(null, new() { RegistrationDate = new(2026, 1, 1), Title = $"Тест {i}" });
            pending.Add(card.Id);
            await journal.Upload(card.Id, card.Version, file);
            card = await journal.GetDocument(card.Id);
            Assert.Null(await journal.ConfirmSharedCopy(card.Id, card.Version, await journal.RegisteredMailRoot()));
        }
        Assert.Empty(await journal.ReadNetworkQueue());
        await using (var db = new Db(config.GetConnectionString("Database")!).CreateDbContext())
            foreach (var id in pending)
                await db.Attachments.Where(a => a.DocumentId == id)
                    .ExecuteUpdateAsync(set => set.SetProperty(a => a.CopiedAt, (DateTimeOffset?)null));

        var before = await journal.History(new());
        var queue = await journal.ReadNetworkQueue();
        Assert.Equal(2, queue.Length);
        Assert.All(queue, row => { Assert.True(row.CanRetry); Assert.Single(row.Files); });
        Assert.Equal(before.Total, (await journal.History(new())).Total);
        Assert.Null(await journal.RetryNetworkQueue(queue[0]));
        var remaining = Assert.Single(await journal.ReadNetworkQueue());
        Assert.Equal(queue[1].Id, remaining.Id);
    }

    [Fact] public void Data_library_has_no_authentication_API_executable_entry_point_or_ASPNET_dependency()
    {
        var assembly = typeof(LocalJournal).Assembly;
        Assert.Null(assembly.EntryPoint);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), a => a.Name?.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) == true || a.Name?.Contains("Identity", StringComparison.Ordinal) == true || a.Name?.StartsWith("Npgsql", StringComparison.Ordinal) == true);
        Assert.Null(assembly.GetType("Journal.Data.IdentityStore"));
        foreach (var name in new[] { "Login", "Logout", "ChangePassword", "CreateAdministrator", "SaveUser", "Users" })
            Assert.Null(typeof(LocalJournal).GetMethod(name));
    }
}
