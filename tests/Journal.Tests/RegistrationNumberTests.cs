using System.IO.Compression;
using Journal.Contracts;
using Journal.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class RegistrationNumberTests(SqliteFixture f)
{
    private async Task<(LocalJournal Journal, Db Source, IConfiguration Config, string Root, Guid Author)> NewData()
    {
        var root = Path.Combine(f.RunRoot, "numbers_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Database"] = source.ConnectionString, ["Storage:Root"] = Path.Combine(root, "files") }).Build();
        var journal = new LocalJournal(config); await journal.OpenLocal();
        var author = Guid.NewGuid();
        await using var db = source.CreateDbContext();
        db.Employees.Add(new() { Id = author, FullName = "Синтетический автор" }); await db.SaveChangesAsync();
        return (journal, source, config, root, author);
    }

    private static DocumentWrite Draft(string kind, Guid author, long? number = null, int year = 2300) => new()
    {
        IsOrder = kind == "order", IsTripOrder = kind == "trip",
        IsOutgoing = kind == "outgoing", NomenclatureCode = kind == "outgoing" ? "07" : "",
        IsMemo = kind is "payment" or "report", MemoType = kind is "payment" or "report" ? kind : "",
        AuthorId = kind is "payment" or "report" ? author : null,
        PaymentRecipient = kind == "payment" ? "ООО Тест" : "", AmountKopecks = kind == "payment" ? 123 : null,
        Title = kind == "report" ? "Докладная" : "", RegistrationDate = new(year, 1, 1), RegistrationNumber = number
    };

    private static Task<long> Next(LocalJournal journal, string kind, int year = 2300) =>
        journal.NextRegistrationNumber(year, outgoing: kind == "outgoing", memo: kind is "payment" or "report", order: kind == "order", tripOrder: kind == "trip");

    [Fact] public async Task Suggestions_validate_year_section_and_open_local_state_without_writing()
    {
        var data = await NewData(); using var journal = data.Journal;
        foreach (var year in new[] { 0, 1899, 10000 })
            Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.NextRegistrationNumber(year))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.NextRegistrationNumber(2300, outgoing: true, memo: true))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.NextRegistrationNumber(2300, order: true, memo: true))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.NextRegistrationNumber(2300, order: true, outgoing: true))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.NextRegistrationNumber(2300, tripOrder: true, order: true))).Status);
        using var unopened = new LocalJournal(data.Config);
        await Assert.ThrowsAsync<InvalidOperationException>(() => unopened.NextRegistrationNumber(2300));
        await using var db = data.Source.CreateDbContext();
        Assert.Empty(await db.Audit.ToListAsync()); Assert.Empty(await db.AnnualCounters.ToListAsync());
        Assert.Equal(1, await journal.NextRegistrationNumber(1900)); Assert.Equal(1, await journal.NextRegistrationNumber(9999));
    }

    [Theory]
    [InlineData("incoming")][InlineData("outgoing")][InlineData("payment")][InlineData("report")][InlineData("order")]
    [InlineData("trip")]
    public async Task Suggestions_only_read_and_skipped_numbers_remain_available_without_lowering_the_next_number(string kind)
    {
        var data = await NewData(); using var journal = data.Journal;
        Assert.Equal(1, await Next(journal, kind)); Assert.Equal(1, await Next(journal, kind));
        await using var db = data.Source.CreateDbContext();
        Assert.Empty(await db.AnnualCounters.ToListAsync()); Assert.Empty(await db.OutgoingAnnualCounters.ToListAsync()); Assert.Empty(await db.MemoAnnualCounters.ToListAsync());
        Assert.Empty(await db.RegistrationReservations.ToListAsync()); Assert.Empty(await db.OutgoingRegistrationReservations.ToListAsync()); Assert.Empty(await db.MemoRegistrationReservations.ToListAsync());
        Assert.Empty(await db.OrderAnnualCounters.ToListAsync()); Assert.Empty(await db.OrderRegistrationReservations.ToListAsync());
        Assert.Empty(await db.TripOrderAnnualCounters.ToListAsync()); Assert.Empty(await db.TripOrderRegistrationReservations.ToListAsync());
        Assert.Empty(await db.Audit.ToListAsync());
        await journal.Save(null, Draft(kind, data.Author, 9));
        Assert.Equal(10, await Next(journal, kind));
        var eleven = await journal.Save(null, Draft(kind, data.Author, 11)); Assert.Equal(11, eleven.Number);
        Assert.Equal(12, await Next(journal, kind));
        var gap = Draft(kind, data.Author, 10);
        if (kind == "outgoing") gap.NomenclatureCode = "01";
        if (kind == "payment") gap = Draft("report", data.Author, 10);
        Assert.Equal(10, (await journal.Save(null, gap)).Number);
        Assert.Equal(12, await Next(journal, kind));
        Assert.Equal(12, (await journal.Save(null, Draft(kind, data.Author))).Number); // Existing callers may still request automatic allocation.
        Assert.Equal(1, await Next(journal, kind, 2301));
        Assert.Equal(10, (await journal.Save(null, Draft(kind, data.Author, 10, 2301))).Number);
        Assert.Equal(11, await Next(journal, kind, 2301)); Assert.Equal(13, await Next(journal, kind));
        foreach (var other in new[] { "incoming", "outgoing", "report", "order", "trip" }.Where(k => k != kind &&
            !(kind == "payment" && k == "report")))
            Assert.Equal(1, await Next(journal, other));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Theory]
    [InlineData("incoming")][InlineData("outgoing")][InlineData("payment")][InlineData("report")][InlineData("order")]
    [InlineData("trip")]
    public async Task Corrections_archive_deletion_and_restart_never_release_issued_numbers_and_ordinary_save_cannot_renumber(string kind)
    {
        var data = await NewData(); using var journal = data.Journal;
        var d = await journal.Save(null, Draft(kind, data.Author, 9));
        var edit = Draft(kind, data.Author, 8); edit.Version = d.Version;
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(d.Id, edit))).Status);
        d = await journal.CorrectRegistration(d.Id, new(d.RegistrationDate, d.Year, 11, "Исправление номера", d.Version));
        foreach (var n in new long[] { 9, 11 })
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(null, Draft(kind, data.Author, n)))).Status);
        await journal.Archive(d.Id, d.Version, true);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(null, Draft(kind, data.Author, 11)))).Status);
        await journal.Delete(d.Id, d.Version + 1);
        using var restarted = new LocalJournal(data.Config); await restarted.OpenLocal();
        foreach (var n in new long[] { 9, 11 })
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => restarted.Save(null, Draft(kind, data.Author, n)))).Status);
        Assert.Equal(10, (await restarted.Save(null, Draft(kind, data.Author, 10))).Number);
        Assert.Equal(12, await Next(restarted, kind));
        Assert.Equal(4, (await restarted.History(new() { DocumentId = d.Id })).Total);
        Assert.Equal(1, (await restarted.Search(new() { IsOutgoing = d.IsOutgoing, IsMemo = d.IsMemo, IsOrder = d.IsOrder, IsTripOrder = d.IsTripOrder, Year = 2300 })).Total);
        // The original seven-calendar-date correction policy remains available after manual creation.
        var gap = Assert.Single((await restarted.Search(new() { IsOutgoing = d.IsOutgoing, IsMemo = d.IsMemo, IsOrder = d.IsOrder, IsTripOrder = d.IsTripOrder, Year = 2300 })).Items);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => restarted.CorrectRegistration(gap.Id,
            new(gap.RegistrationDate, gap.Year, 12, " ", gap.Version)))).Status);
    }

    [Theory]
    [InlineData("incoming")][InlineData("outgoing")][InlineData("payment")][InlineData("report")][InlineData("order")]
    [InlineData("trip")]
    public async Task Two_stale_suggestions_commit_exactly_one_selected_number_without_substitution_or_partial_audit(string kind)
    {
        var data = await NewData(); using var first = data.Journal;
        using var second = new LocalJournal(data.Config); await second.OpenLocal();
        await first.Save(null, Draft(kind, data.Author, 9));
        Assert.Equal(10, await Next(first, kind)); Assert.Equal(10, await Next(second, kind));
        async Task<bool> Save(LocalJournal journal, string code)
        {
            var draft = Draft(kind, data.Author, 10);
            if (draft.IsOutgoing) draft.NomenclatureCode = code;
            try { Assert.Equal(10, (await journal.Save(null, draft)).Number); return true; }
            catch (ApiError ex) when (ex.Status == 409) { return false; }
        }
        Assert.Single(await Task.WhenAll(Task.Run(() => Save(first, "01")), Task.Run(() => Save(second, "07"))), success => success);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => second.Save(null, Draft(kind, data.Author, 10)))).Status);
        var rows = (await first.Search(new() { IsOutgoing = kind == "outgoing", IsMemo = kind is "payment" or "report", IsOrder = kind == "order", IsTripOrder = kind == "trip", Year = 2300 })).Items;
        Assert.Equal(new long[] { 9, 10 }, rows.Select(r => r.Number).Order());
        Assert.Equal(2, (await first.History(new())).Total);
        Assert.Equal(11, await Next(first, kind));
    }

    [Theory]
    [InlineData("incoming")][InlineData("outgoing")][InlineData("payment")][InlineData("report")][InlineData("order")]
    [InlineData("trip")]
    public async Task Manual_creation_and_audited_correction_serialize_on_the_same_number(string kind)
    {
        var data = await NewData(); using var journal = data.Journal;
        var d = await journal.Save(null, Draft(kind, data.Author, 1));
        async Task<bool> Try(Func<Task<DocumentDetail>> action)
        {
            try { await action(); return true; }
            catch (ApiError ex) when (ex.Status == 409) { return false; }
        }
        var results = await Task.WhenAll(
            Task.Run(() => Try(() => journal.Save(null, Draft(kind, data.Author, 10)))),
            Task.Run(() => Try(() => journal.CorrectRegistration(d.Id, new(d.RegistrationDate, d.Year, 10, "Опечатка", d.Version)))));
        Assert.Single(results, success => success);
        Assert.Single((await journal.Search(new() { IsOutgoing = d.IsOutgoing, IsMemo = d.IsMemo, IsOrder = d.IsOrder, IsTripOrder = d.IsTripOrder, Year = d.Year, Number = 10 })).Items);
        Assert.Equal(11, await Next(journal, kind)); Assert.Equal(2, (await journal.History(new())).Total);
    }

    [Theory]
    [InlineData("incoming")][InlineData("outgoing")][InlineData("payment")][InlineData("report")][InlineData("order")]
    [InlineData("trip")]
    public async Task Invalid_and_SQL_duplicate_numbers_and_failed_audit_leave_counters_and_reservations_unchanged(string kind)
    {
        var data = await NewData(); using var journal = data.Journal;
        var d = await journal.Save(null, Draft(kind, data.Author, 9));
        foreach (var n in new long[] { 0, -1, long.MinValue })
            Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(null, Draft(kind, data.Author, n)))).Status);
        await using var db = data.Source.CreateDbContext();
        foreach (var n in new long[] { 0, -1, 9 })
        {
            var id = Guid.NewGuid();
            await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO documents(id,is_trip_order,is_order,is_outgoing,is_memo,nomenclature_code,memo_type,author_id,title,payment_recipient,amount_kopecks,registration_year,registration_number,registration_date)
                SELECT {id},is_trip_order,is_order,is_outgoing,is_memo,nomenclature_code,memo_type,author_id,title,payment_recipient,amount_kopecks,registration_year,{n},registration_date FROM documents WHERE id={d.Id}
                """));
        }
        Assert.Equal(10, await Next(journal, kind)); Assert.Equal(1, (await journal.History(new())).Total);
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_number_creation_audit BEFORE INSERT ON audit BEGIN SELECT RAISE(ABORT,'Synthetic audit failure'); END");
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(null, Draft(kind, data.Author, 100)))).Status);
        Assert.Equal(10, await Next(journal, kind));
        Assert.Equal(1, await db.Documents.CountAsync()); Assert.Equal(1, await db.Audit.CountAsync());
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_number_creation_audit");
        Assert.Equal(100, (await journal.Save(null, Draft(kind, data.Author, 100))).Number); // A rolled-back number was not consumed.
    }

    [Theory]
    [InlineData("incoming")][InlineData("outgoing")][InlineData("payment")][InlineData("report")][InlineData("order")]
    [InlineData("trip")]
    public async Task Exhausted_automatic_sequence_still_allows_a_real_gap_but_never_wraps_or_reuses_the_maximum(string kind)
    {
        var data = await NewData(); using var journal = data.Journal;
        Assert.Equal(long.MaxValue, (await journal.Save(null, Draft(kind, data.Author, long.MaxValue))).Number);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => Next(journal, kind))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(null, Draft(kind, data.Author)))).Status);
        Assert.Equal(10, (await journal.Save(null, Draft(kind, data.Author, 10))).Number);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => Next(journal, kind))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(null, Draft(kind, data.Author, long.MaxValue)))).Status);
    }

    [Fact] public async Task Legacy_compact_reservation_is_never_treated_as_an_unissued_gap()
    {
        var root = Path.Combine(f.RunRoot, "number_legacy_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root);
        await using (var old = source.CreateDbContext())
        {
            await old.GetService<IMigrator>().MigrateAsync("20261112102842_RegisteredMailCopies");
            await old.Database.ExecuteSqlRawAsync("INSERT INTO annual_counters(year,last_number) VALUES(2300,9)");
        }
        await source.Initialize(); var store = new DocumentStore(source);
        Assert.Equal(10, await store.NextRegistrationNumber(2300));
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => store.Save(null,
            new() { RegistrationDate = new(2300, 1, 1), RegistrationNumber = 8 }, f.Admin))).Status);
        await store.Save(null, new() { RegistrationDate = new(2300, 1, 1), RegistrationNumber = 11 }, f.Admin);
        await store.Save(null, new() { RegistrationDate = new(2300, 1, 1), RegistrationNumber = 10 }, f.Admin);
        await using var db = source.CreateDbContext();
        Assert.Equal(9, (await db.AnnualCounters.FindAsync(2300))!.ReservedThrough);
        Assert.Equal(new long[] { 10, 11 }, await db.RegistrationReservations.OrderBy(r => r.Number).Select(r => r.Number).ToArrayAsync());
        Assert.Equal(12, await store.NextRegistrationNumber(2300));
    }

    [Theory]
    [InlineData("incoming")][InlineData("outgoing")][InlineData("payment")][InlineData("report")][InlineData("order")]
    [InlineData("trip")]
    public async Task Shared_folders_and_Excel_use_the_saved_manual_identity_not_the_suggestion(string kind)
    {
        var data = await NewData(); using var journal = data.Journal;
        Assert.Equal(1, await Next(journal, kind));
        var d = await journal.Save(null, Draft(kind, data.Author, 11));
        var incomingRoot = Path.Combine(data.Root, "Зарегистрированная почта"); Directory.CreateDirectory(incomingRoot);
        await journal.SetRegisteredMailRoot(incomingRoot);
        var root = await journal.RegisteredMailRoot(d.IsOutgoing, d.IsMemo, d.IsOrder, d.IsTripOrder);
        Assert.Null(await journal.ConfirmSharedCopy(d.Id, d.Version, root));
        var loaded = await journal.GetDocument(d.Id);
        Assert.Equal(Path.Combine(root, "2300", d.IsTripOrder ? "11-л" : d.IsOutgoing ? "07-11" : "11"), loaded.SharedCopy!.Folder);
        Assert.True(Directory.Exists(loaded.SharedCopy.Folder)); Assert.False(loaded.SharedCopy.NeedsRetry);
        var file = Path.Combine(data.Root, "manual.xlsx");
        await journal.Export(new() { IsOutgoing = d.IsOutgoing, IsMemo = d.IsMemo, IsOrder = d.IsOrder, IsTripOrder = d.IsTripOrder, Year = d.Year, Number = 11 }, file);
        using var zip = ZipFile.OpenRead(file);
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        Assert.Contains($">{d.DisplayNumber}<", await reader.ReadToEndAsync());
    }

    [Fact] public async Task Backup_round_trip_keeps_sparse_reservations_high_watermarks_and_legacy_range_for_all_journals()
    {
        var data = await NewData(); using var journal = data.Journal;
        await using (var db = data.Source.CreateDbContext())
        {
            db.AnnualCounters.Add(new() { Year = 2300, LastNumber = 9, ReservedThrough = 9 }); await db.SaveChangesAsync();
        }
        var originals = new List<DocumentDetail>();
        foreach (var kind in new[] { "incoming", "outgoing", "report", "order", "trip" })
        {
            if (kind != "incoming") await journal.Save(null, Draft(kind, data.Author, 9));
            originals.Add(await journal.Save(null, Draft(kind, data.Author, 11)));
            Assert.Equal(12, await Next(journal, kind));
        }
        var history = (await journal.History(new())).Total;
        var archive = Path.Combine(data.Root, "sparse.journalbackup"); await journal.CreateBackup(archive);
        var restored = Path.Combine(data.Root, "restored"); await journal.RestoreBackup(archive, restored);
        using var copy = new LocalJournal(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Database"] = "Data Source=" + Path.Combine(restored, "journal.db"),
            ["Storage:Root"] = Path.Combine(restored, "files")
        }).Build());
        await copy.OpenLocal();
        Assert.Equal(history, (await copy.History(new())).Total);
        foreach (var d in originals) Assert.Equal(d.DisplayNumber, (await copy.GetDocument(d.Id)).DisplayNumber);
        foreach (var kind in new[] { "incoming", "outgoing", "payment", "order", "trip" })
        {
            Assert.Equal(12, await Next(copy, kind));
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => copy.Save(null, Draft(kind, data.Author, 9)))).Status);
            Assert.Equal(10, (await copy.Save(null, Draft(kind, data.Author, 10))).Number);
            Assert.Equal(12, await Next(copy, kind));
            Assert.Equal(12, (await copy.Save(null, Draft(kind, data.Author))).Number);
            Assert.Equal(12, await Next(journal, kind)); // Restoring and filling a gap never writes to the live source.
        }
        Assert.Equal(history, (await journal.History(new())).Total);
    }
}
