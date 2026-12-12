using System.Text.Json;
using Journal.Contracts;
using Journal.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class SqliteTests(SqliteFixture f)
{
    private static DocumentWrite Draft(int year, string title = "Документ") => new() { RegistrationDate = new DateOnly(year, 5, 1), Title = title };
    private static void AssertOptionalFieldsEmpty(DocumentDetail document)
    {
        Assert.True(document.Number > 0);
        Assert.Equal(document.RegistrationDate.Year, document.Year);
        Assert.Empty(document.Title); Assert.Empty(document.Sender); Assert.Empty(document.IncomingNumber); Assert.Empty(document.Content);
        Assert.Null(document.IncomingDate); Assert.Empty(document.Employees); Assert.Empty(document.Attachments);
    }

    [Fact] public async Task Optional_fields_can_be_omitted_and_cleared_without_losing_registration_or_history()
    {
        var date = new DateOnly(2110, 5, 1);
        var document = await f.Documents.Save(null, new DocumentWrite { RegistrationDate = date }, f.Admin);
        AssertOptionalFieldsEmpty(document);
        var employee = Guid.NewGuid();
        await f.Documents.SaveEmployee(employee, new EmployeeWrite("Сотрудник", true), true, f.Admin);
        document = await f.Documents.Save(document.Id, new DocumentWrite { RegistrationDate = date, Version = document.Version,
            Title = "Название", Sender = "Отправитель", Content = "Содержание", IncomingNumber = "123", IncomingDate = date,
            Employees = [new Assignment(employee, date)] }, f.Admin);
        var number = document.Number;
        document = await f.Documents.Save(document.Id, new DocumentWrite { RegistrationDate = date, Version = document.Version,
            Title = null, Sender = null, IncomingNumber = null, Content = null }, f.Admin);
        AssertOptionalFieldsEmpty(await f.Documents.Get(document.Id));
        Assert.Equal(number, document.Number); Assert.Equal(date, document.RegistrationDate);
        var row = Assert.Single((await f.Documents.Search(new DocumentFilter { Year = date.Year }, true)).Items);
        Assert.Empty(row.Title); Assert.Empty(row.Sender); Assert.Empty(row.Content); Assert.Empty(row.Employees);
        var history = await f.Documents.History(new AuditFilter { DocumentId = document.Id });
        Assert.Equal(3, history.Total);
        using var data = JsonDocument.Parse(history.Items[0].Data);
        Assert.Equal("Название", data.RootElement.GetProperty("Before").GetProperty("Title").GetString());
        Assert.Equal("", data.RootElement.GetProperty("After").GetProperty("Title").GetString());
    }

    [Fact] public async Task Existing_EF_schema_preserves_optional_defaults_rows_counters_and_audit_on_restart()
    {
        var date = new DateOnly(2111, 5, 1);
        var original = await f.Documents.Save(null, new DocumentWrite { RegistrationDate = date, Title = "Существующее название" }, f.Admin);
        var history = await f.Documents.History(new AuditFilter { DocumentId = original.Id });
        await using var db = f.Source.CreateDbContext();
        Assert.Equal(db.Database.GetMigrations(), await db.Database.GetAppliedMigrationsAsync());
        await f.Source.Initialize();
        await f.Source.Initialize();
        Assert.Equal("Существующее название", (await f.Documents.Get(original.Id)).Title);
        Assert.Equal(history.Items, (await f.Documents.History(new AuditFilter { DocumentId = original.Id })).Items);
        Assert.Equal(original.Number, await db.AnnualCounters.Where(c => c.Year == date.Year).Select(c => c.LastNumber).SingleAsync());
        Assert.Equal(2, await db.Database.SqlQueryRaw<long>("""
            SELECT count(*) AS Value FROM pragma_table_info('documents')
            WHERE name IN ('registration_date','registration_number') AND "notnull"=1
            """).SingleAsync());
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var id = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO documents(id,registration_year,registration_number,registration_date) VALUES({id},{date.Year},{original.Number + 1},{date})");
            var empty = await db.Documents.AsNoTracking().SingleAsync(d => d.Id == id);
            Assert.Empty(empty.Title); Assert.Empty(empty.Sender); Assert.Empty(empty.IncomingNumber); Assert.Empty(empty.Content);
            Assert.Null(empty.IncomingDate);
            await tx.RollbackAsync();
        }
        var next = await f.Documents.Save(null, new DocumentWrite { RegistrationDate = date }, f.Admin);
        Assert.Equal(original.Number + 1, next.Number);
    }

    [Fact] public async Task Parallel_numbers_are_unique_ordered_and_never_reused_after_all_documents_are_deleted()
    {
        var tasks = Enumerable.Range(0, 40).Select(i => Task.Run(() => f.Documents.Save(null, Draft(2100, $"Параллельный {i}"), f.Admin)));
        var documents = await Task.WhenAll(tasks);
        Assert.Equal(Enumerable.Range(1, 40).Select(n => (long)n), documents.Select(d => d.Number).Order());
        Assert.Equal(1, (await f.Documents.Save(null, Draft(2101), f.Admin)).Number);
        foreach (var document in documents)
        {
            await f.Documents.Archive(document.Id, document.Version, true, f.Admin);
            await f.Documents.Delete(document.Id, document.Version + 1, f.Admin);
        }
        Assert.Equal(41, (await f.Documents.Save(null, Draft(2100), f.Admin)).Number);
        var history = await f.Documents.History(new AuditFilter { DocumentId = documents[0].Id });
        Assert.Equal(3, history.Total); Assert.Contains(history.Items, a => a.Action == "Окончательное удаление" && a.Number == documents[0].Number);
    }

    [Fact] public async Task Failed_transaction_does_not_partially_save_a_document_or_counter()
    {
        var invalid = Draft(2102); invalid.Employees = [new Assignment(Guid.NewGuid(), null)];
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.Save(null, invalid, f.Admin))).Status);
        Assert.Equal(0, (await f.Documents.Search(new DocumentFilter { Year = 2102 })).Total);
        Assert.Equal(1, (await f.Documents.Save(null, Draft(2102), f.Admin)).Number);
    }

    [Fact] public async Task Year_cannot_change_and_stale_edits_cannot_overwrite_newer_data()
    {
        var document = await f.Documents.Save(null, Draft(2103), f.Admin);
        var nextYear = Draft(2104); nextYear.Version = document.Version;
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.Save(document.Id, nextYear, f.Admin))).Status);
        var update = Draft(2103, "Новое название"); update.Version = document.Version;
        var saved = await f.Documents.Save(document.Id, update, f.Admin);
        Assert.Equal(2, saved.Version);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.Save(document.Id, update, f.Admin))).Status);
        Assert.Equal("Новое название", (await f.Documents.Get(document.Id)).Title);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.Delete(document.Id, saved.Version, f.Admin))).Status);
    }

    [Fact] public async Task Local_files_are_accessible_and_file_deletion_is_queued_without_bypassing_size_limits()
    {
        var document = await f.Documents.Save(null, Draft(2105), f.Admin);
        await using (var content = new MemoryStream([0, 1, 2, 255]))
            await f.Files.Upload(document.Id, document.Version, "Данные.bin", content, 4, f.Admin, default);
        document = await f.Documents.Get(document.Id);
        var attachment = Assert.Single(document.Attachments);
        Assert.Equal(1, (await f.Documents.Search(new DocumentFilter { Year = 2105 }, true)).Total);
        var download = await f.Files.Download(document.Id, attachment.Id);
        Assert.Equal(new byte[] { 0, 1, 2, 255 }, await File.ReadAllBytesAsync(download.Path));
        await f.Files.Delete(document.Id, attachment.Id, document.Version, f.Admin);
        Assert.Empty((await f.Documents.Get(document.Id)).Attachments);
        var history = await f.Documents.History(new() { DocumentId = document.Id });
        Assert.Equal(3, history.Total);
        foreach (var row in history.Items.Take(2))
        {
            using var json = JsonDocument.Parse(row.Data);
            Assert.Equal(attachment.Id, json.RootElement.GetProperty("FileId").GetGuid());
            Assert.Equal("Данные.bin", json.RootElement.GetProperty("FileName").GetString());
            Assert.Equal(4, json.RootElement.GetProperty("Size").GetInt64());
            Assert.False(json.RootElement.TryGetProperty("Before", out _));
            Assert.False(json.RootElement.TryGetProperty("After", out _));
        }
        Assert.True(File.Exists(download.Path));
        await f.Files.Purge(default);
        Assert.False(File.Exists(download.Path));
        await using var tooBig = new MemoryStream(new byte[1025]);
        Assert.Equal(413, (await Assert.ThrowsAsync<ApiError>(() => f.Files.Upload(document.Id, document.Version + 1, "large.bin", tooBig, null, f.Admin, default))).Status);
    }

    [Theory][InlineData(true)][InlineData(false)]
    public async Task Lost_upload_acknowledgement_checks_committed_metadata_and_keeps_the_blob(bool committed)
    {
        var document = await f.Documents.Save(null, Draft(2197), f.Admin);
        using var content = new MemoryStream([0, 1, 2]);
        var directory = Path.Combine(f.StorageRoot, document.Id.ToString("N"));
        byte[]? visibleAtCommit = null;
        var upload = f.Files.Upload(document.Id, document.Version, "Файл.bin", content, 3, f.Admin, default, async tx =>
        {
            if (committed)
            {
                await tx.CommitAsync();
                visibleAtCommit = File.ReadAllBytes(Directory.GetFiles(directory).Single());
            }
            throw new IOException("lost acknowledgement");
        });
        if (committed)
        {
            await upload;
            Assert.Equal(content.ToArray(), visibleAtCommit);
        }
        else Assert.Equal(503, (await Assert.ThrowsAsync<ApiError>(() => upload)).Status);
        var path = Assert.Single(Directory.GetFiles(directory));
        Assert.Equal(content.ToArray(), File.ReadAllBytes(path));
        var current = await f.Documents.Get(document.Id);
        Assert.Equal(committed ? 1 : 0, current.Attachments.Count);
        Assert.Equal(document.Version + (committed ? 1 : 0), current.Version);
        Assert.Equal(current.Version, (await f.Documents.History(new() { DocumentId = document.Id })).Total);
    }

    [Fact] public async Task Rejected_attachment_discards_only_its_stage()
    {
        var document = await f.Documents.Save(null, Draft(2198), f.Admin);
        using var content = new MemoryStream([1]);
        await Assert.ThrowsAsync<IOException>(() => f.Files.Upload(document.Id, document.Version, "Файл.bin", content, 2, f.Admin, default));
        Assert.Empty(Directory.GetFiles(Path.Combine(f.StorageRoot, document.Id.ToString("N"))));
        Assert.Equal(document.Version, (await f.Documents.Get(document.Id)).Version);
    }

    [Fact] public async Task Assignments_support_null_dates_and_inactive_employees_remain_in_old_documents()
    {
        var id = Guid.NewGuid();
        await f.Documents.SaveEmployee(id, new EmployeeWrite("Иванов И. И.", true), true, f.Admin);
        var value = Draft(2106); value.Employees = [new Assignment(id, null)];
        var document = await f.Documents.Save(null, value, f.Admin);
        Assert.Null(Assert.Single(document.Employees).TransferDate);
        await f.Documents.SaveEmployee(id, new EmployeeWrite("Иванов И. И.", false), false, f.Admin);
        value.Version = document.Version;
        await f.Documents.Save(document.Id, value, f.Admin);
        var results = await f.Documents.Search(new DocumentFilter { Year = 2106, EmployeeId = id });
        Assert.Contains("Иванов", Assert.Single(results.Items).Employees);
        var newer = Draft(2106); newer.Employees = value.Employees;
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => f.Documents.Save(null, newer, f.Admin))).Status);
    }

    [Fact] public async Task One_hundred_failed_deletions_do_not_starve_a_later_file()
    {
        var document = Guid.NewGuid().ToString("N");
        var blocked = Enumerable.Range(0, 100).Select(_ => document + "/" + Guid.NewGuid().ToString("N")).ToArray();
        var ready = document + "/" + Guid.NewGuid().ToString("N");
        var queued = DateTimeOffset.UtcNow.AddDays(-1);
        await using var db = f.Source.CreateDbContext();
        try
        {
            foreach (var key in blocked)
            {
                // A directory at a blob path reliably fails File.Delete on Windows and Unix, without changing ACLs.
                Directory.CreateDirectory(Path.Combine(f.StorageRoot, key.Replace('/', Path.DirectorySeparatorChar)));
                db.FileDeletions.Add(new FileDeletion { StorageKey = key, QueuedAt = queued });
            }
            var readyPath = Path.Combine(f.StorageRoot, ready.Replace('/', Path.DirectorySeparatorChar));
            await File.WriteAllBytesAsync(readyPath, [1, 2, 3]);
            db.FileDeletions.Add(new FileDeletion { StorageKey = ready, QueuedAt = queued.AddSeconds(1) });
            await db.SaveChangesAsync();
            await f.Files.Purge(default);
            Assert.True(File.Exists(readyPath));
            Assert.Equal(100, await db.FileDeletions.CountAsync(d => blocked.Contains(d.StorageKey) && d.LastError != null));
            await f.Files.Purge(default);
            Assert.False(File.Exists(readyPath));
            Assert.Equal(100, await db.FileDeletions.CountAsync(d => blocked.Contains(d.StorageKey)));
        }
        finally
        {
            var keys = blocked.Append(ready).ToArray();
            await db.FileDeletions.Where(d => keys.Contains(d.StorageKey)).ExecuteDeleteAsync();
        }
    }

    [Fact] public async Task Audit_cannot_be_deleted()
    {
        await f.Documents.Save(null, Draft(2112), f.Admin);
        await using var db = f.Source.CreateDbContext();
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM audit WHERE id=(SELECT min(id) FROM audit)"));
    }

    [Fact] public async Task Local_instances_have_full_access_but_validation_archive_and_version_rules_still_apply()
    {
        var config = new ConfigurationBuilder().AddConfiguration(f.Configuration)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Database"] = f.ConnectionString }).Build();
        using var anonymous = new LocalJournal(config);
        await Assert.ThrowsAsync<InvalidOperationException>(() => anonymous.Search(new()));
        using var admin = new LocalJournal(config); using var reader = new LocalJournal(config);
        await admin.OpenLocal(); await reader.OpenLocal();
        var document = await reader.Save(null, Draft(2107));
        Assert.NotEmpty((await reader.History(new())).Items);
        Assert.Equal(document.Id, (await admin.GetDocument(document.Id)).Id);
        var destination = Path.Combine(f.RunRoot, "reader-copy.bin");
        Assert.Equal(404, (await Assert.ThrowsAsync<ApiError>(() => reader.Download(document.Id, Guid.NewGuid(), destination))).Status);
        Assert.Single((await reader.Search(new() { Year = 2107 })).Items);
        Assert.Single(await reader.Rows(new() { Year = 2107 }));
        await reader.Export(new() { Year = 2107 }, Path.Combine(f.RunRoot, "local-export.xlsx"));
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => admin.Search(new() { Sort = "unknown" }))).Status);
        foreach (var invalid in new DocumentWrite[] { new() { Employees = null! }, new() { RegistrationDate = default }, new() { Content = "bad\0text" } })
            Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => admin.Save(null, invalid))).Status);
        var minimal = await admin.Save(null, new() { RegistrationDate = new(2109, 5, 1) });
        AssertOptionalFieldsEmpty(minimal);
        var cleared = await admin.Save(minimal.Id, new() { RegistrationDate = minimal.RegistrationDate, Version = minimal.Version,
            Title = null, Sender = null, Content = null, IncomingNumber = null });
        AssertOptionalFieldsEmpty(await reader.GetDocument(cleared.Id)); Assert.Equal(minimal.Number, cleared.Number);
        var today = await admin.Save(null, new());
        AssertOptionalFieldsEmpty(today); Assert.Equal(DateOnly.FromDateTime(DateTime.Today), today.RegistrationDate);
        var shared = await admin.Save(null, Draft(2108, "Общедоступный"));
        var upload = Path.Combine(f.RunRoot, "test.bin"); await File.WriteAllBytesAsync(upload, [4, 5, 6]);
        await admin.Upload(shared.Id, shared.Version, upload);
        shared = await admin.GetDocument(shared.Id);
        var file = Assert.Single(shared.Attachments);
        await reader.Download(shared.Id, file.Id, destination);
        Assert.Equal(new byte[] { 4, 5, 6 }, await File.ReadAllBytesAsync(destination));
        await reader.DeleteFile(shared.Id, file.Id, shared.Version);
        shared = await admin.GetDocument(shared.Id);
        await reader.Upload(shared.Id, shared.Version, upload);
        shared = await reader.GetDocument(shared.Id);
        await reader.Archive(shared.Id, shared.Version, true);
        shared = await admin.GetDocument(shared.Id); Assert.True(shared.IsArchived);
        Assert.Empty((await reader.Search(new() { Year = 2108 })).Items);
        Assert.Single((await reader.Search(new() { Year = 2108, Archive = "archived" })).Items);
        await admin.Archive(shared.Id, shared.Version, false);
        shared = await admin.GetDocument(shared.Id); Assert.False(shared.IsArchived);
        await admin.Archive(shared.Id, shared.Version, true);
        await admin.Delete(shared.Id, shared.Version + 1);
        Assert.Equal(404, (await Assert.ThrowsAsync<ApiError>(() => admin.GetDocument(shared.Id))).Status);
        Assert.Contains((await admin.History(new() { DocumentId = shared.Id })).Items, a => a.Action == "Окончательное удаление");
    }
}
