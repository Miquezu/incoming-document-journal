using System.Text;
using Journal.Contracts;
using Journal.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class SqliteRegressionTests(SqliteFixture f)
{
    private static DocumentWrite Draft(int year, string title = "Документ") => new() { RegistrationDate = new DateOnly(year, 5, 1), Title = title };

    [Fact] public async Task Real_Sqlite_file_uses_EF_migrations_WAL_and_foreign_keys()
    {
        await using var db = f.Source.CreateDbContext();
        Assert.Equal("Microsoft.EntityFrameworkCore.Sqlite", db.Database.ProviderName);
        Assert.Equal(new[] { "20261112061751_InitialSqlite", "20261112102842_RegisteredMailCopies", "20261112113306_RegistrationCorrections", "20261112145045_RegisteredMailMoves", "20261113091731_OutgoingDocuments", "20261113112025_MemoDocuments", "20261116085943_OrganizationOrders", "20261116104243_TripOrders", "20261119125247_CustomerOrders", "20261120081445_ProjectAttachments", "20261123122301_ProjectAttachmentDates" }, await db.Database.GetAppliedMigrationsAsync());
        Assert.False(db.Database.HasPendingModelChanges());
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "PRAGMA journal_mode";
        Assert.Equal("wal", await command.ExecuteScalarAsync());
        command.CommandText = "PRAGMA foreign_keys";
        Assert.Equal(1L, await command.ExecuteScalarAsync());
        var bytes = new byte[16];
        await using var file = new FileStream(f.Source.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        await file.ReadExactlyAsync(bytes);
        Assert.Equal("SQLite format 3\0", Encoding.ASCII.GetString(bytes));
        Assert.NotEqual(Path.Combine(Db.WorkingRoot, "journal.db"), f.Source.DatabasePath);
    }

    [Fact] public async Task Cyrillic_search_is_case_insensitive_and_percent_underscore_and_quotes_are_literal()
    {
        var write = Draft(2180, "Письмо ЁЖИК 100%_ 'цитата'");
        write.Sender = "Администрация района"; write.Content = "СОГЛАСОВАНИЕ проекта"; write.IncomingNumber = "ВХ-Я42";
        var document = await f.Documents.Save(null, write, f.Admin);
        var filters = new DocumentFilter[]
        {
            new() { Text = "ёжик" }, new() { Title = "пИСЬМО ёжик" }, new() { Sender = "АДМИНИСТРАЦИЯ" },
            new() { Content = "согласование" }, new() { IncomingNumber = "вх-я42" }, new() { Text = "100%_ 'цитата'" },
            new() { Text = "Администрация района Письмо" }
        };
        foreach (var filter in filters)
        {
            filter.Year = 2180;
            Assert.Equal(document.Id, Assert.Single((await f.Documents.Search(filter, true)).Items).Id);
        }
        Assert.Empty((await f.Documents.Search(new DocumentFilter { Year = 2180, Text = "100__" })).Items);
        Assert.Empty((await f.Documents.Search(new DocumentFilter { Year = 2180, Text = "%' OR 1=1;--" })).Items);
    }

    [Fact] public async Task Deleted_documents_remain_searchable_in_Unicode_audit_with_UTC_date_filters()
    {
        var document = await f.Documents.Save(null, Draft(2181, "Удалённое ПИСЬМО Ёлке"), f.Admin);
        await f.Documents.Archive(document.Id, document.Version, true, f.Admin);
        await f.Documents.Delete(document.Id, document.Version + 1, f.Admin);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var history = await f.Documents.History(new AuditFilter { DocumentId = document.Id, Text = "письмо ёлке", From = today, To = today });
        Assert.Equal(3, history.Total);
        Assert.Contains(history.Items, a => a.Action == "Окончательное удаление" && a.Number == document.Number && a.Data.Contains("ПИСЬМО Ёлке", StringComparison.Ordinal));
        Assert.Equal(3, (await f.Documents.History(new AuditFilter { Text = document.Id.ToString().ToLowerInvariant() })).Total);
        Assert.Empty((await f.Documents.History(new AuditFilter { DocumentId = document.Id, From = today.AddDays(1) })).Items);
        Assert.Equal(3, (await f.Documents.History(new AuditFilter { DocumentId = document.Id, To = DateOnly.MaxValue })).Total);
    }

    [Fact] public async Task Database_constraints_protect_registration_identity_links_and_append_only_audit()
    {
        var document = await f.Documents.Save(null, Draft(2182), f.Admin);
        await using var db = f.Source.CreateDbContext();
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE documents SET registration_number=registration_number+1 WHERE id={document.Id}"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE documents SET registration_year=2183 WHERE id={document.Id}"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO document_employees(document_id,employee_id) VALUES({document.Id},{Guid.NewGuid()})"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("UPDATE audit SET actor='tampered' WHERE id=(SELECT min(id) FROM audit)"));
        Assert.Equal(document.Number, (await f.Documents.Get(document.Id)).Number);
    }

    [Fact] public async Task Restart_preserves_files_history_counters_and_durable_document_deletion_queue()
    {
        var employeeId = Guid.NewGuid();
        await f.Documents.SaveEmployee(employeeId, new EmployeeWrite("Петров Ё. И.", true), true, f.Admin);
        var write = Draft(2183, "Перезапуск"); write.Employees = [new Assignment(employeeId, null)];
        var document = await f.Documents.Save(null, write, f.Admin);
        await using (var stream = new MemoryStream([1, 2, 255]))
            await f.Files.Upload(document.Id, document.Version, "Письмо № 3.bin", stream, 3, f.Admin, default);
        var source = new Db(f.ConnectionString);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:Root"] = f.StorageRoot }).Build();
        await source.Initialize();
        var documents = new DocumentStore(source); var files = new FileStore(source, config);
        document = await documents.Get(document.Id);
        var attachment = Assert.Single(document.Attachments);
        Assert.Null(Assert.Single(document.Employees).TransferDate);
        var download = await files.Download(document.Id, attachment.Id);
        Assert.Equal("Письмо № 3.bin", download.Name);
        Assert.Equal(new byte[] { 1, 2, 255 }, await File.ReadAllBytesAsync(download.Path));
        await documents.Archive(document.Id, document.Version, true, f.Admin);
        await documents.Delete(document.Id, document.Version + 1, f.Admin);
        Assert.True(File.Exists(download.Path));
        await using (var db = source.CreateDbContext())
        {
            Assert.False(await db.Attachments.AnyAsync(a => a.DocumentId == document.Id));
            Assert.False(await db.DocumentEmployees.AnyAsync(a => a.DocumentId == document.Id));
            Assert.True(await db.Employees.AnyAsync(e => e.Id == employeeId));
            Assert.True(await db.FileDeletions.AnyAsync(d => d.StorageKey == $"{document.Id:N}/{attachment.Id:N}"));
        }
        Assert.Contains((await documents.History(new AuditFilter { DocumentId = document.Id })).Items, a => a.Action == "Окончательное удаление" && a.Data.Contains(attachment.FileName, StringComparison.Ordinal));
        await new FileStore(new Db(f.ConnectionString), config).Purge(default);
        Assert.False(File.Exists(download.Path));
        Assert.Equal(document.Number + 1, (await new DocumentStore(new Db(f.ConnectionString)).Save(null, Draft(2183), f.Admin)).Number);
    }

    [Fact] public async Task Counter_exhaustion_fails_without_wrapping_reusing_or_partially_creating()
    {
        await using var db = f.Source.CreateDbContext();
        db.AnnualCounters.Add(new AnnualCounter { Year = 2184, LastNumber = long.MaxValue });
        await db.SaveChangesAsync();
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.Save(null, Draft(2184), f.Admin))).Status);
        Assert.Empty((await f.Documents.Search(new DocumentFilter { Year = 2184 })).Items);
        Assert.Equal(long.MaxValue, await db.AnnualCounters.AsNoTracking().Where(c => c.Year == 2184).Select(c => c.LastNumber).SingleAsync());
    }

    [Fact] public async Task Concurrent_edits_of_one_version_commit_only_once()
    {
        var document = await f.Documents.Save(null, Draft(2185), f.Admin);
        async Task<bool> Edit(string title)
        {
            var write = Draft(2185, title); write.Version = document.Version;
            try { await f.Documents.Save(document.Id, write, f.Admin); return true; }
            catch (ApiError error) when (error.Status == 409) { return false; }
        }
        var outcomes = await Task.WhenAll(Task.Run(() => Edit("Первое")), Task.Run(() => Edit("Второе")));
        Assert.Single(outcomes, success => success);
        Assert.Equal(2, (await f.Documents.Get(document.Id)).Version);
        Assert.Equal(2, (await f.Documents.History(new AuditFilter { DocumentId = document.Id })).Total);
    }

    [Fact] public async Task Employee_and_transfer_filters_match_the_same_assignment_and_dates_sort_null_last()
    {
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        await f.Documents.SaveEmployee(first, new EmployeeWrite("Яковлев", true), true, f.Admin);
        await f.Documents.SaveEmployee(second, new EmployeeWrite("Иванов", true), true, f.Admin);
        var date = new DateOnly(2186, 5, 2);
        var write = Draft(2186); write.Employees = [new(first, null), new(second, date)];
        var withoutDate = await f.Documents.Save(null, write, f.Admin);
        write.IncomingDate = date;
        var withDate = await f.Documents.Save(null, write, f.Admin);
        Assert.Empty((await f.Documents.Search(new DocumentFilter { Year = 2186, EmployeeId = first, TransferFrom = date })).Items);
        var matched = await f.Documents.Search(new DocumentFilter { Year = 2186, EmployeeId = second, TransferFrom = date, TransferTo = date });
        Assert.Equal(2, matched.Total);
        Assert.All(matched.Items, row => Assert.Equal("Иванов — 02.05.2186; Яковлев", row.Employees));
        Assert.All(matched.Items, row => Assert.Equal("Иванов; Яковлев", row.EmployeeNames));
        foreach (var descending in new[] { true, false })
        {
            var sorted = await f.Documents.Search(new DocumentFilter { Year = 2186, Sort = "incomingDate", Descending = descending, PageSize = 1 });
            Assert.Equal(withDate.Id, Assert.Single(sorted.Items).Id); Assert.Equal(2, sorted.Total);
            sorted = await f.Documents.Search(new DocumentFilter { Year = 2186, Sort = "incomingDate", Descending = descending, PageSize = 1, Page = 2 });
            Assert.Equal(withoutDate.Id, Assert.Single(sorted.Items).Id);
        }
        Assert.Empty((await f.Documents.Search(new DocumentFilter { Year = 2186, Page = int.MaxValue, PageSize = 200 })).Items);
        Assert.Empty((await f.Documents.History(new AuditFilter { DocumentId = withoutDate.Id, Page = int.MaxValue })).Items);
    }

    [Fact] public async Task Unknown_newer_schema_is_rejected_without_resetting_users_documents_or_history()
    {
        var source = new Db("Data Source=journal.db", Path.Combine(f.RunRoot, "future_" + Guid.NewGuid().ToString("N")));
        await source.Initialize();
        var documents = new DocumentStore(source);
        var document = await documents.Save(null, Draft(2187), f.Admin);
        await using var db = source.CreateDbContext();
        var count = await db.Audit.LongCountAsync();
        await db.Database.ExecuteSqlRawAsync("INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\",\"ProductVersion\") VALUES ('20990101000000_UnknownFutureSchema','99.0.0')");
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.Initialize());
        Assert.Equal(document.Number, (await documents.Get(document.Id)).Number);
        Assert.False(await db.Users.AnyAsync());
        Assert.Equal(count, await db.Audit.LongCountAsync());
    }

    [Fact] public async Task Empty_files_stale_file_versions_and_missing_blobs_are_handled_without_losing_metadata()
    {
        var document = await f.Documents.Save(null, Draft(2188), f.Admin);
        await using var empty = new MemoryStream([]);
        await f.Files.Upload(document.Id, document.Version, "Пустой.dat", empty, 0, f.Admin, default);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Files.Upload(document.Id, document.Version, "Устаревший.dat", empty, 0, f.Admin, default))).Status);
        var originalVersion = document.Version;
        document = await f.Documents.Get(document.Id);
        var file = Assert.Single(document.Attachments);
        Assert.Equal(0, file.Size);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Files.Delete(document.Id, file.Id, originalVersion, f.Admin))).Status);
        var download = await f.Files.Download(document.Id, file.Id);
        Assert.Empty(await File.ReadAllBytesAsync(download.Path));
        File.Move(download.Path, download.Path + ".missing-test");
        try
        {
            Assert.Equal(503, (await Assert.ThrowsAsync<ApiError>(() => f.Files.Download(document.Id, file.Id))).Status);
            Assert.Single((await f.Documents.Get(document.Id)).Attachments);
        }
        finally { File.Move(download.Path + ".missing-test", download.Path); }
        await f.Documents.Archive(document.Id, document.Version, true, f.Admin);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Files.Upload(document.Id, document.Version + 1, "Архив.dat", empty, 0, f.Admin, default))).Status);
        Assert.Empty(Directory.EnumerateFiles(f.StorageRoot, "*.part", SearchOption.AllDirectories));
    }
}
