using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Journal.Contracts;
using Journal.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class AuditRegressionTests(SqliteFixture f)
{
    private (Db Source, IConfiguration Config, string Root) NewData()
    {
        var root = Path.Combine(f.RunRoot, "audit_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Database"] = source.ConnectionString, ["Storage:Root"] = Path.Combine(root, "files") }).Build();
        return (source, config, root);
    }

    private static async Task<DocumentDetail> Save(LocalJournal journal, string kind)
    {
        Guid? author = null;
        if (kind == "memo")
        {
            await journal.SaveEmployee(null, new("Синтетический автор", true));
            author = (await journal.Employees()).Single().Id;
        }
        return await journal.Save(null, new() { RegistrationDate = new(2480, 1, 1), IsOrder = kind == "order", IsOutgoing = kind == "outgoing",
            NomenclatureCode = kind == "outgoing" ? "01" : "", IsMemo = kind == "memo",
            MemoType = kind == "memo" ? "report" : "", AuthorId = author, Title = "Синтетический документ" });
    }

    private async Task<(LocalJournal Journal, Db Source, IConfiguration Config, string Root, string Incoming, DocumentDetail Document, SharedFolderMove Request)> OfflinePlan(string kind, bool sameYear = false)
    {
        var data = NewData(); var incoming = Path.Combine(data.Root, "Ресурс", "Зарегистрированная почта");
        var journal = new LocalJournal(data.Config);
        await journal.OpenLocal(); await journal.SetRegisteredMailRoot(Path.GetDirectoryName(incoming)!);
        var d = await Save(journal, kind);
        var file = Path.Combine(data.Root, "synthetic.bin"); File.WriteAllBytes(file, [1, 2, 255]);
        await journal.Upload(d.Id, d.Version, file); d = await journal.GetDocument(d.Id);
        var copyRoot = await journal.RegisteredMailRoot(d.IsOutgoing, d.IsMemo, d.IsOrder);
        await using (var db = data.Source.CreateDbContext())
        {
            // Represent an old intent left without a verified canonical root.
            db.RegisteredMailFolders.Add(new()
            {
                DocumentId = d.Id, Root = copyRoot, SiblingSourceRoot = Path.GetDirectoryName(incoming),
                Year = d.Year, Number = d.Number, NomenclatureCode = d.NomenclatureCode, IsMemo = d.IsMemo, IsOrder = d.IsOrder
            });
            await db.SaveChangesAsync();
        }
        var year = sameYear ? 2480 : 2481;
        d = await journal.CorrectRegistration(d.Id, new(new(year, 2, 3), year, 25, "Исправление до первого копирования", d.Version, true)
            { NomenclatureCode = d.IsOutgoing ? "07" : null });
        return (journal, data.Source, data.Config, data.Root, incoming, d, new(d.Version, d.SharedCopy!.Folder, d.SharedCopy.MoveTargetFolder!));
    }

    private static async Task<byte[]> ExpectedOwner(Db source, Guid id)
    {
        await using var db = source.CreateDbContext();
        var plan = (await db.RegisteredMailFolders.FindAsync(id))!;
        var prefix = plan.IsOrder ? "DocumentJournal/order/1" : plan.IsMemo ? "DocumentJournal/memo/1" : plan.NomenclatureCode.Length != 0 ? "DocumentJournal/outgoing/1" : "DocumentJournal/1";
        var registration = plan.NomenclatureCode.Length != 0 ? $"{plan.Year}/{plan.NomenclatureCode}/{plan.Number}" : $"{plan.Year}/{plan.Number}";
        return Encoding.UTF8.GetBytes($"{prefix}\n{plan.Token}\n{id:D}\n{registration}\n");
    }

    [Fact] public async Task Migration_lock_has_a_bounded_wait_and_is_not_removed_by_a_waiter()
    {
        var data = NewData(); await data.Source.Initialize();
        await using var db = data.Source.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""INSERT INTO "__EFMigrationsLock" ("Id", "Timestamp") VALUES (1, 'synthetic-owner')""");
        var starting = Task.Run(data.Source.Initialize);
        var elapsed = Stopwatch.StartNew();
        try
        {
            var error = await Assert.ThrowsAsync<TimeoutException>(() => starting.WaitAsync(TimeSpan.FromSeconds(35)));
            Assert.True(starting.IsFaulted, "Initialization itself must stop, not just its caller's wait.");
            Assert.Contains("__EFMigrationsLock", error.Message);
            Assert.Contains(data.Source.DatabasePath, error.Message);
            Assert.Contains("администратор", error.Message);
            Assert.InRange(elapsed.Elapsed.TotalSeconds, 0, 35);
            Assert.Equal("synthetic-owner", await db.Database.SqlQueryRaw<string>("""SELECT "Timestamp" AS Value FROM "__EFMigrationsLock" WHERE "Id"=1""").SingleAsync());
        }
        finally
        {
            // Release only the lock inserted by this isolated test, never an application/working database lock.
            await db.Database.ExecuteSqlRawAsync("""DELETE FROM "__EFMigrationsLock" WHERE "Timestamp"='synthetic-owner'""");
            try { await starting.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) when (starting.IsFaulted) { }
        }
        await data.Source.Initialize();
    }

    [Fact] public async Task Migration_waiter_can_continue_when_the_active_owner_releases_its_own_lock()
    {
        var data = NewData(); await data.Source.Initialize();
        await using var db = data.Source.CreateDbContext();
        var owner = await db.GetService<IHistoryRepository>().AcquireDatabaseLockAsync();
        var starting = Task.Run(data.Source.Initialize);
        try
        {
            await Task.Delay(200);
            Assert.False(starting.IsCompleted);
            Assert.Equal(1, await db.Database.SqlQueryRaw<long>("""SELECT count(*) AS Value FROM "__EFMigrationsLock" """).SingleAsync());
        }
        finally { await owner.DisposeAsync(); }
        await starting.WaitAsync(TimeSpan.FromSeconds(10));
        await data.Source.Initialize();
    }

    [Fact] public async Task Migration_deadline_after_acquisition_must_not_leave_its_own_lock()
    {
        var data = NewData();
        await using var db = data.Source.CreateDbContext();
        string? ownedTimestamp = null;
        using var acquired = new OnMigrationLock(data.Source.DatabasePath, () =>
        {
            ownedTimestamp = db.Database.SqlQueryRaw<string>("""SELECT "Timestamp" AS Value FROM "__EFMigrationsLock" WHERE "Id"=1""").Single();
            Thread.Sleep(TimeSpan.FromMilliseconds(1200)); // Expire acquisition's budget before history creation and real migrations.
        });
        Exception? error;
        long remaining;
        try
        {
            error = await Record.ExceptionAsync(() => data.Source.Initialize(TimeSpan.FromSeconds(1)));
            remaining = await db.Database.SqlQueryRaw<long>("""SELECT count(*) AS Value FROM "__EFMigrationsLock" """).SingleAsync();
        }
        finally
        {
            // Only the lock acquired in this synthetic database during this test can be released here.
            if (ownedTimestamp is not null)
                await db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM "__EFMigrationsLock" WHERE "Id"=1 AND "Timestamp"={ownedTimestamp}""");
        }
        Assert.True(acquired.Observed);
        Assert.True(remaining == 0, $"Initialization left its own lock after acquisition: {error}");
        Assert.Null(error);
        Assert.Equal(db.Database.GetMigrations(), await db.Database.GetAppliedMigrationsAsync());
        await data.Source.Initialize(TimeSpan.FromSeconds(1));
    }

    [Theory][InlineData("incoming")][InlineData("outgoing")][InlineData("memo")][InlineData("order")]
    public async Task Stage_with_a_captured_ID_is_not_a_substitute_for_a_missing_original(string kind)
    {
        var data = await OfflinePlan(kind); using var journal = data.Journal;
        var id = data.Document.Id; var request = data.Request;
        Assert.NotNull(await journal.MoveSharedFolder(id, request));
        Directory.CreateDirectory(data.Incoming);
        var stage = Path.Combine(Path.GetDirectoryName(request.TargetFolder)!, ".documentjournal-move-" + id.ToString("N"));
        Directory.CreateDirectory(stage);
        var owner = await ExpectedOwner(data.Source, id);
        File.WriteAllBytes(Path.Combine(stage, RegisteredMailStore.OwnerFile), owner);
        File.WriteAllBytes(Path.Combine(stage, "foreign.bin"), [9, 8, 7]);
        await using (var db = data.Source.CreateDbContext())
        {
            var plan = (await db.RegisteredMailFolders.FindAsync(id))!;
            using var root = new SaveDestination(Path.Combine(plan.Root, ".documentjournal-probe"), data.Source.DatabasePath, Path.Combine(data.Root, "files"), allowNetwork: true);
            using var candidate = new SaveDestination(stage, data.Source.DatabasePath, Path.Combine(data.Root, "files"), allowNetwork: true, directoryTarget: true);
            using var directory = candidate.OpenDirectoryForMove()!;
            plan.ResolvedRoot = Path.GetDirectoryName(root.Path);
            plan.MoveDirectoryId = SaveDestination.DirectoryIdentity(directory); // State obtainable by capturing a substituted stage.
            await db.SaveChangesAsync();
        }
        var warning = await journal.MoveSharedFolder(id, request);
        Assert.NotNull(warning);
        Assert.False(Directory.Exists(request.TargetFolder)); Assert.False(Directory.Exists(request.SourceFolder));
        Assert.Equal(owner, File.ReadAllBytes(Path.Combine(stage, RegisteredMailStore.OwnerFile)));
        Assert.Equal(new byte[] { 9, 8, 7 }, File.ReadAllBytes(Path.Combine(stage, "foreign.bin")));
        Assert.True((await journal.GetDocument(id)).SharedCopy!.MovePending);
    }

    [Theory]
    [InlineData("incoming", false)][InlineData("outgoing", false)][InlineData("memo", false)]
    [InlineData("incoming", true)][InlineData("outgoing", true)][InlineData("memo", true)]
    [InlineData("order", false)][InlineData("order", true)]
    public async Task Never_created_offline_folder_stays_pending_without_creating_or_claiming_paths_after_restart(string kind, bool sameYear)
    {
        var data = await OfflinePlan(kind, sameYear); var id = data.Document.Id; var request = data.Request;
        using (var journal = data.Journal)
        {
            Assert.NotNull(await journal.MoveSharedFolder(id, request)); Assert.False(Directory.Exists(data.Incoming));
        }
        using var restarted = new LocalJournal(data.Config); await restarted.OpenLocal();
        var loaded = await restarted.GetDocument(id); Assert.True(loaded.SharedCopy!.MovePending);
        await using (var check = data.Source.CreateDbContext())
            Assert.Null((await check.RegisteredMailFolders.FindAsync(id))!.ResolvedRoot);
        Directory.CreateDirectory(data.Incoming);
        var resource = Path.GetDirectoryName(data.Incoming)!;
        var before = Directory.GetFileSystemEntries(resource, "*", SearchOption.AllDirectories).Order().ToArray();
        Assert.False(Directory.Exists(request.TargetFolder)); Assert.False(Directory.Exists(request.SourceFolder));
        var warning = await restarted.MoveSharedFolder(id, request);
        Assert.Contains("не поддерживается", warning); Assert.Contains("администратор", warning);
        loaded = await restarted.GetDocument(id);
        Assert.True(loaded.SharedCopy!.MovePending); Assert.True(loaded.SharedCopy.RegistrationMismatch);
        Assert.Equal(request.SourceFolder, loaded.SharedCopy.Folder); Assert.Equal(0, loaded.SharedCopy.Copied);
        Assert.False(Directory.Exists(request.SourceFolder)); Assert.False(Directory.Exists(request.TargetFolder));
        Assert.Equal(before, Directory.GetFileSystemEntries(resource, "*", SearchOption.AllDirectories).Order().ToArray());
        Assert.NotNull(await restarted.RetrySharedCopy(id));
        var output = Path.Combine(data.Root, "still-local.bin");
        await restarted.Download(id, Assert.Single(loaded.Attachments).Id, output);
        Assert.Equal(new byte[] { 1, 2, 255 }, File.ReadAllBytes(output));
        Assert.Equal(new byte[] { 1, 2, 255 }, File.ReadAllBytes(Path.Combine(data.Root, "synthetic.bin")));
        await using var db = data.Source.CreateDbContext();
        var plan = (await db.RegisteredMailFolders.FindAsync(id))!;
        Assert.Null(plan.MoveDirectoryId); Assert.Null(plan.ResolvedRoot);
        Assert.DoesNotContain((await restarted.History(new() { DocumentId = id })).Items, a => a.Action == "Перенос общей папки");
    }

    [Theory]
    [InlineData("incoming", false)][InlineData("outgoing", false)][InlineData("memo", false)]
    [InlineData("incoming", true)][InlineData("outgoing", true)][InlineData("memo", true)]
    [InlineData("order", false)][InlineData("order", true)]
    public async Task Previously_created_missing_folder_is_not_replaced_even_after_FolderReady_was_reset(string kind, bool missingYear)
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        await journal.SetRegisteredMailRoot(data.Root);
        var d = await Save(journal, kind); var root = await journal.RegisteredMailRoot(d.IsOutgoing, d.IsMemo, d.IsOrder);
        Assert.Null(await journal.ConfirmSharedCopy(d.Id, d.Version, root)); d = await journal.GetDocument(d.Id);
        var old = d.SharedCopy!.Folder; var marker = Path.Combine(old, RegisteredMailStore.OwnerFile);
        File.Move(marker, marker + ".held");
        Assert.NotNull(await journal.RetrySharedCopy(d.Id));
        Assert.False((await journal.GetDocument(d.Id)).SharedCopy!.FolderReady);
        File.Move(marker + ".held", marker);
        var held = missingYear ? Path.GetDirectoryName(old)! : old; Directory.Move(held, held + ".retained");
        d = await journal.CorrectRegistration(d.Id, new(new(2481, 1, 1), 2481, 25, "После исчезновения созданной папки", d.Version, true));
        var target = d.SharedCopy!.MoveTargetFolder!;
        var warning = await journal.MoveSharedFolder(d.Id, new(d.Version, old, target));
        Assert.Contains("Нельзя доказать", warning); Assert.False(Directory.Exists(target));
        Assert.False(Directory.Exists(Path.GetDirectoryName(target))); Assert.True(Directory.Exists(held + ".retained"));
        await using var db = data.Source.CreateDbContext();
        Assert.NotNull((await db.RegisteredMailFolders.FindAsync(d.Id))!.ResolvedRoot);
        Assert.True((await journal.GetDocument(d.Id)).SharedCopy!.MovePending);
    }

    [Theory]
    [InlineData("incoming", "target")][InlineData("outgoing", "target")][InlineData("memo", "target")]
    [InlineData("incoming", "stage")][InlineData("outgoing", "stage")][InlineData("memo", "stage")]
    [InlineData("incoming", "source")][InlineData("outgoing", "source")][InlineData("memo", "source")]
    [InlineData("order", "target")][InlineData("order", "stage")][InlineData("order", "source")]
    public async Task Unconfirmed_root_move_does_not_claim_existing_directories_even_with_the_exact_marker(string kind, string occupied)
    {
        var data = await OfflinePlan(kind); using var journal = data.Journal;
        Directory.CreateDirectory(data.Incoming);
        var request = data.Request; var owner = await ExpectedOwner(data.Source, data.Document.Id);
        var path = occupied == "stage" ? Path.Combine(Path.GetDirectoryName(request.TargetFolder)!, ".documentjournal-move-" + data.Document.Id.ToString("N"))
            : occupied == "source" ? request.SourceFolder : request.TargetFolder;
        Directory.CreateDirectory(path); File.WriteAllBytes(Path.Combine(path, RegisteredMailStore.OwnerFile), owner);
        File.WriteAllBytes(Path.Combine(path, "foreign.bin"), [9, 8]);
        var warning = await journal.MoveSharedFolder(data.Document.Id, request);
        Assert.NotNull(warning);
        Assert.Contains("не поддерживается", warning);
        Assert.Equal(owner, File.ReadAllBytes(Path.Combine(path, RegisteredMailStore.OwnerFile)));
        Assert.Equal(new byte[] { 9, 8 }, File.ReadAllBytes(Path.Combine(path, "foreign.bin"))); Assert.Equal(2, Directory.GetFiles(path).Length);
        await using var db = data.Source.CreateDbContext();
        var plan = (await db.RegisteredMailFolders.FindAsync(data.Document.Id))!;
        Assert.Null(plan.ResolvedRoot); Assert.Null(plan.MoveDirectoryId); Assert.True(plan.MoveYear.HasValue);
        if (occupied != "target") Assert.False(Directory.Exists(request.TargetFolder));
    }

    [Theory][InlineData("ready")][InlineData("copy-name")][InlineData("copy-hash")][InlineData("copied-at")]
    public async Task Copy_evidence_does_not_enable_creation_or_capture_with_an_unconfirmed_root(string evidence)
    {
        var data = await OfflinePlan("incoming"); using var journal = data.Journal;
        Directory.CreateDirectory(data.Incoming);
        await using var db = data.Source.CreateDbContext();
        var plan = (await db.RegisteredMailFolders.FindAsync(data.Document.Id))!;
        var attachment = await db.Attachments.SingleAsync();
        if (evidence == "ready") plan.FolderReady = true;
        if (evidence == "copy-name") attachment.CopyName = "earlier-copy.bin";
        if (evidence == "copy-hash") attachment.CopyHash = new string('A', 64);
        if (evidence == "copied-at") attachment.CopiedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        Assert.Contains("не поддерживается", await journal.MoveSharedFolder(data.Document.Id, data.Request));
        Assert.False(Directory.Exists(data.Request.TargetFolder));
        Assert.False(Directory.Exists(data.Request.SourceFolder));
        Assert.True((await journal.GetDocument(data.Document.Id)).SharedCopy!.MovePending);
    }

    [Theory][InlineData("Исходящая почта")][InlineData("Служебные и докладные записки")]
    [InlineData("ИСХОДЯЩАЯ ПОЧТА\\")][InlineData("СЛУЖЕБНЫЕ И ДОКЛАДНЫЕ ЗАПИСКИ\\")]
    [InlineData("Приказы организации")][InlineData("ПРИКАЗЫ ОРГАНИЗАЦИИ\\")]
    [InlineData("Зарегистрированная почта")][InlineData("Приказы о командировках")]
    public async Task Category_folders_are_rejected_as_parents_without_changing_settings_or_audit(string name)
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var valid = Path.Combine(data.Root, "Входящие"); await journal.SetRegisteredMailRoot(valid);
        var history = (await journal.History(new())).Total;
        var error = await Assert.ThrowsAsync<ApiError>(() => journal.SetRegisteredMailRoot(Path.Combine(data.Root, name)));
        Assert.Equal(400, error.Status); Assert.Contains("родительскую папку", error.Message);
        Assert.Equal(valid, await journal.RegisteredMailParent()); Assert.Equal(history, (await journal.History(new())).Total);
    }

    [Theory]
    [InlineData("incoming", "Исходящая почта")][InlineData("outgoing", "Исходящая почта")][InlineData("memo", "Исходящая почта")]
    [InlineData("incoming", "Служебные и докладные записки")][InlineData("outgoing", "Служебные и докладные записки")][InlineData("memo", "Служебные и докладные записки")]
    [InlineData("incoming", "Приказы организации")][InlineData("outgoing", "Приказы организации")][InlineData("memo", "Приказы организации")]
    [InlineData("order", "Исходящая почта")][InlineData("order", "Служебные и докладные записки")][InlineData("order", "Приказы организации")]
    [InlineData("incoming", "Входящие")]
    public async Task Previously_saved_reserved_setting_cannot_create_a_binding_in_any_journal(string kind, string name)
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var invalid = Path.Combine(data.Root, name); Directory.CreateDirectory(invalid);
        await using var db = data.Source.CreateDbContext();
        db.RegisteredMailSettings.Add(new() { Root = invalid + "\\" }); await db.SaveChangesAsync();
        Assert.Empty(await journal.RegisteredMailParent()); // Settings can still open to replace a legacy value.
        var d = await Save(journal, kind);
        var expected = kind == "order" ? Path.Combine(data.Root, OrganizationOrder.Folder) : kind == "memo" ? Path.Combine(data.Root, Memo.Folder)
            : kind == "outgoing" ? Path.Combine(data.Root, "Исходящая почта") : invalid;
        var error = await Assert.ThrowsAsync<ApiError>(() => journal.ConfirmSharedCopy(d.Id, d.Version, expected));
        Assert.Equal(409, error.Status);
        Assert.Empty(await db.RegisteredMailFolders.ToListAsync());
        Assert.DoesNotContain((await journal.History(new() { DocumentId = d.Id })).Items, a => a.Action == "Подтверждение общей копии");
        Assert.Empty(Directory.GetFileSystemEntries(invalid));
        var corrected = Path.Combine(data.Root, "Исправленные входящие"); Directory.CreateDirectory(corrected);
        await journal.SetRegisteredMailRoot(corrected);
        Assert.Null(await journal.ConfirmSharedCopy(d.Id, d.Version, await journal.RegisteredMailRoot(d.IsOutgoing, d.IsMemo, d.IsOrder)));
        Assert.False((await journal.GetDocument(d.Id)).SharedCopy!.NeedsRetry);
    }

    [Theory][InlineData("incoming")][InlineData("outgoing")][InlineData("memo")][InlineData("order")]
    public void Excel_preserves_literal_SpreadsheetML_escape_sequences_in_all_journals(string kind)
    {
        const string text = " =1+1 <>& Ё 😀 _x0041_ _x0000_ _x000a_ _x005F_ _x005f_x0041_ _x0041_x0042_ _xFFFF__x1234_ _X0041_ _x123_ _x12GH_ ";
        var row = new DocumentRow(Guid.NewGuid(), 1, 2026, new(2026, 1, 1), null, text, text, text, text, text, false, 1)
            { IsOrder = kind == "order", Developer = text, IsOutgoing = kind == "outgoing", NomenclatureCode = "01", Recipient = text, Executor = text,
                IsMemo = kind == "memo", MemoType = "report", Author = text, TransferredTo = text, PaymentRecipient = text };
        using var zip = new ZipArchive(new MemoryStream(ExcelExport.Create([row], row.IsOutgoing, row.IsMemo, row.IsOrder)));
        using var sheet = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var xml = XDocument.Load(sheet); var cells = xml.Descendants(ns + "row").Skip(1).Single().Elements(ns + "c").ToArray();
        var title = cells[kind == "order" ? 3 : kind == "memo" ? 8 : 6].Value;
        Assert.Contains("_x005F_x005F_", title); Assert.Contains("_x005F_x0041_", title);
        var textCells = kind == "order" ? new[] { 3, 4 } : kind == "memo" ? new[] { 4, 5, 6, 8 } : new[] { 4, 5, 6, 7, 11 };
        foreach (var index in textCells)
        {
            var decoded = Regex.Replace(cells[index].Value, "_x([0-9a-fA-F]{4})_",
                match => ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString());
            Assert.Equal(text, decoded);
            Assert.Equal("preserve", (string?)cells[index].Element(ns + "is")!.Element(ns + "t")!.Attribute(XNamespace.Xml + "space"));
        }
        Assert.Empty(xml.Descendants(ns + "f"));
    }

    private sealed class OnMigrationLock : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string database;
        private readonly Action action;
        private readonly List<IDisposable> subscriptions = [];
        public bool Observed { get; private set; }
        public OnMigrationLock(string database, Action action)
        {
            this.database = database; this.action = action;
            subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }
        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "Microsoft.EntityFrameworkCore")
                subscriptions.Add(listener.Subscribe(this, name => name == RelationalEventId.CommandExecuted.Name));
        }
        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (Observed || value.Value is not CommandEventData data || data.Connection.DataSource != database ||
                !data.Command.CommandText.StartsWith("INSERT OR IGNORE INTO \"__EFMigrationsLock\"", StringComparison.Ordinal)) return;
            Observed = true; action();
        }
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void Dispose() { foreach (var subscription in subscriptions) subscription.Dispose(); }
    }
}
