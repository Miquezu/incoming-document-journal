using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Journal.Contracts;
using Journal.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Configuration;
using Xunit.Abstractions;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class BackupTests(SqliteFixture f, ITestOutputHelper output)
{
    private (LocalJournal Journal, Db Source, FileStore Files, string Root, IConfiguration Config) NewJournal()
    {
        var root = Path.Combine(f.RunRoot, "backup_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["ConnectionStrings:Database"] = source.ConnectionString, ["Storage:Root"] = Path.Combine(root, "files") }).Build();
        return (new LocalJournal(config), source, new FileStore(source, config), root, config);
    }

    private static async Task<DocumentDetail> WithAttachment(LocalJournal journal, string root, DocumentWrite? write = null)
    {
        var document = await journal.Save(null, write ?? new() { Title = "Синтетическая копия" });
        var input = Path.Combine(root, "input_" + Guid.NewGuid().ToString("N") + ".bin");
        await File.WriteAllBytesAsync(input, [0, 1, 2, 3, 255]);
        await journal.Upload(document.Id, document.Version, input);
        return await journal.GetDocument(document.Id);
    }

    [Fact] public async Task WAL_snapshot_restores_all_journals_files_history_and_counters_without_touching_live_or_shared_data()
    {
        var data = NewJournal(); using var journal = data.Journal;
        await journal.OpenLocal();
        using var keeper = new SqliteConnection(data.Source.ConnectionString); keeper.Open();
        using (var command = keeper.CreateCommand()) { command.CommandText = "PRAGMA wal_autocheckpoint=0;"; command.ExecuteNonQuery(); }
        using var oldSnapshot = keeper.BeginTransaction(deferred: true);
        using (var command = keeper.CreateCommand())
        {
            command.Transaction = oldSnapshot; command.CommandText = "SELECT COUNT(*) FROM documents;"; Assert.Equal(0L, command.ExecuteScalar());
        }
        await journal.SaveEmployee(null, new("Автор копии", true));
        var employee = Assert.Single(await journal.Employees());
        var incoming = await WithAttachment(journal, data.Root, new() { RegistrationDate = new(2230, 1, 1), Title = "Входящее" });
        var outgoing = await WithAttachment(journal, data.Root, new() { RegistrationDate = new(2230, 1, 1), Kind = JournalKind.Outgoing, NomenclatureCode = "07", Title = "Исходящее" });
        var memo = await WithAttachment(journal, data.Root, new() { RegistrationDate = new(2230, 1, 1), Kind = JournalKind.Memo, MemoType = "report", AuthorId = employee.Id, Title = "Докладная" });
        var order = await WithAttachment(journal, data.Root, new() { RegistrationDate = new(2230, 1, 1), Kind = JournalKind.Order, DeveloperId = employee.Id, Title = "Приказ" });
        var tripOrder = await WithAttachment(journal, data.Root, new() { RegistrationDate = new(2230, 1, 1), Kind = JournalKind.TripOrder, Title = TripOrder.DefaultTitle,
            Trips = [new(employee.Id, From: new(2230, 2, 1), City: "Тверь"), new(FullName: "Внешний командируемый", To: new(2230, 3, 1), Organization: "ООО Пример")] });
        var customerOrder = await journal.SaveCustomerOrder(null, 0, new("Контракт", "ООО Ёлка", "К-7", "Синтетический заказ"));
        var secondCustomerOrder = await journal.SaveCustomerOrder(null, 0, new("Второй контракт", "", "К-8", ""));
        await journal.LinkCustomerOrderDocument(customerOrder.Id, incoming.Id);
        await journal.LinkCustomerOrderDocument(customerOrder.Id, outgoing.Id);
        await journal.LinkCustomerOrderDocument(secondCustomerOrder.Id, incoming.Id);
        var shared = Path.Combine(data.Root, "shared-canary"); Directory.CreateDirectory(shared);
        var sharedFile = Path.Combine(shared, "не-изменять.txt"); await File.WriteAllTextAsync(sharedFile, "Внешняя копия");
        await journal.SetRegisteredMailRoot(shared);
        var mainOnly = Path.Combine(data.Root, "main-without-wal.db"); File.Copy(data.Source.DatabasePath, mainOnly);
        using (var old = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = mainOnly, Pooling = false }.ToString()))
        {
            old.Open();
            using var command = old.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM documents;";
            Assert.Equal(0L, command.ExecuteScalar()); // The new records really exist in WAL, not just the main DB.
        }
        Assert.True(new FileInfo(data.Source.DatabasePath + "-wal").Length > 0);
        var dbBefore = ReadShared(data.Source.DatabasePath);
        var walBefore = ReadShared(data.Source.DatabasePath + "-wal");
        var originalBlobs = Directory.GetFiles(data.Config["Storage:Root"]!, "*", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
        var history = (await journal.History(new())).Total;
        var archive = Path.Combine(data.Root, "complete.journalbackup");
        var result = await journal.CreateBackup(archive);
        Assert.Equal(5, result.AttachmentCount); Assert.Same(result, journal.LastBackup);
        Assert.InRange(result.CreatedAtUtc, DateTimeOffset.UtcNow.AddMinutes(-1), result.VerifiedAtUtc);
        Assert.Equal(dbBefore, ReadShared(data.Source.DatabasePath));
        Assert.Equal(walBefore, ReadShared(data.Source.DatabasePath + "-wal"));
        Assert.Empty(Directory.GetFiles(data.Root, "*.part")); Assert.Empty(Directory.GetDirectories(data.Root, ".documentjournal-backup-*"));
        using (var zip = ZipFile.OpenRead(archive))
        {
            Assert.Equal(7, zip.Entries.Count);
            using var snapshot = zip.GetEntry("journal.db")!.Open();
            var header = new byte[100]; snapshot.ReadExactly(header);
            Assert.Equal(1, header[18]); Assert.Equal(1, header[19]);
        }
        var newer = await journal.Save(null, new() { RegistrationDate = incoming.RegistrationDate, Title = "После снимка" });
        var output = Path.Combine(data.Root, "restored");
        var archiveBefore = File.ReadAllBytes(archive);
        var restored = await journal.RestoreBackup(archive, output);
        Assert.Equal(result.CreatedAtUtc, restored.CreatedAtUtc); Assert.Equal(5, restored.AttachmentCount);
        Assert.Same(result, journal.LastBackup);
        Assert.True(File.Exists(Path.Combine(output, "RESTORE-VERIFIED.txt")));
        Assert.Equal(archiveBefore, File.ReadAllBytes(archive));
        Assert.Equal("Внешняя копия", await File.ReadAllTextAsync(sharedFile));
        foreach (var (path, bytes) in originalBlobs) Assert.Equal(bytes, File.ReadAllBytes(path));
        var restoredSource = new Db("Data Source=" + Path.Combine(output, "journal.db"));
        var restoredOrders = new CustomerOrderStore(restoredSource);
        Assert.Equal(customerOrder, Assert.Single((await restoredOrders.Search("ёлка", 1)).Items));
        Assert.Equal(new[] { incoming.Id, outgoing.Id }.Order(), (await restoredOrders.Documents(customerOrder.Id)).Select(d => d.Id).Order());
        Assert.Equal(incoming.Id, Assert.Single(await restoredOrders.Documents(secondCustomerOrder.Id)).Id);
        await using (var db = restoredSource.CreateDbContext())
        {
            Assert.Equal(5, await db.Documents.CountAsync()); Assert.False(await db.Documents.AnyAsync(d => d.Id == newer.Id));
            Assert.Equal(history, await db.Audit.LongCountAsync());
            Assert.Equal(Path.Combine(shared, "Зарегистрированная почта"), (await db.RegisteredMailSettings.SingleAsync()).Root);
            Assert.Equal(1, (await db.AnnualCounters.SingleAsync()).LastNumber);
            Assert.Equal(1, (await db.OutgoingAnnualCounters.SingleAsync()).LastNumber);
            Assert.Equal(1, (await db.MemoAnnualCounters.SingleAsync()).LastNumber);
            Assert.Equal(1, (await db.OrderAnnualCounters.SingleAsync()).LastNumber);
            Assert.Equal(employee.Id, (await db.Documents.SingleAsync(d => d.IsOrder)).DeveloperId);
            Assert.Equal(1, (await db.TripOrderAnnualCounters.SingleAsync()).LastNumber);
            Assert.Equal(tripOrder.Trips, (await new DocumentStore(restoredSource).Get(tripOrder.Id)).Trips);
        }
        foreach (var document in new[] { incoming, outgoing, memo, order, tripOrder })
        {
            var attachment = Assert.Single(document.Attachments);
            Assert.Equal(new byte[] { 0, 1, 2, 3, 255 }, File.ReadAllBytes(Path.Combine(output, "files", document.Id.ToString("N"), attachment.Id.ToString("N"))));
        }
        Assert.Equal(newer.Title, (await journal.GetDocument(newer.Id)).Title);
        Assert.Equal(history + 1, (await journal.History(new())).Total);
    }

    [Theory]
    [InlineData("missing-manifest")][InlineData("missing-db")][InlineData("missing-file")]
    [InlineData("missing-file-and-manifest-record")][InlineData("file-hash")][InlineData("db-hash")]
    [InlineData("invalid-sqlite-with-valid-hash")][InlineData("unknown-schema")][InlineData("manifest-size-mismatch")]
    [InlineData("foreign-key")][InlineData("deletion-overlap")][InlineData("db-attachment-size")][InlineData("migration-lock")]
    [InlineData("wal-header")][InlineData("unsupported-format")][InlineData("oversized-entry")]
    [InlineData("truncated")][InlineData("extra")][InlineData("duplicate-case")][InlineData("symlink")]
    [InlineData("../escape")][InlineData("files/../../escape")][InlineData("C:/escape")][InlineData("files\\escape")]
    [InlineData("files/01234567890123456789012345678901/01234567890123456789012345678901:ads")]
    [InlineData("missing-trigger")][InlineData("altered-trigger")][InlineData("extra-trigger")][InlineData("missing-index")]
    [InlineData("altered-table")][InlineData("recursive-history-view")][InlineData("recursive-audit-view")][InlineData("recursive-deletions-view")]
    [InlineData("virtual-history")][InlineData("oversized-schema")][InlineData("unreserved-data")][InlineData("missing-counter-data")][InlineData("invalid-kind-data")]
    [InlineData("previous-schema")][InlineData("wrong-customer-order-section")][InlineData("missing-customer-order-trigger")][InlineData("orphan-customer-order-link")]
    public async Task Damaged_incomplete_and_unsafe_archives_are_refused_without_changing_source_or_live_data(string kind)
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal();
        using var keeper = new SqliteConnection(data.Source.ConnectionString); keeper.Open();
        using var oldSnapshot = keeper.BeginTransaction(deferred: true);
        using (var command = keeper.CreateCommand())
        {
            // Pin the pre-write WAL snapshot: a later checkpoint must not invalidate the physical-byte comparison.
            command.Transaction = oldSnapshot; command.CommandText = "SELECT COUNT(*) FROM documents;"; Assert.Equal(0L, command.ExecuteScalar());
        }
        var document = await WithAttachment(journal, data.Root);
        if (kind is "wrong-customer-order-section" or "orphan-customer-order-link")
        {
            var order = await journal.SaveCustomerOrder(null, 0, new("Тестовый заказ", "", "", ""));
            await journal.LinkCustomerOrderDocument(order.Id, document.Id);
            await journal.Save(null, new() { Kind = JournalKind.Order, Title = "Не входящий/исходящий" });
        }
        var original = Path.Combine(data.Root, "original.journalbackup"); await journal.CreateBackup(original);
        var entries = ReadZip(original);
        var manifest = JsonSerializer.Deserialize<BackupManifest>(entries["manifest.json"])!;
        var attachment = manifest.Files.Single(e => e.Path.StartsWith("files/", StringComparison.Ordinal));
        var symlink = false;
        switch (kind)
        {
            case "missing-manifest": entries.Remove("manifest.json"); break;
            case "missing-db": entries.Remove("journal.db"); break;
            case "missing-file": entries.Remove(attachment.Path); break;
            case "missing-file-and-manifest-record":
                entries.Remove(attachment.Path); manifest.Files.Remove(attachment);
                entries["manifest.json"] = JsonSerializer.SerializeToUtf8Bytes(manifest); break;
            case "file-hash": entries[attachment.Path][0] ^= 0xFF; break;
            case "db-hash": entries["journal.db"][100] ^= 0xFF; break;
            case "invalid-sqlite-with-valid-hash":
                entries["journal.db"][100] = 0; Rehash(entries, manifest, "journal.db"); break;
            case "unknown-schema":
            case "foreign-key":
            case "deletion-overlap":
            case "db-attachment-size":
            case "migration-lock":
            case "missing-trigger":
            case "altered-trigger":
            case "extra-trigger":
            case "missing-index":
            case "altered-table":
            case "recursive-history-view":
            case "recursive-audit-view":
            case "recursive-deletions-view":
            case "virtual-history":
            case "oversized-schema":
            case "unreserved-data":
            case "missing-counter-data":
            case "invalid-kind-data":
            case "previous-schema":
            case "wrong-customer-order-section":
            case "missing-customer-order-trigger":
            case "orphan-customer-order-link":
                var dbPath = Path.Combine(data.Root, "unknown.db"); await File.WriteAllBytesAsync(dbPath, entries["journal.db"]);
                using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
                {
                    db.Open(); UnicodeSqliteInterceptor.Configure(db);
                    using var command = db.CreateCommand();
                    if (kind is "unreserved-data" or "missing-counter-data" or "invalid-kind-data" or "wrong-customer-order-section")
                        Assert.Equal(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_db_config(db.Handle!, SQLitePCL.raw.SQLITE_DBCONFIG_ENABLE_TRIGGER, 0, out _));
                    command.CommandText = kind switch
                    {
                        "foreign-key" => $"PRAGMA foreign_keys=OFF; INSERT INTO document_employees (document_id,employee_id) VALUES ('{Guid.NewGuid()}', '{Guid.NewGuid()}');",
                        "deletion-overlap" => "INSERT INTO file_deletions(storage_key) SELECT storage_key FROM attachments;",
                        "db-attachment-size" => "UPDATE attachments SET size=size+1;",
                        "migration-lock" => "INSERT INTO __EFMigrationsLock(Id, Timestamp) VALUES (1, '2026-11-15');",
                        "missing-trigger" => "DROP TRIGGER reserve_registration_insert;",
                        "altered-trigger" => "DROP TRIGGER reserve_registration_insert; CREATE TRIGGER reserve_registration_insert BEFORE INSERT ON documents BEGIN SELECT 1; END;",
                        "extra-trigger" => "CREATE TRIGGER evil BEFORE INSERT ON employees BEGIN SELECT randomblob(1000000000); END;",
                        "missing-index" => "DROP INDEX IX_documents_is_trip_order_is_order_is_memo_is_outgoing_registration_year_registration_number;",
                        "altered-table" => "ALTER TABLE documents ADD COLUMN untrusted TEXT;",
                        "recursive-history-view" => RecursiveView("__EFMigrationsHistory", "MigrationId"),
                        "recursive-audit-view" => RecursiveView("audit", "id"),
                        "recursive-deletions-view" => RecursiveView("file_deletions", "storage_key"),
                        "virtual-history" => "DROP TABLE __EFMigrationsHistory; CREATE VIRTUAL TABLE __EFMigrationsHistory USING fts5(MigrationId, ProductVersion);",
                        "oversized-schema" => "CREATE VIEW evil AS SELECT '" + new string('x', 100_000) + "' AS value;",
                        "unreserved-data" => "DELETE FROM registration_reservations;",
                        "missing-counter-data" => "DELETE FROM annual_counters;",
                        "invalid-kind-data" => "UPDATE documents SET nomenclature_code='07';",
                         "previous-schema" => """
                             ALTER TABLE customer_order_attachments DROP COLUMN file_date;
                             DELETE FROM __EFMigrationsHistory WHERE MigrationId='20261123122301_ProjectAttachmentDates';
                            """,
                        "wrong-customer-order-section" => "UPDATE customer_order_documents SET document_id=(SELECT id FROM documents WHERE is_order=1);",
                        "missing-customer-order-trigger" => "DROP TRIGGER validate_customer_order_document_insert;",
                        "orphan-customer-order-link" => $"PRAGMA foreign_keys=OFF; UPDATE customer_order_documents SET order_id='{Guid.NewGuid().ToString("D").ToUpperInvariant()}';",
                        _ => "UPDATE __EFMigrationsHistory SET MigrationId='99999999999999_Unknown' WHERE MigrationId=(SELECT MAX(MigrationId) FROM __EFMigrationsHistory);"
                    };
                    command.ExecuteNonQuery();
                }
                entries["journal.db"] = await File.ReadAllBytesAsync(dbPath); Rehash(entries, manifest, "journal.db"); break;
            case "wal-header":
                entries["journal.db"][18] = 2; entries["journal.db"][19] = 2; Rehash(entries, manifest, "journal.db"); break;
            case "unsupported-format":
                entries["manifest.json"] = JsonSerializer.SerializeToUtf8Bytes(manifest with { FormatVersion = 2 }); break;
            case "oversized-entry":
                manifest.Files[manifest.Files.IndexOf(attachment)] = attachment with { Length = 10_737_418_241 };
                entries["manifest.json"] = JsonSerializer.SerializeToUtf8Bytes(manifest); break;
            case "manifest-size-mismatch":
                manifest.Files[manifest.Files.IndexOf(attachment)] = attachment with { Length = attachment.Length + 1 };
                entries["manifest.json"] = JsonSerializer.SerializeToUtf8Bytes(manifest); break;
            case "extra": entries["extra.bin"] = [1]; break;
            case "duplicate-case": entries["JOURNAL.DB"] = entries["journal.db"]; break;
            case "symlink": symlink = true; break;
            case "truncated": break;
            default:
                entries[kind] = entries[attachment.Path]; entries.Remove(attachment.Path);
                manifest.Files[manifest.Files.IndexOf(attachment)] = attachment with { Path = kind };
                entries["manifest.json"] = JsonSerializer.SerializeToUtf8Bytes(manifest); break;
        }
        var damaged = Path.Combine(data.Root, "damaged.journalbackup");
        WriteZip(damaged, entries, symlink ? attachment.Path : null);
        if (kind == "truncated")
        {
            using var stream = new FileStream(damaged, FileMode.Open, FileAccess.Write, FileShare.None); stream.SetLength(stream.Length / 2);
        }
        var archiveBefore = File.ReadAllBytes(damaged);
        var dbBefore = ReadShared(data.Source.DatabasePath);
        var walBefore = ReadShared(data.Source.DatabasePath + "-wal");
        var blobs = Directory.GetFiles(data.Config["Storage:Root"]!, "*", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
        var history = (await journal.History(new())).Total;
        var last = journal.LastBackup;
        var destination = Path.Combine(data.Root, "rejected");
        var failure = await Record.ExceptionAsync(() => journal.RestoreBackup(damaged, destination).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotNull(failure); Assert.IsNotType<TimeoutException>(failure);
        if (kind.StartsWith("recursive-", StringComparison.Ordinal)) Assert.Contains("Схема SQLite", failure.Message);
        if (kind == "wrong-customer-order-section") Assert.Contains("неподдерживаемого раздела", failure.Message);
        if (kind is "previous-schema" or "missing-customer-order-trigger") Assert.Contains("Схема SQLite", failure.Message);
        if (kind == "orphan-customer-order-link") Assert.Contains("нарушенные ссылки", failure.Message);
        if (kind == "file-hash")
        {
            var stage = Assert.Single(Directory.GetDirectories(data.Root, SaveDestination.RestoreStagePrefix + "*"));
            Assert.True(File.Exists(Path.Combine(stage, "journal.db")));
            Assert.False(File.Exists(Path.Combine(stage, "RESTORE-VERIFIED.txt")));
            Assert.Throws<InvalidOperationException>(() => new Db("Data Source=journal.db", stage));
            Assert.False(Directory.Exists(destination));
        }
        Assert.False(File.Exists(Path.Combine(destination, "RESTORE-VERIFIED.txt")));
        Assert.False(File.Exists(Path.Combine(data.Root, "escape")));
        Assert.Equal(archiveBefore, File.ReadAllBytes(damaged)); Assert.Equal(dbBefore, ReadShared(data.Source.DatabasePath));
        Assert.Equal(walBefore, ReadShared(data.Source.DatabasePath + "-wal"));
        foreach (var (path, bytes) in blobs) Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal(document.Title, (await journal.GetDocument(document.Id)).Title);
        Assert.Equal(history, (await journal.History(new())).Total); Assert.Same(last, journal.LastBackup);
    }

    [Theory][InlineData("missing")][InlineData("size")][InlineData("content")]
    public async Task Missing_or_corrupt_local_blob_cannot_produce_a_successful_copy(string fault)
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal();
        var document = await WithAttachment(journal, data.Root);
        var attachment = Assert.Single(document.Attachments);
        var blob = Path.Combine(data.Config["Storage:Root"]!, document.Id.ToString("N"), attachment.Id.ToString("N"));
        if (fault == "content")
        {
            var bytes = await File.ReadAllBytesAsync(blob);
            bytes[0] ^= 1;
            await File.WriteAllBytesAsync(blob, bytes);
        }
        else if (fault == "size") await File.WriteAllBytesAsync(blob, [1]);
        else File.Move(blob, blob + ".isolated-test-only");
        var destination = Path.Combine(data.Root, "must-not-exist.journalbackup");
        await Assert.ThrowsAsync<InvalidDataException>(() => journal.CreateBackup(destination));
        Assert.False(File.Exists(destination)); Assert.Null(journal.LastBackup);
        Assert.Empty(Directory.GetFiles(data.Root, "*.part")); Assert.Empty(Directory.GetDirectories(data.Root, ".documentjournal-backup-*"));
        Assert.Single((await journal.GetDocument(document.Id)).Attachments);
        await journal.Save(null, new()); // The SQLite writer freeze was released on error.
    }

    [Fact] public async Task Existing_archives_directories_and_live_paths_are_never_overwritten_or_merged()
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal();
        using var keeper = new SqliteConnection(data.Source.ConnectionString); keeper.Open();
        using var oldSnapshot = keeper.BeginTransaction(deferred: true);
        using (var command = keeper.CreateCommand())
        {
            command.Transaction = oldSnapshot; command.CommandText = "SELECT COUNT(*) FROM documents;"; Assert.Equal(0L, command.ExecuteScalar());
        }
        var document = await WithAttachment(journal, data.Root);
        var archive = Path.Combine(data.Root, "valid.journalbackup"); await journal.CreateBackup(archive);
        var last = journal.LastBackup;
        var occupied = Path.Combine(data.Root, "occupied"); Directory.CreateDirectory(occupied);
        var canary = Path.Combine(occupied, "canary"); await File.WriteAllBytesAsync(canary, [42]);
        var empty = Path.Combine(data.Root, "empty"); Directory.CreateDirectory(empty);
        var targets = new[] { data.Source.DatabasePath, data.Source.DatabasePath + "-wal",
            data.Files.Resolve($"{document.Id:N}/{Assert.Single(document.Attachments).Id:N}"), Path.Combine(data.Config["Storage:Root"]!, "new.journalbackup"), archive };
        var original = targets.Where(File.Exists).ToDictionary(p => p, ReadShared);
        foreach (var target in targets) await Assert.ThrowsAnyAsync<Exception>(() => journal.CreateBackup(target));
        foreach (var target in new[] { occupied, empty, data.Root, data.Config["Storage:Root"]!, archive })
            await Assert.ThrowsAnyAsync<Exception>(() => journal.RestoreBackup(archive, target));
        foreach (var (path, bytes) in original) Assert.Equal(bytes, ReadShared(path));
        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(canary)); Assert.Empty(Directory.GetFileSystemEntries(empty));
        Assert.Same(last, journal.LastBackup);
        Assert.False(File.Exists(Path.Combine(data.Config["Storage:Root"]!, "new.journalbackup")));
    }

    [Fact] public async Task Snapshot_writer_freeze_blocks_cleanup_and_upload_publication_in_other_instances()
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal();
        var document = await journal.Save(null, new());
        var queued = $"{Guid.NewGuid():N}/{Guid.NewGuid():N}";
        var queuedPath = data.Files.Resolve(queued); Directory.CreateDirectory(Path.GetDirectoryName(queuedPath)!);
        await File.WriteAllBytesAsync(queuedPath, [44]);
        await using (var db = data.Source.CreateDbContext()) { db.FileDeletions.Add(new FileDeletion { StorageKey = queued }); await db.SaveChangesAsync(); }
        var input = Path.Combine(data.Root, "concurrent.bin"); await File.WriteAllBytesAsync(input, [45]);
        using var blocker = new SqliteConnection(data.Source.ConnectionString); blocker.Open();
        using var freeze = blocker.BeginTransaction(deferred: false); // The exact cross-connection lock used by CreateBackup.
        var upload = journal.Upload(document.Id, document.Version, input);
        try
        {
            var reads = Task.WhenAll(journal.Search(new()), journal.GetDocument(document.Id), journal.History(new()),
                journal.Search(new() { Kind = JournalKind.TripOrder }), journal.SearchCustomerOrders());
            await reads.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<SqliteException>(() => Task.Run(() => data.Files.Purge(default)));
            Assert.Equal(new byte[] { 44 }, File.ReadAllBytes(queuedPath)); // Old cleanup deleted first, then waited for its DB acknowledgement.
            Assert.False(upload.IsCompleted);
            await using var db = data.Source.CreateDbContext();
            Assert.False(await db.Attachments.AnyAsync()); Assert.True(await db.FileDeletions.AnyAsync(d => d.StorageKey == queued));
        }
        finally { freeze.Rollback(); }
        await upload.WaitAsync(TimeSpan.FromSeconds(10));
        await data.Files.Purge(default);
        Assert.False(File.Exists(queuedPath));
        var file = Assert.Single((await journal.GetDocument(document.Id)).Attachments);
        var download = Path.Combine(data.Root, "during-freeze.bin");
        using (blocker.BeginTransaction(deferred: false))
            await journal.Download(document.Id, file.Id, download).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new byte[] { 45 }, File.ReadAllBytes(download));
        var archive = Path.Combine(data.Root, "after-wait.journalbackup"); await journal.CreateBackup(archive);
        await journal.RestoreBackup(archive, Path.Combine(data.Root, "after-wait-restored"));
    }

    [Fact] public async Task Empty_journal_restores_and_only_a_published_backup_updates_the_restart_date()
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal();
        Assert.Null(journal.LastVerifiedBackupUtc);
        var archive = Path.Combine(data.Root, "empty.journalbackup");
        var result = await journal.CreateBackup(archive); Assert.Equal(0, result.AttachmentCount);
        var directory = Path.Combine(data.Root, "empty-restored");
        Assert.Equal(0, (await journal.RestoreBackup(archive, directory)).AttachmentCount);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(directory, "files")));
        using var restarted = new LocalJournal(data.Config); await restarted.OpenLocal();
        Assert.Null(restarted.LastBackup); Assert.Same(result, journal.LastBackup);
        Assert.Equal(result.VerifiedAtUtc, restarted.LastVerifiedBackupUtc);
        await Assert.ThrowsAnyAsync<Exception>(() => restarted.CreateBackup(archive));
        Assert.Equal(result.VerifiedAtUtc, restarted.LastVerifiedBackupUtc);
    }

    [Fact] public async Task Backup_cannot_publish_over_the_history_path_and_replaces_a_future_timestamp()
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal();
        var history = new BackupHistory(data.Source.DatabasePath, data.Config["Storage:Root"]!);
        var path = history.PathForHistory();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await Assert.ThrowsAsync<ApiError>(() => journal.CreateBackup(path));
        Assert.False(File.Exists(path));
        File.WriteAllText(path, DateTimeOffset.UtcNow.AddDays(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Null(history.Read());
        var result = await journal.CreateBackup(Path.Combine(data.Root, "verified.journalbackup"));
        Assert.False(journal.BackupDateWriteFailed);
        Assert.Equal(result.VerifiedAtUtc, history.Read());
    }

    [Fact] public void Archive_publish_does_not_replace_a_file_created_after_the_initial_check()
    {
        var data = NewJournal(); using var journal = data.Journal;
        var path = Path.Combine(data.Root, "late-collision.journalbackup");
        using var target = new SaveDestination(path, data.Source.DatabasePath, data.Config["Storage:Root"]!);
        using var temporary = target.CreateTemporary(readWrite: true);
        try
        {
            temporary.Write([1, 2, 3]); temporary.Flush(flushToDisk: true); temporary.Position = 0;
            Assert.Equal(1, temporary.ReadByte());
            File.WriteAllBytes(path, [42]);
            Assert.Throws<IOException>(() => target.Commit(temporary.SafeFileHandle, replaceIfExists: false));
            Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(path));
        }
        finally { SaveDestination.Discard(temporary.SafeFileHandle); }
    }

    [Fact] public void Restore_publication_does_not_replace_a_directory_created_during_extraction()
    {
        var data = NewJournal(); using var journal = data.Journal;
        var destination = Path.Combine(data.Root, "late-restore");
        using var target = new SaveDestination(destination, data.Source.DatabasePath, data.Config["Storage:Root"]!, directoryTarget: true);
        var stagePath = Path.Combine(data.Root, SaveDestination.RestoreStagePrefix + Guid.NewGuid().ToString("N"));
        using var stage = new SaveDestination(stagePath, data.Source.DatabasePath, data.Config["Storage:Root"]!, directoryTarget: true);
        using var lease = stage.CreateRestoreStage();
        Assert.Throws<IOException>(() => Directory.Move(stagePath, stagePath + "_moved"));
        Assert.False(Directory.Exists(destination));
        Directory.CreateDirectory(destination);
        File.WriteAllBytes(Path.Combine(destination, "canary"), [42]);
        Assert.Throws<IOException>(() => target.Commit(lease, replaceIfExists: false));
        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Assert.Single(Directory.GetFiles(destination))));
        Assert.True(Directory.Exists(stagePath));
    }

    [Fact] public async Task Restore_does_not_need_to_initialize_or_even_open_a_damaged_live_database()
    {
        var good = NewJournal(); using var goodJournal = good.Journal; await goodJournal.OpenLocal();
        await WithAttachment(goodJournal, good.Root);
        var archive = Path.Combine(good.Root, "rescue.journalbackup"); await goodJournal.CreateBackup(archive);
        var broken = NewJournal(); using var brokenJournal = broken.Journal;
        await File.WriteAllBytesAsync(broken.Source.DatabasePath, [55, 66, 77]);
        var output = Path.Combine(broken.Root, "rescued");
        Assert.Equal(1, (await brokenJournal.RestoreBackup(archive, output)).AttachmentCount);
        Assert.Equal(new byte[] { 55, 66, 77 }, File.ReadAllBytes(broken.Source.DatabasePath));
        Assert.True(File.Exists(Path.Combine(output, "RESTORE-VERIFIED.txt")));
        Assert.Null(brokenJournal.LastBackup);
        await Assert.ThrowsAsync<InvalidOperationException>(() => brokenJournal.CreateBackup(Path.Combine(broken.Root, "not-open.journalbackup")));
    }

    [Fact] public async Task Valid_GUID_keys_with_mixed_case_share_one_restored_document_directory()
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal();
        var document = await WithAttachment(journal, data.Root);
        var first = Assert.Single(document.Attachments).Id;
        var input = Path.Combine(data.Root, "second.bin"); await File.WriteAllBytesAsync(input, [9]);
        await journal.Upload(document.Id, document.Version, input);
        await using (var db = data.Source.CreateDbContext())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE attachments SET storage_key=upper(storage_key) WHERE id={first}");
        var archive = Path.Combine(data.Root, "case.journalbackup"); await journal.CreateBackup(archive);
        var output = Path.Combine(data.Root, "case-restored"); await journal.RestoreBackup(archive, output);
        var folder = Assert.Single(Directory.GetDirectories(Path.Combine(output, "files")));
        Assert.Equal(2, Directory.GetFiles(folder).Length);
        Assert.Equal(new byte[] { 0, 1, 2, 3, 255 }, File.ReadAllBytes(Path.Combine(folder, first.ToString("N"))));
    }

    [Theory][InlineData("reserve_registration_insert")][InlineData("protect_audit_delete")][InlineData("reserve_order_insert")][InlineData("protect_order_reservation_delete")]
    [InlineData("reserve_trip_order_insert")][InlineData("validate_trip_update")]
    public async Task Creation_rejects_a_live_test_schema_with_a_missing_required_trigger(string trigger)
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal();
        var document = await WithAttachment(journal, data.Root);
        await using (var db = data.Source.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync(trigger switch
            {
                "reserve_registration_insert" => "DROP TRIGGER reserve_registration_insert;",
                "protect_audit_delete" => "DROP TRIGGER protect_audit_delete;",
                "reserve_order_insert" => "DROP TRIGGER reserve_order_insert;",
                "protect_order_reservation_delete" => "DROP TRIGGER protect_order_reservation_delete;",
                "reserve_trip_order_insert" => "DROP TRIGGER reserve_trip_order_insert;",
                "validate_trip_update" => "DROP TRIGGER validate_trip_update;",
                _ => throw new ArgumentException("Unknown test trigger.")
            });
        var path = Path.Combine(data.Root, "rejected.journalbackup");
        await Assert.ThrowsAsync<InvalidDataException>(() => journal.CreateBackup(path));
        Assert.False(File.Exists(path)); Assert.Null(journal.LastBackup);
        Assert.Single((await journal.GetDocument(document.Id)).Attachments);
    }

    public static IEnumerable<object[]> IncompatibleValues()
    {
        using var model = ValueModel();
        foreach (var table in model.Model.GetRelationalModel().Tables)
            foreach (var column in table.Columns.Where(c =>
                (Nullable.GetUnderlyingType(c.PropertyMappings.Single().Property.ClrType) ?? c.PropertyMappings.Single().Property.ClrType) == typeof(DateTimeOffset)))
                foreach (var value in new[] { "-1", "3155378976000000000" })
                    yield return [table.Name, column.Name, value];
        foreach (var value in new[] { "'2026-99-99'", "'2026-02-29'", "'2026-04-31'", "'2026-1-01'" })
            yield return ["documents", "registration_date", value];
        foreach (var value in new[] { "'2026-02-30'", "'0000-01-01'", "'10000-01-01'", "''", "X'323032362D30312D3031'" })
            yield return ["documents", "incoming_date", value];
        yield return ["document_employees", "transfer_date", "'2026-02-30'"];
        yield return ["document_trips", "trip_from", "'2026-02-30'"];
        yield return ["document_trips", "trip_to", "'2026-02-30'"];
        yield return ["documents", "version", "2147483648"];
        yield return ["audit", "registration_year", "2147483648"];
        yield return ["registered_mail_folders", "owner_year", "2147483648"];
        yield return ["registered_mail_folders", "move_number", "1.5"];
        yield return ["documents", "amount_kopecks", "1.5"];
        yield return ["documents", "amount_kopecks", "9223372036854775808"];
        yield return ["documents", "amount_kopecks", "'not-a-number'"];
        yield return ["audit", "actor_id", "'not-a-guid'"];
        yield return ["audit", "document_id", "''"];
        yield return ["audit", "actor_id", "lower(actor_id)"];
        yield return ["audit", "actor_id", "X'00112233445566778899AABBCCDDEEFF'"];
        yield return ["documents", "is_archived", "-1"];
        yield return ["employees", "is_active", "2"];
        yield return ["employees", "is_active", "1.5"];
        yield return ["registered_mail_folders", "folder_ready", "2"];
        yield return ["employees", "full_name", "X'0001'"];
        yield return ["audit", "nomenclature_code", "'99'"];
        yield return ["documents", "memo_type", "'unknown'"];
        yield return ["registered_mail_folders", "owner_code", "'99'"];
        yield return ["registered_mail_folders", "move_code", "'99'"];
        yield return ["registered_mail_folders", "token", "'not-a-guid-token'"];
        yield return ["registered_mail_folders", "move_directory_id", "'not-an-identity'"];
        yield return ["attachments", "copy_hash", "'not-a-sha256'"];
        yield return ["attachments", "local_hash", "'not-a-sha256'"];
        yield return ["attachments", "local_hash", "'" + new string('a', 64) + "'"];
        yield return ["attachments", "copy_hash", "'" + new string('a', 64) + "'"];
        yield return ["customer_orders", "title", "char(9,160,12288)"];
        yield return ["customer_orders", "customer", "'Заказчик '"];
        yield return ["__EFMigrationsHistory", "ProductVersion", "X'0001'"];
        yield return ["sqlite_sequence", "seq", "'not-an-integer'"];
        yield return ["sqlite_sequence", "seq", "NULL"];
        yield return ["sqlite_sequence", "seq", "-1"];
        yield return ["sqlite_sequence", "name", "'unknown_table'"];
    }

    [Theory][MemberData(nameof(IncompatibleValues))]
    public async Task Typed_corruption_with_authentic_DDL_and_rehashed_manifest_is_never_verified(string table, string column, string value)
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal();
        using var keeper = new SqliteConnection(data.Source.ConnectionString); keeper.Open();
        using var pinned = keeper.BeginTransaction(deferred: true);
        using (var command = keeper.CreateCommand()) { command.Transaction = pinned; command.CommandText = "SELECT COUNT(*) FROM documents;"; command.ExecuteScalar(); }
        await SeedValueTables(data);
        var original = Path.Combine(data.Root, "typed-original.journalbackup"); await journal.CreateBackup(original);
        var entries = ReadZip(original);
        MutateValues(entries, Path.Combine(data.Root, "mutated.db"), $"UPDATE \"{table}\" SET \"{column}\"={value};",
            ignoreChecks: table == "customer_orders" && column == "title");
        var damaged = Path.Combine(data.Root, "typed-damaged.journalbackup"); WriteZip(damaged, entries, null);
        var archiveBefore = HashFile(damaged); var originalBefore = HashFile(original);
        var dbBefore = ReadShared(data.Source.DatabasePath); var walBefore = ReadShared(data.Source.DatabasePath + "-wal");
        var blobs = Directory.GetFiles(data.Config["Storage:Root"]!, "*", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
        var last = journal.LastBackup;
        var destination = Path.Combine(data.Root, "typed-rejected");
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => journal.RestoreBackup(damaged, destination).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains($"{table}.{column}", failure.Message);
        Assert.False(File.Exists(Path.Combine(destination, "RESTORE-VERIFIED.txt")));
        Assert.False(Directory.Exists(Path.Combine(destination, "files"))); // Refuse before publishing even an attachment.
        Assert.Equal(archiveBefore, HashFile(damaged)); Assert.Equal(originalBefore, HashFile(original));
        Assert.Equal(dbBefore, ReadShared(data.Source.DatabasePath)); Assert.Equal(walBefore, ReadShared(data.Source.DatabasePath + "-wal"));
        foreach (var (path, bytes) in blobs) Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Same(last, journal.LastBackup);
    }

    [Fact] public async Task Every_mapped_scalar_column_is_validated_including_legacy_and_nullable_columns()
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal(); await SeedValueTables(data);
        var project = Assert.Single((await journal.SearchCustomerOrders()).Items);
        var input = Path.Combine(data.Root, "project-scalar.bin");
        await File.WriteAllBytesAsync(input, [1]);
        await journal.SetRegisteredMailRoot(Path.Combine(data.Root, "project-copy-offline"));
        await journal.UploadProjectAttachment(project.Id, input);
        var original = Path.Combine(data.Root, "all-columns.journalbackup"); await journal.CreateBackup(original);
        var path = Path.Combine(data.Root, "all-columns.db"); MutateValues(ReadZip(original), path, "");
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()); connection.Open();
        UnicodeSqliteInterceptor.Configure(connection);
        Assert.Equal(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_db_config(connection.Handle!, SQLitePCL.raw.SQLITE_DBCONFIG_ENABLE_TRIGGER, 0, out _));
        using var model = ValueModel();
        var checkedColumns = 0;
        foreach (var table in model.Model.GetRelationalModel().Tables)
        {
            using (var count = connection.CreateCommand()) { count.CommandText = $"SELECT COUNT(*) FROM \"{table.Name}\";"; Assert.NotEqual(0L, count.ExecuteScalar()); }
            foreach (var column in table.Columns)
            {
                var type = Nullable.GetUnderlyingType(column.PropertyMappings.Single().Property.ClrType) ?? column.PropertyMappings.Single().Property.ClrType;
                var bad = type == typeof(DateTimeOffset) ? "-1" : type == typeof(DateOnly) ? "'2026-99-99'" :
                    type == typeof(Guid) ? "printf('invalid-guid-%d',rowid)" : type == typeof(bool) ? "2" :
                    type == typeof(NetworkDeletionState) ? "3" :
                    type == typeof(int) ? "2147483648" : type == typeof(long) ? "'not-integer'" : "X'0001'";
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA query_only=OFF; PRAGMA foreign_keys=OFF; PRAGMA ignore_check_constraints=ON; SAVEPOINT corrupt_value;";
                command.ExecuteNonQuery();
                try
                {
                    command.CommandText = $"UPDATE \"{table.Name}\" SET \"{column.Name}\"={bad} WHERE rowid=(SELECT rowid FROM \"{table.Name}\" LIMIT 1);";
                    try { command.ExecuteNonQuery(); }
                    catch (SqliteException ex) when (table.Name == "audit" && column.Name == "id" && ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_MISMATCH)
                    {
                        checkedColumns++; continue; // INTEGER PRIMARY KEY rejects an invalid storage class in SQLite itself.
                    }
                    using var guard = new BackupDatabaseGuard(connection, default);
                    var error = Assert.Throws<InvalidDataException>(() => guard.RequireValues(model.Model));
                    Assert.Contains($"{table.Name}.{column.Name}", error.Message);
                    checkedColumns++;
                }
                finally { command.CommandText = "ROLLBACK TO corrupt_value; RELEASE corrupt_value;"; command.ExecuteNonQuery(); }
            }
        }
        Assert.Equal(model.Model.GetRelationalModel().Tables.Sum(t => t.Columns.Count()), checkedColumns);
        output.WriteLine($"All {checkedColumns} EF scalar columns exercised; SQLite itself enforces the audit INTEGER PRIMARY KEY.");
    }

    [Theory]
    [InlineData("UPDATE documents SET amount_kopecks=NULL WHERE memo_type='payment';")]
    [InlineData("UPDATE documents SET amount_kopecks=0 WHERE memo_type='payment';")]
    [InlineData("UPDATE audit SET registration_year=NULL WHERE registration_number IS NOT NULL;")]
    [InlineData("UPDATE audit SET registration_year=1899 WHERE registration_number IS NOT NULL;")]
    [InlineData("UPDATE audit SET is_memo=1,is_outgoing=1 WHERE registration_year IS NULL;")]
    [InlineData("UPDATE audit SET nomenclature_code='01' WHERE registration_year IS NULL;")]
    [InlineData("UPDATE registered_mail_folders SET owner_year=2026;")]
    [InlineData("UPDATE registered_mail_folders SET move_number=1;")]
    [InlineData("UPDATE registered_mail_folders SET move_year=10000,move_number=1;")]
    [InlineData("UPDATE registered_mail_folders SET owner_year=1900,owner_number=0;")]
    [InlineData("UPDATE documents SET developer='Одновременно с сотрудником' WHERE is_order=1;")]
    [InlineData("UPDATE documents SET is_order=1 WHERE is_memo=1;")]
    [InlineData("UPDATE documents SET content='Недопустимое содержание' WHERE is_order=1;")]
    [InlineData("UPDATE audit SET is_order=1 WHERE is_memo=1;")]
    [InlineData("DELETE FROM order_registration_reservations;")]
    [InlineData("DELETE FROM order_annual_counters;")]
    [InlineData("UPDATE registered_mail_folders SET is_order=1;")]
    [InlineData("DELETE FROM trip_order_registration_reservations;")]
    [InlineData("DELETE FROM trip_order_annual_counters;")]
    [InlineData("UPDATE documents SET is_trip_order=1 WHERE is_order=1;")]
    [InlineData("UPDATE documents SET content='Недопустимое содержание' WHERE is_trip_order=1;")]
    [InlineData("UPDATE audit SET is_trip_order=1 WHERE is_memo=1;")]
    [InlineData("UPDATE registered_mail_folders SET is_trip_order=1;")]
    [InlineData("UPDATE document_trips SET document_id=(SELECT id FROM documents WHERE is_order=1);")]
    public async Task Invalid_domain_ranges_nullable_pairs_and_enum_combinations_are_not_verified(string sql)
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal(); await SeedValueTables(data);
        var original = Path.Combine(data.Root, "domain-original.journalbackup"); await journal.CreateBackup(original);
        var entries = ReadZip(original); MutateValues(entries, Path.Combine(data.Root, "domain.db"), sql);
        var archive = Path.Combine(data.Root, "domain-invalid.journalbackup"); WriteZip(archive, entries, null);
        var destination = Path.Combine(data.Root, "domain-rejected");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => journal.RestoreBackup(archive, destination).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("Нарушены", error.Message);
        Assert.False(File.Exists(Path.Combine(destination, "RESTORE-VERIFIED.txt"))); Assert.False(Directory.Exists(Path.Combine(destination, "files")));
    }

    [Theory][InlineData("employee-free")][InlineData("employee-employee")][InlineData("free-free")]
    public async Task Duplicate_trip_people_with_authentic_schema_and_rehashed_manifest_are_rejected_after_name_resolution(string kind)
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal();
        await journal.SaveEmployee(null, new("Иванов Иван", true)); var employee = Assert.Single(await journal.Employees());
        Guid? otherId = null;
        if (kind == "employee-employee")
        {
            await journal.SaveEmployee(null, new("Петров Пётр", true));
            otherId = (await journal.Employees()).Single(e => e.Id != employee.Id).Id;
        }
        var document = await WithAttachment(journal, data.Root, new()
        {
            Kind = JournalKind.TripOrder, Title = TripOrder.DefaultTitle,
            Trips = [new(kind == "free-free" ? null : employee.Id, kind == "free-free" ? employee.FullName : ""), new(otherId, otherId.HasValue ? "" : "Петров Пётр")]
        });
        var original = Path.Combine(data.Root, "people-original.journalbackup"); await journal.CreateBackup(original);
        var entries = ReadZip(original);
        var sql = kind == "free-free"
            ? "UPDATE document_trips SET full_name='  пЕтРоВ\u00a0 \u00a0ПЁТР ' WHERE position=0;"
            : $"UPDATE employees SET full_name='  пЕтРоВ\u00a0 \u00a0ПЁТР ' WHERE id='{employee.Id.ToString("D").ToUpperInvariant()}';";
        MutateValues(entries, Path.Combine(data.Root, "duplicate-people.db"), sql);
        var damaged = Path.Combine(data.Root, "duplicate-people.journalbackup"); WriteZip(damaged, entries, null);
        var bytes = File.ReadAllBytes(damaged); var last = journal.LastBackup; var history = (await journal.History(new())).Total;
        var destination = Path.Combine(data.Root, "duplicate-people-rejected");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => journal.RestoreBackup(damaged, destination).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("Нарушены", error.Message);
        Assert.False(File.Exists(Path.Combine(destination, "RESTORE-VERIFIED.txt"))); Assert.False(Directory.Exists(Path.Combine(destination, "files")));
        Assert.Equal(bytes, File.ReadAllBytes(damaged)); Assert.Same(last, journal.LastBackup);
        Assert.Equal(document.Trips, (await journal.GetDocument(document.Id)).Trips);
        Assert.Equal(employee, (await journal.Employees()).Single(e => e.Id == employee.Id));
        Assert.Equal(history, (await journal.History(new())).Total);
        await journal.RestoreBackup(original, Path.Combine(data.Root, "valid-people-restored"));
    }

    [Fact] public async Task Scalar_scan_does_not_stop_at_a_first_row_or_page()
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal(); await SeedValueTables(data);
        var original = Path.Combine(data.Root, "many-rows-original.journalbackup"); await journal.CreateBackup(original);
        var entries = ReadZip(original);
        MutateValues(entries, Path.Combine(data.Root, "many-rows.db"), """
            WITH RECURSIVE n(v) AS (VALUES(1) UNION ALL SELECT v+1 FROM n WHERE v<4096)
            INSERT INTO audit(is_memo,is_outgoing,nomenclature_code,at,actor_id,actor,action,data)
                SELECT 0,0,'',CASE WHEN v=4096 THEN -1 ELSE 0 END,'00112233-4455-6677-8899-AABBCCDDEEFF',
                    'Синтетический актор','Проверка последней строки',printf('%01024d',v) FROM n;
            """);
        var archive = Path.Combine(data.Root, "many-rows-invalid.journalbackup"); WriteZip(archive, entries, null);
        var destination = Path.Combine(data.Root, "many-rows-rejected"); var watch = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => journal.RestoreBackup(archive, destination).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("audit.at", error.Message); Assert.False(File.Exists(Path.Combine(destination, "RESTORE-VERIFIED.txt")));
        output.WriteLine($"A corrupt timestamp after 4095 additional valid 1-KiB rows was rejected in {watch.ElapsedMilliseconds} ms.");
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task Valid_type_boundaries_and_nulls_restore_and_materialize_without_rounding(bool maximum)
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal(); await SeedValueTables(data);
        var original = Path.Combine(data.Root, "boundaries-original.journalbackup"); await journal.CreateBackup(original);
        var entries = ReadZip(original);
        var year = maximum ? 9999 : 1900;
        var date = maximum ? "9999-12-31" : "0001-01-01";
        var ticks = maximum ? DateTimeOffset.MaxValue.UtcTicks : 0;
        using var model = ValueModel();
        var sql = new System.Text.StringBuilder();
        foreach (var table in model.Model.GetRelationalModel().Tables)
            foreach (var column in table.Columns)
                if ((Nullable.GetUnderlyingType(column.PropertyMappings.Single().Property.ClrType) ?? column.PropertyMappings.Single().Property.ClrType) == typeof(DateTimeOffset))
                    sql.AppendLine($"UPDATE \"{table.Name}\" SET \"{column.Name}\"={ticks.ToString(CultureInfo.InvariantCulture)};");
        sql.AppendLine($"""
            UPDATE documents SET registration_year={year},registration_number=9223372036854775807,
                registration_date='{(maximum ? "9999-12-31" : "1900-01-01")}',incoming_date=CASE WHEN is_memo=0 AND is_order=0 AND is_trip_order=0 THEN '{date}' END,version=2147483647;
            UPDATE documents SET amount_kopecks=9223372036854775807 WHERE memo_type='payment';
            UPDATE document_employees SET transfer_date='{date}';
            UPDATE document_trips SET trip_from='{date}',trip_to='{date}';
            UPDATE audit SET registration_year=CASE WHEN registration_year IS NOT NULL THEN {year} END,
                registration_number=CASE WHEN registration_number IS NOT NULL THEN 9223372036854775807 END;
            UPDATE registered_mail_folders SET registration_year={year},registration_number=9223372036854775807,
                owner_year={year},owner_number=9223372036854775807,move_year={year},move_number=9223372036854775807,move_code='';
            """);
        foreach (var table in new[] { "annual_counters", "outgoing_annual_counters", "memo_annual_counters", "order_annual_counters", "trip_order_annual_counters" })
            sql.AppendLine($"UPDATE {table} SET year={year},last_number=9223372036854775807;");
        foreach (var table in new[] { "registration_reservations", "outgoing_registration_reservations", "memo_registration_reservations", "order_registration_reservations", "trip_order_registration_reservations" })
            sql.AppendLine($"UPDATE {table} SET year={year},number=9223372036854775807;");
        MutateValues(entries, Path.Combine(data.Root, "boundaries.db"), sql.ToString());
        var archive = Path.Combine(data.Root, "boundaries.journalbackup"); WriteZip(archive, entries, null);
        var destination = Path.Combine(data.Root, "boundaries-restored");
        Assert.Equal(1, (await journal.RestoreBackup(archive, destination)).AttachmentCount);
        Assert.True(File.Exists(Path.Combine(destination, "RESTORE-VERIFIED.txt")));
        var restored = new Db("Data Source=" + Path.Combine(destination, "journal.db"));
        await using var db = restored.CreateDbContext();
        var documents = await db.Documents.AsNoTracking().ToListAsync(); Assert.Equal(5, documents.Count);
        foreach (var document in documents)
        {
            Assert.Equal(year, document.RegistrationYear); Assert.Equal(long.MaxValue, document.RegistrationNumber);
            Assert.Equal(int.MaxValue, document.Version); Assert.Equal(ticks, document.CreatedAt.UtcTicks); Assert.Equal(ticks, document.UpdatedAt.UtcTicks);
            var detail = await new DocumentStore(restored).Get(document.Id); Assert.Equal(document.RegistrationDate, detail.RegistrationDate);
        }
        var payment = documents.Single(d => d.IsMemo);
        Assert.Equal(long.MaxValue, payment.AmountKopecks); Assert.Null(payment.IncomingDate); Assert.Null(payment.TransferredToId);
        Assert.Equal(long.MaxValue, Memo.ParseAmount(Memo.Amount(payment.AmountKopecks)));
        Assert.Equal(DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture), documents.First(d => !d.IsMemo && !d.IsOrder && !d.IsTripOrder).IncomingDate);
        Assert.Single(await db.Employees.ToListAsync());
        Assert.Equal(DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture), (await db.DocumentEmployees.SingleAsync()).TransferDate);
        Assert.Single(await db.Attachments.ToListAsync());
        Assert.NotEmpty(await db.Audit.ToListAsync()); Assert.Single(await db.FileDeletions.ToListAsync());
        Assert.Single(await db.RegisteredMailSettings.ToListAsync()); Assert.Single(await db.RegisteredMailFolders.ToListAsync());
        Assert.Single(await db.AnnualCounters.ToListAsync()); Assert.Single(await db.OutgoingAnnualCounters.ToListAsync()); Assert.Single(await db.MemoAnnualCounters.ToListAsync());
        Assert.Single(await db.RegistrationReservations.ToListAsync()); Assert.Single(await db.OutgoingRegistrationReservations.ToListAsync()); Assert.Single(await db.MemoRegistrationReservations.ToListAsync());
        Assert.Single(await db.OrderAnnualCounters.ToListAsync()); Assert.Single(await db.OrderRegistrationReservations.ToListAsync());
        Assert.Single(await db.TripOrderAnnualCounters.ToListAsync()); Assert.Single(await db.TripOrderRegistrationReservations.ToListAsync());
        Assert.Equal(DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture), (await db.DocumentTrips.SingleAsync()).From);
        var order = await db.CustomerOrders.SingleAsync();
        var link = await db.CustomerOrderDocuments.SingleAsync();
        Assert.Equal(order.Id, link.OrderId);
        Assert.Equal(documents.Single(d => !d.IsOutgoing && !d.IsMemo && !d.IsOrder && !d.IsTripOrder).Id, link.DocumentId);
    }

    [Theory][InlineData("registration_date", "'2026-99-99'")][InlineData("created_at", "-1")][InlineData("updated_at", "3155378976000000000")]
    public async Task Creation_never_publishes_a_snapshot_with_unreadable_typed_values(string column, string value)
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal();
        await WithAttachment(journal, data.Root, new() { RegistrationDate = new(2026, 1, 1) });
        var original = Path.Combine(data.Root, "before-corruption.journalbackup"); var last = await journal.CreateBackup(original);
        using var keeper = new SqliteConnection(data.Source.ConnectionString); keeper.Open();
        using (var command = keeper.CreateCommand())
        {
            Assert.Equal(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_db_config(keeper.Handle!, SQLitePCL.raw.SQLITE_DBCONFIG_ENABLE_TRIGGER, 0, out _));
            command.CommandText = $"UPDATE documents SET \"{column}\"={value};"; command.ExecuteNonQuery();
        }
        using var pinned = keeper.BeginTransaction(deferred: true);
        using (var command = keeper.CreateCommand()) { command.Transaction = pinned; command.CommandText = "SELECT COUNT(*) FROM documents;"; command.ExecuteScalar(); }
        var before = ReadShared(data.Source.DatabasePath); var walBefore = ReadShared(data.Source.DatabasePath + "-wal");
        var target = Path.Combine(data.Root, "must-not-publish.journalbackup");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => journal.CreateBackup(target));
        Assert.Contains("documents." + column, error.Message); Assert.False(File.Exists(target)); Assert.Same(last, journal.LastBackup);
        Assert.Equal(before, ReadShared(data.Source.DatabasePath)); Assert.Equal(walBefore, ReadShared(data.Source.DatabasePath + "-wal"));
        Assert.Empty(Directory.GetFiles(data.Root, "*.part")); Assert.Empty(Directory.GetDirectories(data.Root, ".documentjournal-backup-*"));
    }

    [Fact] public void Scalar_validation_honors_managed_cancellation_even_without_enough_VM_steps_for_a_callback()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False"); connection.Open();
        using var ct = new CancellationTokenSource(); using var guard = new BackupDatabaseGuard(connection, ct.Token);
        using var model = ValueModel(); ct.Cancel();
        Assert.Throws<OperationCanceledException>(() => guard.RequireValues(model.Model));
        Assert.Throws<OperationCanceledException>(guard.CheckBudget);
    }

    [Fact] public void New_unhandled_scalar_mappings_fail_closed_even_for_an_empty_table()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False"); connection.Open();
        using var guard = new BackupDatabaseGuard(connection, default);
        using var model = new UnknownValueContext(new DbContextOptionsBuilder<UnknownValueContext>().UseSqlite(connection).Options);
        Assert.Contains("Неподдерживаемое сопоставление типа", Assert.Throws<InvalidDataException>(() => guard.RequireValues(model.Model)).Message);
    }

    private static JournalDbContext ValueModel() => new(new DbContextOptionsBuilder<JournalDbContext>().UseSqlite("Data Source=:memory:").Options);

    private static async Task SeedValueTables((LocalJournal Journal, Db Source, FileStore Files, string Root, IConfiguration Config) data)
    {
        await data.Journal.SaveEmployee(null, new("Типизированный сотрудник", true));
        var employee = Assert.Single(await data.Journal.Employees());
        var incoming = await WithAttachment(data.Journal, data.Root, new()
        {
            RegistrationDate = new(2026, 1, 1), IncomingDate = new(2024, 2, 29), Title = "Типизированное входящее",
            Employees = [new(employee.Id, null)]
        });
        var customerOrder = await data.Journal.SaveCustomerOrder(null, 0, new("Типизированный заказ", "", "", ""));
        await data.Journal.LinkCustomerOrderDocument(customerOrder.Id, incoming.Id);
        await data.Journal.Save(null, new() { RegistrationDate = new(2026, 1, 1), Kind = JournalKind.Outgoing, NomenclatureCode = "07", Title = "Исходящее" });
        await data.Journal.Save(null, new()
        {
            RegistrationDate = new(2026, 1, 1), Kind = JournalKind.Memo, MemoType = "payment", AuthorId = employee.Id,
            PaymentRecipient = "Получатель", AmountKopecks = 1
        });
        await data.Journal.Save(null, new() { RegistrationDate = new(2026, 1, 1), Kind = JournalKind.Order, DeveloperId = employee.Id, Title = "Приказ" });
        await data.Journal.Save(null, new() { RegistrationDate = new(2026, 1, 1), Kind = JournalKind.TripOrder, Title = TripOrder.DefaultTitle,
            Trips = [new(employee.Id)] });
        await using var db = data.Source.CreateDbContext();
        db.RegisteredMailSettings.Add(new() { Root = Path.Combine(data.Root, "offline-shared") });
        db.RegisteredMailFolders.Add(new() { DocumentId = incoming.Id, Root = Path.Combine(data.Root, "offline-shared"), Year = incoming.Year, Number = incoming.Number });
        await db.SaveChangesAsync();
    }

    private static void MutateValues(Dictionary<string, byte[]> entries, string path, string sql, bool ignoreChecks = false)
    {
        File.WriteAllBytes(path, entries["journal.db"]);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open(); UnicodeSqliteInterceptor.Configure(connection);
            Assert.Equal(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_db_config(connection.Handle!, SQLitePCL.raw.SQLITE_DBCONFIG_ENABLE_TRIGGER, 0, out _));
            // Seed the queue only in the extracted snapshot, never race LocalJournal's live cleanup worker.
            using var command = connection.CreateCommand();
            command.CommandText = (ignoreChecks ? "PRAGMA ignore_check_constraints=ON;" : "") +
                "INSERT INTO file_deletions(storage_key) VALUES ('11111111111111111111111111111111/22222222222222222222222222222222');" + sql;
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA integrity_check;"; Assert.Equal("ok", command.ExecuteScalar());
            command.CommandText = "SELECT 1 FROM pragma_foreign_key_check LIMIT 1;"; Assert.Null(command.ExecuteScalar());
            using var guard = new BackupDatabaseGuard(connection, default); guard.RequireSchema();
        }
        entries["journal.db"] = File.ReadAllBytes(path);
        Rehash(entries, JsonSerializer.Deserialize<BackupManifest>(entries["manifest.json"])!, "journal.db");
    }

    private sealed class UnknownValueContext(DbContextOptions<UnknownValueContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) => model.Entity<UnknownValue>().HasKey(x => x.Id);
    }
    private sealed class UnknownValue
    {
        public int Id { get; set; }
        public decimal Amount { get; set; }
    }

    [Fact] public void SQLite_validation_budget_interrupts_work_and_disables_views_triggers_and_extensions()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False"); connection.Open();
        using (var setup = connection.CreateCommand()) { setup.CommandText = "CREATE TABLE numbers(n); INSERT INTO numbers VALUES(1),(2),(3),(4),(5),(6),(7),(8),(9),(10); CREATE VIEW loop AS WITH RECURSIVE n(v) AS (VALUES(1) UNION ALL SELECT v+1 FROM n) SELECT * FROM n;"; setup.ExecuteNonQuery(); }
        using var ct = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        using var guard = new BackupDatabaseGuard(connection, ct.Token);
        foreach (var (setting, expected) in new[]
        {
            (SQLitePCL.raw.SQLITE_DBCONFIG_DEFENSIVE, 1), (SQLitePCL.raw.SQLITE_DBCONFIG_TRUSTED_SCHEMA, 0),
            (SQLitePCL.raw.SQLITE_DBCONFIG_ENABLE_VIEW, 0), (SQLitePCL.raw.SQLITE_DBCONFIG_ENABLE_TRIGGER, 0),
            (SQLitePCL.raw.SQLITE_DBCONFIG_ENABLE_LOAD_EXTENSION, 0)
        })
        {
            Assert.Equal(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_db_config(connection.Handle!, setting, -1, out var actual));
            Assert.Equal(expected, actual);
        }
        using var command = connection.CreateCommand(); command.CommandText = "SELECT * FROM loop;";
        Assert.Throws<SqliteException>(() => command.ExecuteScalar());
        command.CommandText = "SELECT load_extension('must-not-load');";
        Assert.Throws<SqliteException>(() => command.ExecuteScalar());
        command.CommandText = "SELECT count(*) FROM numbers a,numbers b,numbers c,numbers d,numbers e,numbers f,numbers g,numbers h,numbers i,numbers j;";
        var watch = Stopwatch.StartNew();
        var error = Assert.Throws<SqliteException>(() => command.ExecuteScalar());
        Assert.Equal(SQLitePCL.raw.SQLITE_INTERRUPT, error.SqliteErrorCode);
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(3));
    }

    [Theory][InlineData(true)][InlineData(false)]
    public async Task Oversized_metadata_is_stopped_with_bounded_allocation_before_materializing_the_whole_directory(bool zip64)
    {
        var data = NewJournal(); using var journal = data.Journal;
        var path = Path.Combine(data.Root, "hostile.journalbackup");
        WriteHostileDirectory(path, zip64);
        var allocated = MeasureRejectedDirectory(path);
        output.WriteLine($"Metadata attack ZIP64={zip64}: {allocated} managed bytes allocated; at most {BackupReadStream.MaxMetadataBytes} input bytes read before refusal.");
        Assert.InRange(allocated, 1, 256L * 1024 * 1024);
        var hash = HashFile(path);
        var target = Path.Combine(data.Root, "not-created");
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => journal.RestoreBackup(path, target));
        Assert.Contains("лимит чтения метаданных", failure.Message);
        Assert.False(Directory.Exists(target)); Assert.False(File.Exists(data.Source.DatabasePath));
        Assert.Equal(hash, HashFile(path)); Assert.Null(journal.LastBackup);
    }

    [Fact] public async Task A_small_valid_ZIP64_archive_restores_through_the_same_metadata_budget()
    {
        var data = NewJournal(); using var journal = data.Journal; await journal.OpenLocal();
        await WithAttachment(journal, data.Root);
        var path = Path.Combine(data.Root, "normal.journalbackup"); await journal.CreateBackup(path);
        var bytes = File.ReadAllBytes(path);
        var footer = bytes[^22..];
        Assert.Equal(0x06054b50U, BinaryPrimitives.ReadUInt32LittleEndian(footer));
        using var contents = new MemoryStream();
        contents.Write(bytes.AsSpan(0, bytes.Length - 22));
        using (var writer = new BinaryWriter(contents, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            WriteZip64End(writer, (ulong)(bytes.Length - 22), BinaryPrimitives.ReadUInt16LittleEndian(footer.AsSpan(10)),
                BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(12)), BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(16)));
            BinaryPrimitives.WriteUInt16LittleEndian(footer.AsSpan(8), ushort.MaxValue);
            BinaryPrimitives.WriteUInt16LittleEndian(footer.AsSpan(10), ushort.MaxValue);
            writer.Write(footer);
        }
        var zip64 = Path.Combine(data.Root, "valid-zip64.journalbackup"); File.WriteAllBytes(zip64, contents.ToArray());
        using (var zip = ZipFile.OpenRead(zip64)) Assert.Equal(3, zip.Entries.Count);
        Assert.Equal(1, (await journal.RestoreBackup(zip64, Path.Combine(data.Root, "zip64-restored"))).AttachmentCount);
    }

    private static string RecursiveView(string table, string column) =>
        $"DROP TABLE {table}; CREATE VIEW {table} AS WITH RECURSIVE n(v) AS (VALUES(1) UNION ALL SELECT v+1 FROM n) SELECT CAST(v AS TEXT) AS {column} FROM n;";

    private static byte[] HashFile(string path) { using var stream = File.OpenRead(path); return SHA256.HashData(stream); }

    private static long MeasureRejectedDirectory(string path)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        using var input = File.OpenRead(path);
        using var bounded = new BackupReadStream(input, default);
        using var zip = new ZipArchive(bounded, ZipArchiveMode.Read);
        var error = Assert.Throws<InvalidDataException>(() => _ = zip.Entries.Count);
        Assert.Contains("лимит чтения метаданных", error.Message);
        Assert.Equal(BackupReadStream.MaxMetadataBytes, bounded.MetadataBytesRead);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static void WriteHostileDirectory(string path, bool zip64)
    {
        // Synthetic central headers only; no attacker-controlled parser is used by production code.
        var count = zip64 ? 500_000 : 512;
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream);
        var header = new byte[zip64 ? 54 : 46 + ushort.MaxValue];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0x02014b50);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(28), (ushort)(header.Length - 46));
        Array.Fill(header, (byte)'x', 46, header.Length - 46);
        for (var i = 0; i < count; i++)
        {
            if (zip64) System.Text.Encoding.ASCII.GetBytes(i.ToString("X8"), header.AsSpan(46));
            writer.Write(header);
        }
        var directorySize = (uint)stream.Position;
        if (zip64) WriteZip64End(writer, (ulong)stream.Position, long.MaxValue, directorySize, 0);
        writer.Write(0x06054b50U); writer.Write(0); writer.Write((ushort)(zip64 ? ushort.MaxValue : count));
        writer.Write((ushort)(zip64 ? ushort.MaxValue : count)); writer.Write(directorySize); writer.Write(0); writer.Write((ushort)0);
    }

    private static void WriteZip64End(BinaryWriter writer, ulong recordOffset, ulong count, ulong size, ulong start)
    {
        writer.Write(0x06064b50U); writer.Write(44UL); writer.Write((ushort)45); writer.Write((ushort)45);
        writer.Write(0); writer.Write(0); writer.Write(count); writer.Write(count); writer.Write(size); writer.Write(start);
        writer.Write(0x07064b50U); writer.Write(0); writer.Write(recordOffset); writer.Write(1);
    }

    private static Dictionary<string, byte[]> ReadZip(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return zip.Entries.ToDictionary(e => e.FullName, e => { using var stream = e.Open(); using var bytes = new MemoryStream(); stream.CopyTo(bytes); return bytes.ToArray(); });
    }

    private static byte[] ReadShared(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new MemoryStream(); input.CopyTo(output); return output.ToArray();
    }

    private static void WriteZip(string path, Dictionary<string, byte[]> entries, string? symlink)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, bytes) in entries)
        {
            var entry = zip.CreateEntry(name);
            if (name == symlink) entry.ExternalAttributes = unchecked((int)0xA1FF0000);
            using var output = entry.Open(); output.Write(bytes);
        }
    }

    private static void Rehash(Dictionary<string, byte[]> entries, BackupManifest manifest, string path)
    {
        var index = manifest.Files.FindIndex(e => e.Path == path);
        manifest.Files[index] = manifest.Files[index] with { Length = entries[path].Length, Sha256 = Convert.ToHexString(SHA256.HashData(entries[path])) };
        entries["manifest.json"] = JsonSerializer.SerializeToUtf8Bytes(manifest);
    }
}
