using System.IO.Compression;
using System.Xml.Linq;
using Journal.Contracts;
using Journal.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class SharedCopyFilterTests(SqliteFixture f)
{
    private (Db Source, IConfiguration Config, string Root) NewData()
    {
        var root = Path.Combine(f.RunRoot, "copy_filter_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Database"] = source.ConnectionString, ["Storage:Root"] = Path.Combine(root, "files") }).Build();
        return (source, config, root);
    }

    [Theory]
    [InlineData(false, null, false, false)] [InlineData(true, null, false, false)] [InlineData(false, "payment", false, false)]
    [InlineData(false, "report", false, false)] [InlineData(false, null, true, false)] [InlineData(false, null, false, true)]
    public async Task Saved_states_match_the_card_before_paging_and_export_in_every_section(bool outgoing, string? memoType, bool order, bool tripOrder)
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var employee = new Employee { FullName = "Синтетический автор" };
        var cases = new List<string> { "unconfirmed-empty", "unconfirmed-files", "ready-empty", "ready-files",
            "folder-not-ready", "last-error", "empty-last-error", "pending-file", "planned-file", "copied-file-error",
            "empty-file-error", "partial", "year-mismatch", "number-mismatch", "move-pending", "move-pending-error", "old-move-error",
            "trip-section-mismatch", "order-section-mismatch", "memo-section-mismatch" };
        if (outgoing) cases.Add("code-mismatch");
        var expected = new List<(Document Document, string State)>();
        await using (var db = data.Source.CreateDbContext())
        {
            db.Employees.Add(employee);
            foreach (var name in cases)
            {
                var d = new Document { IsTripOrder = tripOrder, IsOrder = order, IsOutgoing = outgoing, IsMemo = memoType is not null, MemoType = memoType ?? "",
                    AuthorId = memoType is null ? null : employee.Id, NomenclatureCode = outgoing ? "07" : "",
                    PaymentRecipient = memoType == "payment" ? name : "", AmountKopecks = memoType == "payment" ? 1 : null,
                    Title = memoType == "payment" ? "" : name, RegistrationYear = 2490, RegistrationNumber = expected.Count + 1,
                     RegistrationDate = new(2490, 1, 1), IsArchived = expected.Count % 2 == 1 };
                if (tripOrder && name == "partial")
                    d.Trips = [new() { DocumentId = d.Id, Position = 0, FullName = "Первый" }, new() { DocumentId = d.Id, Position = 1, FullName = "Второй" }];
                var state = name.StartsWith("unconfirmed", StringComparison.Ordinal) ? "unconfirmed"
                    : name is "ready-empty" or "ready-files" or "old-move-error" ? "completed" : "attention";
                var count = name is "unconfirmed-empty" or "ready-empty" or "folder-not-ready" or "last-error" or "empty-last-error" ? 0 : name == "partial" ? 2 : 1;
                for (var i = 0; i < count; i++)
                {
                    var a = new Attachment { DocumentId = d.Id, FileName = $"{i}.bin", StorageKey = $"{d.Id:N}/{Guid.NewGuid():N}",
                        CopiedAt = name is "unconfirmed-files" or "pending-file" or "planned-file" || name == "partial" && i == 1 ? null : DateTimeOffset.UtcNow,
                        CopyError = name == "copied-file-error" ? "Ошибка файла" : name == "empty-file-error" ? "" : null };
                    if (name == "planned-file") { a.CopyName = a.FileName; a.CopyHash = new string('A', 64); }
                    d.Attachments.Add(a);
                }
                if (state != "unconfirmed")
                    d.CopyFolder = new RegisteredMailFolder { DocumentId = d.Id,
                        IsTripOrder = name == "trip-section-mismatch" ? !tripOrder : tripOrder,
                        IsOrder = name == "order-section-mismatch" ? !order : order,
                        IsMemo = name == "memo-section-mismatch" ? !d.IsMemo : d.IsMemo,
                        Root = Path.Combine(data.Root, "never-created"), Year = name == "year-mismatch" ? 2489 : d.RegistrationYear,
                        Number = name == "number-mismatch" ? 100 : d.RegistrationNumber,
                        NomenclatureCode = name == "code-mismatch" ? "01" : d.NomenclatureCode,
                        FolderReady = name != "folder-not-ready", LastError = name == "last-error" ? "Ошибка папки" : name == "empty-last-error" ? "" : null,
                        MoveYear = name is "move-pending" or "move-pending-error" ? 2491 : null,
                        MoveNumber = name is "move-pending" or "move-pending-error" ? d.RegistrationNumber : null,
                        MoveError = name is "move-pending-error" or "old-move-error" ? "Ошибка переноса" : null };
                db.Documents.Add(d); expected.Add((d, state));
            }
            // Other sections must not leak into any state, including "all" and "unconfirmed".
            db.Documents.Add(new Document { IsOutgoing = !outgoing && memoType is null, NomenclatureCode = !outgoing && memoType is null ? "01" : "",
                RegistrationYear = 2490, RegistrationNumber = 1000, RegistrationDate = new(2490, 1, 1) });
            await db.SaveChangesAsync();
        }
        var cards = new List<DocumentDetail>();
        foreach (var (d, state) in expected)
        {
            var card = await journal.GetDocument(d.Id); cards.Add(card);
            Assert.Equal(state, card.SharedCopy is null ? "unconfirmed" : card.SharedCopy.NeedsRetry ? "attention" : "completed");
            if (card.SharedCopy is { } copy)
            {
                Assert.Equal(d.Attachments.Count, copy.Total);
                Assert.Equal(d.Attachments.Count(a => a.CopiedAt.HasValue && a.CopyError is null), copy.Copied);
                Assert.False(Directory.Exists(copy.Folder)); // Completion is saved metadata, not a live disk check.
            }
        }
        foreach (var archive in new[] { "all", "active", "archived" })
        foreach (var state in new[] { "all", "unconfirmed", "attention", "completed" })
        {
            var ids = cards.Where(d => (archive == "all" || d.IsArchived == (archive == "archived")) &&
                (state == "all" || state == (d.SharedCopy is null ? "unconfirmed" : d.SharedCopy.NeedsRetry ? "attention" : "completed")))
                .OrderBy(d => d.Number).SelectMany(d => Enumerable.Repeat(d.Id, tripOrder ? Math.Max(1, d.Trips.Count) : 1)).ToArray();
            var filter = new DocumentFilter { IsTripOrder = tripOrder, IsOrder = order, IsOutgoing = outgoing, IsMemo = memoType is not null, Archive = archive,
                SharedCopy = state, Descending = false, Page = 2, PageSize = 2 };
            var page = await journal.Search(filter);
            Assert.Equal(ids.Length, page.Total); Assert.Equal(ids.Skip(2).Take(2), page.Items.Select(d => d.Id));
            CheckStatuses(page.Items);
            Assert.Equal(2, page.PageNumber); Assert.Equal(2, page.PageSize);
            var allRows = await journal.Rows(filter);
            Assert.Equal(ids, allRows.Select(d => d.Id)); // Same all-results path used by printing.
            CheckStatuses(allRows);
            if (archive == "all")
            {
                var path = Path.Combine(data.Root, state + ".xlsx"); await journal.Export(filter, path);
                using var zip = ZipFile.OpenRead(path); using var stream = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
                XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                var rows = XDocument.Load(stream).Descendants(ns + "row").Skip(1);
                Assert.Equal(ids, rows.Select(row => Guid.Parse(row.Elements(ns + "c").Last().Value)));
            }
            filter.Page = int.MaxValue;
            var beyond = await journal.Search(filter); Assert.Empty(beyond.Items); Assert.Equal(ids.Length, beyond.Total);
        }
        await using var verify = data.Source.CreateDbContext();
        Assert.False(verify.Database.HasPendingModelChanges()); Assert.False(await verify.Audit.AnyAsync());
        Assert.False(Directory.Exists(Path.Combine(data.Root, "never-created")));

        void CheckStatuses(IEnumerable<DocumentRow> rows)
        {
            foreach (var row in rows)
            {
                var state = expected.Single(e => e.Document.Id == row.Id).State;
                Assert.Equal(state, row.SharedCopyState);
                Assert.Equal(state == "completed" ? "Завершена" : state == "attention" ? "Требует внимания" : "Не подтверждена", row.SharedCopyStatus);
            }
        }
    }

    [Theory]
    [InlineData(false, null, false)] [InlineData(true, null, false)] [InlineData(false, "payment", false)] [InlineData(false, "report", false)] [InlineData(false, null, true)]
    public async Task Filters_follow_confirmation_copying_corrections_pending_move_and_explicit_retry(bool outgoing, string? memoType, bool order)
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        await journal.SaveEmployee(null, new("Автор", true)); var author = Assert.Single(await journal.Employees()).Id;
        var parent = Path.Combine(data.Root, "Почта"); await journal.SetRegisteredMailRoot(parent);
        var root = await journal.RegisteredMailRoot(outgoing, memoType is not null, order);
        var d = await journal.Save(null, new() { IsOrder = order, IsOutgoing = outgoing, NomenclatureCode = outgoing ? "01" : "",
            IsMemo = memoType is not null, MemoType = memoType ?? "", AuthorId = memoType is null ? null : author,
            PaymentRecipient = memoType == "payment" ? "Получатель" : "", AmountKopecks = memoType == "payment" ? 1 : null,
            Title = memoType == "report" ? "Тема" : "", RegistrationDate = new(2491, 1, 1) });
        await Check("unconfirmed");
        Assert.NotNull(await journal.ConfirmSharedCopy(d.Id, d.Version, root));
        await Check("unconfirmed");
        Directory.CreateDirectory(parent);
        Assert.Null(await journal.ConfirmSharedCopy(d.Id, d.Version, root));
        await Check("completed"); Assert.Equal(0, d.SharedCopy!.Total);
        var unavailable = parent + "-offline";
        Directory.Move(parent, unavailable);
        try
        {
            Assert.NotNull(await journal.RetrySharedCopy(d.Id));
            await Check("attention"); Assert.Equal(0, d.SharedCopy!.Total); Assert.False(Directory.Exists(root));
        }
        finally { Directory.Move(unavailable, parent); }
        Assert.Null(await journal.RetrySharedCopy(d.Id));
        await Check("completed"); Assert.Equal(0, d.SharedCopy!.Copied); Assert.Equal(0, d.SharedCopy.Total);
        await using (var input = new MemoryStream([1, 2]))
            await new FileStore(data.Source, data.Config).Upload(d.Id, d.Version, "pending.bin", input, 2, journal.Actor, default);
        await Check("attention"); Assert.True(d.SharedCopy!.FolderReady); Assert.Null(d.SharedCopy.LastError);
        Assert.Null(await journal.RetrySharedCopy(d.Id)); await Check("completed");
        var original = Path.Combine(data.Root, "original.bin"); await File.WriteAllBytesAsync(original, [3, 4]);
        Assert.Null(await journal.Upload(d.Id, d.Version, original)); await Check("completed"); Assert.Equal(2, d.SharedCopy!.Copied);
        d = await journal.CorrectRegistration(d.Id, new(d.RegistrationDate.AddDays(1), d.Year, d.Number, "Только дата", d.Version));
        await Check("completed");
        d = await journal.CorrectRegistration(d.Id, new(d.RegistrationDate, d.Year, outgoing ? d.Number : d.Number + 10, "Исправление", d.Version, true)
            { NomenclatureCode = outgoing ? "07" : null });
        await Check("attention"); Assert.True(d.SharedCopy!.RegistrationMismatch);
        var request = new SharedFolderMove(d.Version, d.SharedCopy.Folder, d.SharedCopy.MoveTargetFolder!);
        Directory.CreateDirectory(request.TargetFolder);
        var canary = Path.Combine(request.TargetFolder, "foreign.bin"); await File.WriteAllBytesAsync(canary, [9]);
        Assert.NotNull(await journal.MoveSharedFolder(d.Id, request));
        await Check("attention"); Assert.True(d.SharedCopy!.MovePending); Assert.Equal(2, d.SharedCopy.Copied);
        using (var restarted = new LocalJournal(data.Config))
        {
            await restarted.OpenLocal(); Assert.True((await restarted.GetDocument(d.Id)).SharedCopy!.MovePending);
            Assert.Equal(d.Id, Assert.Single(await restarted.Rows(new() { IsOrder = order, IsOutgoing = outgoing, IsMemo = memoType is not null, SharedCopy = "attention" })).Id);
        }
        Assert.NotNull(await journal.Upload(d.Id, d.Version, original)); await Check("attention");
        Directory.Move(request.TargetFolder, request.TargetFolder + ".held-test"); // Only the new synthetic collision is relocated.
        request = request with { Version = d.Version };
        Assert.Null(await journal.MoveSharedFolder(d.Id, request));
        await Check("attention"); Assert.False(d.SharedCopy!.MovePending); Assert.False(d.SharedCopy.RegistrationMismatch);
        Assert.Equal(2, d.SharedCopy.Copied); Assert.Equal(3, d.SharedCopy.Total);
        Assert.Null(await journal.RetrySharedCopy(d.Id)); await Check("completed");
        Assert.Equal(new byte[] { 9 }, await File.ReadAllBytesAsync(Path.Combine(request.TargetFolder + ".held-test", "foreign.bin")));
        Assert.Equal(new byte[] { 3, 4 }, await File.ReadAllBytesAsync(original));

        async Task Check(string state)
        {
            d = await journal.GetDocument(d.Id);
            Assert.Equal(state, d.SharedCopy is null ? "unconfirmed" : d.SharedCopy.NeedsRetry ? "attention" : "completed");
            foreach (var mode in new[] { "all", "unconfirmed", "attention", "completed" })
            {
                var rows = await journal.Rows(new() { IsOrder = order, IsOutgoing = outgoing, IsMemo = memoType is not null, SharedCopy = mode });
                if (mode == "all" || mode == state) Assert.Equal(d.Id, Assert.Single(rows).Id); else Assert.Empty(rows);
            }
        }
    }

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("ALL")] [InlineData("failed")] [InlineData("completed ")] [InlineData("attention\0")]
    public async Task Unknown_states_are_rejected_before_search_rows_or_export(string? state)
    {
        Assert.Equal("all", new DocumentFilter().SharedCopy);
        var filter = new DocumentFilter { SharedCopy = state! };
        Assert.NotNull(Rules.Validate(filter));
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Search(filter))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Rows(filter))).Status);
        var output = Path.Combine(data.Root, "invalid.xlsx");
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Export(filter, output))).Status);
        Assert.False(File.Exists(output));
    }
}
