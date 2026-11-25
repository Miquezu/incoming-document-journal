using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Journal.Contracts;
using Journal.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class RegisteredMailMoveTests(SqliteFixture f)
{
    private async Task<(LocalJournal Journal, Db Source, IConfiguration Config, string Root, string Share, DocumentDetail Document)> NewJournal(bool correct = true)
    {
        var root = Path.Combine(f.RunRoot, "move_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root);
        var config = Configuration(source, root);
        var journal = new LocalJournal(config);
        await journal.OpenLocal();
        var parent = Path.Combine(root, "Общая почта"); Directory.CreateDirectory(parent);
        await journal.SetRegisteredMailRoot(parent);
        var share = await journal.RegisteredMailRoot();
        var document = await journal.Save(null, new() { RegistrationDate = new(2470, 1, 1), Title = "Не менять" });
        var original = Path.Combine(root, "original.bin"); await File.WriteAllBytesAsync(original, [1, 2, 3]);
        await journal.Upload(document.Id, document.Version, original); document = await journal.GetDocument(document.Id);
        Assert.Null(await journal.ConfirmSharedCopy(document.Id, document.Version, share));
        if (correct) document = await journal.CorrectRegistration(document.Id, new(new(2471, 2, 3), 2471, 25, "Исправление", document.Version, true));
        return (journal, source, config, root, share, document);
    }

    private static IConfiguration Configuration(Db source, string root) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["ConnectionStrings:Database"] = source.ConnectionString, ["Storage:Root"] = Path.Combine(root, "files") }).Build();
    private static SharedFolderMove Request(DocumentDetail document) => new(document.Version, document.SharedCopy!.Folder, document.SharedCopy.MoveTargetFolder!);
    private static Dictionary<string, byte[]> Snapshot(string directory) => Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
        .ToDictionary(p => Path.GetRelativePath(directory, p), File.ReadAllBytes);
    private static void AssertSnapshot(Dictionary<string, byte[]> expected, string directory)
    {
        var actual = Snapshot(directory); Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var pair in expected) Assert.Equal(pair.Value, actual[pair.Key]);
    }

    [Fact] public async Task Separate_move_preserves_bytes_immutable_marker_local_sources_pending_attachments_and_supports_a_second_move()
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var d = data.Document; var request = Request(d);
        var nested = Path.Combine(request.SourceFolder, "Дополнительно"); Directory.CreateDirectory(nested); File.WriteAllBytes(Path.Combine(nested, "canary.bin"), [9]);
        var before = Snapshot(request.SourceFolder);
        var pendingSource = Path.Combine(data.Root, "pending.bin"); File.WriteAllBytes(pendingSource, [4, 5]);
        Assert.NotNull(await journal.Upload(d.Id, d.Version, pendingSource)); d = await journal.GetDocument(d.Id);
        var attachments = d.Attachments.Select(a => a.Id).ToArray(); request = Request(d);
        var warning = await journal.MoveSharedFolder(d.Id, request); Assert.True(warning is null, warning);
        Assert.False(Directory.Exists(request.SourceFolder)); AssertSnapshot(before, request.TargetFolder);
        var moved = await journal.GetDocument(d.Id);
        Assert.Equal(d.Version, moved.Version); Assert.Equal(d.CreatedAt, moved.CreatedAt); Assert.Equal("Не менять", moved.Title);
        Assert.Equal(attachments, moved.Attachments.Select(a => a.Id)); Assert.Equal(1, moved.SharedCopy!.Copied); Assert.True(moved.SharedCopy.NeedsRetry);
        Assert.False(moved.SharedCopy.RegistrationMismatch); Assert.False(moved.SharedCopy.MovePending); Assert.Equal(request.TargetFolder, moved.SharedCopy.Folder);
        Assert.False(File.Exists(Path.Combine(request.TargetFolder, "pending.bin"))); // Moving never performs copying.
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(data.Root, "original.bin")));
        Assert.Equal(new byte[] { 4, 5 }, File.ReadAllBytes(pendingSource));
        foreach (var attachment in moved.Attachments)
            Assert.True(File.Exists(Path.Combine(data.Root, "files", d.Id.ToString("N"), attachment.Id.ToString("N"))));
        Assert.Null(await journal.RetrySharedCopy(d.Id));
        moved = await journal.CorrectRegistration(d.Id, new(new(2471, 3, 4), 2471, 30, "Второй перенос в том же году", moved.Version, true));
        var second = Request(moved); Assert.Null(await journal.MoveSharedFolder(d.Id, second)); Assert.Null(await journal.RetrySharedCopy(d.Id));
        Assert.Equal(before[RegisteredMailStore.OwnerFile], File.ReadAllBytes(Path.Combine(second.TargetFolder, RegisteredMailStore.OwnerFile)));
        Assert.Equal(new byte[] { 4, 5 }, File.ReadAllBytes(Path.Combine(second.TargetFolder, "pending.bin")));
        Assert.False((await journal.GetDocument(d.Id)).SharedCopy!.NeedsRetry);
        Assert.Equal(2, (await journal.History(new() { DocumentId = d.Id })).Items.Count(a => a.Action == "Перенос общей папки"));
    }

    [Theory][InlineData("directory")][InlineData("copied-marker")][InlineData("file")]
    public async Task Occupied_destination_is_never_claimed_merged_replaced_or_deleted_and_can_be_retried(string kind)
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var d = data.Document; var request = Request(d); var old = Snapshot(request.SourceFolder);
        Directory.CreateDirectory(Path.GetDirectoryName(request.TargetFolder)!);
        if (kind == "file") File.WriteAllBytes(request.TargetFolder, [9, 8]);
        else
        {
            Directory.CreateDirectory(request.TargetFolder); File.WriteAllBytes(Path.Combine(request.TargetFolder, "foreign.bin"), [9, 8]);
            if (kind == "copied-marker") File.WriteAllBytes(Path.Combine(request.TargetFolder, RegisteredMailStore.OwnerFile), old[RegisteredMailStore.OwnerFile]);
        }
        var foreign = kind == "file" ? null : Snapshot(request.TargetFolder);
        Assert.NotNull(await journal.MoveSharedFolder(d.Id, request)); AssertSnapshot(old, request.SourceFolder);
        if (foreign is not null) AssertSnapshot(foreign, request.TargetFolder); else Assert.Equal(new byte[] { 9, 8 }, File.ReadAllBytes(request.TargetFolder));
        d = await journal.GetDocument(d.Id); Assert.True(d.SharedCopy!.MovePending); Assert.NotNull(d.SharedCopy.MoveError); Assert.NotNull(d.SharedCopy.MoveAttemptAt);
        Assert.NotNull(await journal.RetrySharedCopy(d.Id)); AssertSnapshot(old, request.SourceFolder);
        // Only this freshly-created test canary is relocated, never deleted or a user's folder.
        if (kind == "file") File.Move(request.TargetFolder, request.TargetFolder + ".held"); else Directory.Move(request.TargetFolder, request.TargetFolder + ".held");
        Assert.Null(await journal.MoveSharedFolder(d.Id, Request(d))); AssertSnapshot(old, request.TargetFolder);
        if (foreign is not null) AssertSnapshot(foreign, request.TargetFolder + ".held"); else Assert.Equal(new byte[] { 9, 8 }, File.ReadAllBytes(request.TargetFolder + ".held"));
    }

    [Fact] public async Task Offline_share_leaves_a_durable_plan_no_implicit_startup_move_and_explicit_retry_after_reconnection()
    {
        var data = await NewJournal(); var d = data.Document; var request = Request(d); var before = Snapshot(request.SourceFolder);
        using (var journal = data.Journal)
        {
            Directory.Move(data.Share, data.Share + ".offline-test");
            Assert.NotNull(await journal.MoveSharedFolder(d.Id, request)); Assert.False(Directory.Exists(data.Share));
            Assert.True((await journal.GetDocument(d.Id)).SharedCopy!.MovePending);
        }
        using var restarted = new LocalJournal(data.Config); await restarted.OpenLocal();
        Assert.False(Directory.Exists(data.Share)); d = await restarted.GetDocument(d.Id); Assert.NotNull(d.SharedCopy!.MoveError);
        Directory.Move(data.Share + ".offline-test", data.Share);
        AssertSnapshot(before, request.SourceFolder); Assert.False(Directory.Exists(request.TargetFolder));
        Assert.Null(await restarted.MoveSharedFolder(d.Id, Request(d))); AssertSnapshot(before, request.TargetFolder);
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task Lost_SQLite_ack_recovers_only_the_original_directory_not_a_clone_and_preserves_the_plan_across_restart(bool substituteClone)
    {
        var data = await NewJournal(); var d = data.Document; var request = Request(d); var before = Snapshot(request.SourceFolder);
        using (var journal = data.Journal)
        {
            await using var db = data.Source.CreateDbContext();
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_move_audit BEFORE INSERT ON audit WHEN NEW.action='Перенос общей папки' BEGIN SELECT RAISE(ABORT,'Test lost acknowledgement'); END");
            Assert.NotNull(await journal.MoveSharedFolder(d.Id, request));
            Assert.False(Directory.Exists(request.SourceFolder)); AssertSnapshot(before, request.TargetFolder);
            d = await journal.GetDocument(d.Id); Assert.True(d.SharedCopy!.MovePending); Assert.Equal(request.SourceFolder, d.SharedCopy.Folder);
            Assert.NotNull((await db.RegisteredMailFolders.AsNoTracking().SingleAsync()).MoveDirectoryId);
            Assert.NotNull(await journal.RetrySharedCopy(d.Id)); Assert.False(Directory.Exists(request.SourceFolder));
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.CorrectRegistration(d.Id, new(new(2472, 1, 1), 2472, 40, "Пока перенос не завершён", d.Version, true)))).Status);
            d = await journal.Save(d.Id, new() { RegistrationDate = d.RegistrationDate, Version = d.Version, Title = "Правка разрешена" });
            var pending = Path.Combine(data.Root, "later.bin"); File.WriteAllBytes(pending, [6]);
            Assert.NotNull(await journal.Upload(d.Id, d.Version, pending)); d = await journal.GetDocument(d.Id);
            await journal.Archive(d.Id, d.Version, true); d = await journal.GetDocument(d.Id);
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.Delete(d.Id, d.Version))).Status);
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_move_audit");
        }
        using var restarted = new LocalJournal(data.Config); await restarted.OpenLocal();
        d = await restarted.GetDocument(d.Id); Assert.True(d.IsArchived); Assert.True(d.SharedCopy!.MovePending);
        Assert.False(Directory.Exists(request.SourceFolder)); AssertSnapshot(before, request.TargetFolder);
        if (substituteClone)
        {
            Directory.Move(request.TargetFolder, request.TargetFolder + ".original-test"); Directory.CreateDirectory(request.TargetFolder);
            foreach (var pair in before) File.WriteAllBytes(Path.Combine(request.TargetFolder, pair.Key), pair.Value);
            Assert.NotNull(await restarted.MoveSharedFolder(d.Id, Request(d))); Assert.True((await restarted.GetDocument(d.Id)).SharedCopy!.MovePending);
            AssertSnapshot(before, request.TargetFolder); AssertSnapshot(before, request.TargetFolder + ".original-test");
            Directory.Move(request.TargetFolder, request.TargetFolder + ".clone-test"); Directory.Move(request.TargetFolder + ".original-test", request.TargetFolder);
        }
        Assert.Null(await restarted.MoveSharedFolder(d.Id, Request(d)));
        d = await restarted.GetDocument(d.Id); Assert.False(d.SharedCopy!.MovePending); Assert.Equal(request.TargetFolder, d.SharedCopy.Folder);
        Assert.Null(await restarted.RetrySharedCopy(d.Id)); Assert.Equal(2, (await restarted.GetDocument(d.Id)).SharedCopy!.Copied);
        var output = Path.Combine(data.Root, "download.bin"); await restarted.Download(d.Id, d.Attachments.First(a => a.FileName == "original.bin").Id, output);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(output));
        var audit = Assert.Single((await restarted.History(new() { DocumentId = d.Id })).Items, a => a.Action == "Перенос общей папки");
        Assert.Contains("\"Recovered\":true", audit.Data);
        foreach (var pair in before) Assert.Equal(pair.Value, File.ReadAllBytes(Path.Combine(request.TargetFolder, pair.Key)));
        if (substituteClone) AssertSnapshot(before, request.TargetFolder + ".clone-test");
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task Missing_or_foreign_marker_blocks_move_without_creating_a_replacement(bool foreign)
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var d = data.Document; var request = Request(d);
        var marker = Path.Combine(request.SourceFolder, RegisteredMailStore.OwnerFile); File.Move(marker, marker + ".held-test");
        if (foreign) File.WriteAllText(marker, "Not this document");
        var before = Snapshot(request.SourceFolder);
        Assert.NotNull(await journal.MoveSharedFolder(d.Id, request)); AssertSnapshot(before, request.SourceFolder); Assert.False(Directory.Exists(request.TargetFolder));
        if (foreign) File.Move(marker, marker + ".foreign-test");
        File.Move(marker + ".held-test", marker);
        Assert.Null(await journal.MoveSharedFolder(d.Id, Request(await journal.GetDocument(d.Id))));
    }

    [Fact] public async Task Versions_exact_UI_paths_and_traversal_are_checked_but_all_local_instances_can_move()
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var d = data.Document; var request = Request(d); var before = Snapshot(request.SourceFolder);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.MoveSharedFolder(d.Id, request with { Version = d.Version + 1 }))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.MoveSharedFolder(d.Id, request with { SourceFolder = request.SourceFolder + "-wrong" }))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.MoveSharedFolder(d.Id, request with { TargetFolder = Path.Combine(data.Share, "2471", "26") }))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.MoveSharedFolder(d.Id, request with { TargetFolder = Path.Combine(data.Share, "unused", "..", "2471", "25") }))).Status);
        using var otherInstance = new LocalJournal(data.Config); await otherInstance.OpenLocal();
        Assert.Equal(request.TargetFolder, (await otherInstance.GetDocument(d.Id)).SharedCopy!.MoveTargetFolder);
        Assert.False((await journal.GetDocument(d.Id)).SharedCopy!.MovePending); AssertSnapshot(before, request.SourceFolder);
        Assert.DoesNotContain((await journal.History(new() { DocumentId = d.Id })).Items, a => a.Action == "Подтверждение переноса общей папки");
        var other = Path.Combine(data.Root, "Новый корень"); Directory.CreateDirectory(other); await journal.SetRegisteredMailRoot(other);
        Assert.Null(await otherInstance.MoveSharedFolder(d.Id, request)); Assert.Empty(Directory.GetFileSystemEntries(other));
    }

    [Fact] public async Task Parallel_instances_move_once_and_native_rename_never_replaces_a_racing_destination()
    {
        var data = await NewJournal(); using var first = data.Journal; using var second = new LocalJournal(data.Config); await second.OpenLocal();
        var d = data.Document; var request = Request(d); var before = Snapshot(request.SourceFolder);
        async Task Run(LocalJournal journal)
        {
            try { await journal.MoveSharedFolder(d.Id, request); }
            catch (ApiError error) when (error.Status == 409) { }
        }
        await Task.WhenAll(Task.Run(() => Run(first)), Task.Run(() => Run(second)));
        d = await first.GetDocument(d.Id);
        if (d.SharedCopy!.MovePending) Assert.Null(await first.MoveSharedFolder(d.Id, Request(d)));
        Assert.False(Directory.Exists(request.SourceFolder)); AssertSnapshot(before, request.TargetFolder);
        Assert.Single((await first.History(new() { DocumentId = d.Id })).Items, a => a.Action == "Перенос общей папки");

        var nativeSource = Path.Combine(data.Share, "native-source"); Directory.CreateDirectory(nativeSource); File.WriteAllBytes(Path.Combine(nativeSource, "keep.bin"), [1]);
        var nativeTarget = Path.Combine(data.Share, "native-target");
        using var source = new SaveDestination(nativeSource, data.Source.DatabasePath, Path.Combine(data.Root, "files"), allowNetwork: true, directoryTarget: true);
        using var directory = source.OpenDirectoryForMove()!;
        using var target = new SaveDestination(nativeTarget, data.Source.DatabasePath, Path.Combine(data.Root, "files"), allowNetwork: true, directoryTarget: true);
        Directory.CreateDirectory(nativeTarget); File.WriteAllBytes(Path.Combine(nativeTarget, "foreign.bin"), [9]);
        Assert.Throws<IOException>(() => target.Commit(directory, replaceIfExists: false));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Path.Combine(nativeSource, "keep.bin"))); Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(Path.Combine(nativeTarget, "foreign.bin")));
    }

    [Fact] public async Task Copier_directory_lease_blocks_move_and_move_directory_lease_blocks_copier()
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var d = data.Document; var request = Request(d); var before = Snapshot(request.SourceFolder);
        using (var copyLease = new SaveDestination(Path.Combine(request.SourceFolder, RegisteredMailStore.OwnerFile), data.Source.DatabasePath, Path.Combine(data.Root, "files"), allowNetwork: true))
        using (var marker = copyLease.OpenRead(exclusive: true))
            Assert.NotNull(await journal.MoveSharedFolder(d.Id, request));
        AssertSnapshot(before, request.SourceFolder); Assert.Null(await journal.MoveSharedFolder(d.Id, Request(await journal.GetDocument(d.Id))));
        d = await journal.GetDocument(d.Id);
        using (var moveLease = new SaveDestination(d.SharedCopy!.Folder, data.Source.DatabasePath, Path.Combine(data.Root, "files"), allowNetwork: true, directoryTarget: true))
        using (var directory = moveLease.OpenDirectoryForMove())
            Assert.NotNull(await journal.RetrySharedCopy(d.Id));
        Assert.Null(await journal.RetrySharedCopy(d.Id));
    }

    [Fact] public async Task Failed_native_rename_persists_identity_and_rejects_a_substituted_source_even_with_its_copied_marker()
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var d = data.Document; var request = Request(d); var before = Snapshot(request.SourceFolder);
        using (var locked = new FileStream(Path.Combine(request.SourceFolder, "original.bin"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.NotNull(await journal.MoveSharedFolder(d.Id, request));
        AssertSnapshot(before, request.SourceFolder); Assert.False(Directory.Exists(request.TargetFolder));
        await using (var db = data.Source.CreateDbContext()) Assert.NotNull((await db.RegisteredMailFolders.SingleAsync()).MoveDirectoryId);
        Directory.Move(request.SourceFolder, request.SourceFolder + ".original-test"); Directory.CreateDirectory(request.SourceFolder);
        foreach (var pair in before) File.WriteAllBytes(Path.Combine(request.SourceFolder, pair.Key), pair.Value);
        d = await journal.GetDocument(d.Id);
        Assert.Contains("идентификатор", await journal.MoveSharedFolder(d.Id, Request(d)));
        AssertSnapshot(before, request.SourceFolder); AssertSnapshot(before, request.SourceFolder + ".original-test"); Assert.False(Directory.Exists(request.TargetFolder));
        Directory.Move(request.SourceFolder, request.SourceFolder + ".clone-test"); Directory.Move(request.SourceFolder + ".original-test", request.SourceFolder);
        Assert.Null(await journal.MoveSharedFolder(d.Id, Request(await journal.GetDocument(d.Id)))); AssertSnapshot(before, request.TargetFolder);
    }

    [Fact] public async Task Junction_target_year_is_not_followed_and_a_changed_canonical_root_fails_closed()
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var d = data.Document; var request = Request(d); var before = Snapshot(request.SourceFolder);
        var outside = Path.Combine(data.Root, "outside"); Directory.CreateDirectory(outside); File.WriteAllBytes(Path.Combine(outside, "canary.bin"), [9]);
        using (var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.GetDirectoryName(request.TargetFolder)}\" \"{outside}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!)
        { Assert.True(process.WaitForExit(5000)); Assert.Equal(0, process.ExitCode); }
        Assert.NotNull(await journal.MoveSharedFolder(d.Id, request)); AssertSnapshot(before, request.SourceFolder);
        Assert.Single(Directory.GetFileSystemEntries(outside)); Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(Path.Combine(outside, "canary.bin")));
        await using var db = data.Source.CreateDbContext();
        await db.RegisteredMailFolders.ExecuteUpdateAsync(u => u.SetProperty(x => x.ResolvedRoot, "another resource"));
        Assert.Contains("другой диск/ресурс", await journal.MoveSharedFolder(d.Id, Request(await journal.GetDocument(d.Id)))); AssertSnapshot(before, request.SourceFolder);
    }

    [Fact] public async Task Additive_migration_keeps_existing_bindings_marker_copy_metadata_and_blobs_untouched()
    {
        var root = Path.Combine(f.RunRoot, "move_migration_" + Guid.NewGuid().ToString("N")); var source = new Db("Data Source=journal.db", root);
        var user = Guid.NewGuid(); var id = Guid.NewGuid(); var file = Guid.NewGuid(); var token = Guid.NewGuid().ToString("N");
        var hash = "opaque-legacy-hash"; var share = Path.Combine(root, "share"); var folder = Path.Combine(share, "2024", "1");
        Directory.CreateDirectory(folder);
        var marker = Encoding.UTF8.GetBytes($"DocumentJournal/1\n{token}\n{id:D}\n2024/1\n"); File.WriteAllBytes(Path.Combine(folder, RegisteredMailStore.OwnerFile), marker);
        File.WriteAllBytes(Path.Combine(folder, "old.bin"), [1, 2]);
        var key = $"{id:N}/{file:N}"; Directory.CreateDirectory(Path.Combine(root, "files", id.ToString("N"))); File.WriteAllBytes(Path.Combine(root, "files", key), [1, 2]);
        await using (var old = source.CreateDbContext())
        {
            await old.GetService<IMigrator>().MigrateAsync("20261112113306_RegistrationCorrections");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO users(id,login,full_name,password_hash,is_admin) VALUES({user},{"admin"},{"Автор"},{hash},1)");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO documents(id,registration_year,registration_number,registration_date) VALUES({id},2024,1,{new DateOnly(2024, 1, 1)})");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO attachments(id,document_id,file_name,storage_key,size,copy_name,copy_hash,copied_at) VALUES({file},{id},{"old.bin"},{key},2,{"old.bin"},{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(new byte[] { 1, 2 }))},{DateTimeOffset.UtcNow.UtcTicks})");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO registered_mail_folders(document_id,root,registration_year,registration_number,token,folder_ready) VALUES({id},{share},2024,1,{token},1)");
        }
        using var journal = new LocalJournal(Configuration(source, root)); await journal.OpenLocal();
        var d = await journal.GetDocument(id); Assert.False(d.SharedCopy!.MovePending); Assert.False(d.SharedCopy.RegistrationMismatch);
        Assert.Equal(file, Assert.Single(d.Attachments).Id); Assert.Equal(1, d.SharedCopy.Copied); Assert.Null(await journal.RetrySharedCopy(id));
        Assert.Equal(marker, File.ReadAllBytes(Path.Combine(folder, RegisteredMailStore.OwnerFile))); Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(root, "files", key)));
        await using var db = source.CreateDbContext(); Assert.False(db.Database.HasPendingModelChanges());
        var binding = await db.RegisteredMailFolders.SingleAsync(); Assert.Null(binding.MoveYear); Assert.Null(binding.OwnerYear); Assert.Equal(token, binding.Token);
        Assert.Equal(hash, (await db.Users.SingleAsync()).PasswordHash);
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task Copy_paused_after_validation_or_invalidation_excludes_correction_and_move_before_any_folder_is_published(bool afterInvalidation)
    {
        var data = await NewJournal(correct: false); using var journal = data.Journal;
        using var other = new LocalJournal(data.Config); await other.OpenLocal();
        var d = await journal.GetDocument(data.Document.Id); var oldPath = d.SharedCopy!.Folder; var before = Snapshot(oldPath);
        if (afterInvalidation) Directory.Move(oldPath, oldPath + ".held-test");
        await using (var db = data.Source.CreateDbContext())
            await db.RegisteredMailFolders.ExecuteUpdateAsync(u => u.SetProperty(x => x.ResolvedRoot, (string?)null));
        using var pause = new PauseCopy(data.Source.DatabasePath, afterInvalidation);
        var copying = journal.RetrySharedCopy(d.Id);
        try
        {
            await pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var correction = new RegistrationCorrection(new(2471, 2, 3), 2471, 25, "Параллельно старому копировщику", d.Version, true);
            var conflict = await Assert.ThrowsAsync<ApiError>(() => other.CorrectRegistration(d.Id, correction));
            Assert.Equal(409, conflict.Status); Assert.Contains("Другая операция", conflict.Message);
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => other.MoveSharedFolder(d.Id,
                new(d.Version, oldPath, Path.Combine(data.Share, "2471", "25"))))).Status);
            await using (var read = data.Source.CreateDbContext())
                Assert.Equal(d.Number, await read.Documents.Where(x => x.Id == d.Id).Select(x => x.RegistrationNumber).SingleAsync());
            Assert.Equal(!afterInvalidation, Directory.Exists(oldPath)); Assert.False(Directory.Exists(Path.Combine(data.Share, "2471")));
        }
        finally { pause.Release.Set(); }
        Assert.Null(await copying.WaitAsync(TimeSpan.FromSeconds(15)));
        d = await other.CorrectRegistration(d.Id, new(new(2471, 2, 3), 2471, 25, "После окончания копирования", d.Version, true));
        var request = Request(d); Assert.Null(await other.MoveSharedFolder(d.Id, request));
        AssertSnapshot(before, request.TargetFolder); Assert.False(Directory.Exists(oldPath));
        await using var check = data.Source.CreateDbContext();
        var acknowledged = await check.Attachments.AsNoTracking().Where(a => a.DocumentId == d.Id).Select(a => a.CopiedAt).ToArrayAsync();
        Assert.All(acknowledged, at => Assert.NotNull(at));
        Assert.Null(await journal.RetrySharedCopy(d.Id)); // An already-started instance now reads the current binding under the lock.
        Assert.False(Directory.Exists(oldPath)); AssertSnapshot(before, request.TargetFolder);
        Assert.Equal(acknowledged.Length, (await journal.GetDocument(d.Id)).SharedCopy!.Copied);
    }

    [Theory]
    [InlineData("FAT", 0u)][InlineData("FAT32", 0u)][InlineData("exFAT", 0u)][InlineData("ReFS", 0u)][InlineData("", 0u)]
    [InlineData("FAT32", 0x10u)][InlineData("NTFS", 0x10u)][InlineData("NTFS", 0x110u)]
    public void Unsupported_or_remote_filesystems_are_rejected_even_when_they_report_an_NTFS_name(string fileSystem, uint deviceCharacteristics)
    {
        Assert.Throws<NotSupportedException>(() => SaveDestination.RequireMoveFileSystem(fileSystem, deviceCharacteristics));
        SaveDestination.RequireMoveFileSystem("NTFS", 0);
    }

    [Fact] public async Task Native_local_NTFS_directory_identity_survives_rename_between_parents()
    {
        var data = await NewJournal(); using var journal = data.Journal; var d = data.Document; var request = Request(d);
        string identity;
        using (var source = new SaveDestination(request.SourceFolder, data.Source.DatabasePath, Path.Combine(data.Root, "files"), allowNetwork: true, directoryTarget: true))
        using (var directory = source.OpenDirectoryForMove()!) identity = SaveDestination.DirectoryIdentity(directory);
        Assert.Null(await journal.MoveSharedFolder(d.Id, request));
        using var target = new SaveDestination(request.TargetFolder, data.Source.DatabasePath, Path.Combine(data.Root, "files"), allowNetwork: true, directoryTarget: true);
        using var moved = target.OpenDirectoryForMove()!;
        Assert.Equal(identity, SaveDestination.DirectoryIdentity(moved));
    }

    [Fact] public async Task Shared_operation_releases_its_mutex_after_async_failure_and_recovers_an_abandoned_owner()
    {
        var data = await NewJournal(); using var journal = data.Journal; var id = data.Document.Id;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = SharedFolderOperation.Run<int>(data.Source, id, async () =>
        {
            entered.SetResult(); await finish.Task; throw new IOException("Synthetic async failure");
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => SharedFolderOperation.Run(data.Source, id, () => Task.FromResult(1)))).Status);
        }
        finally { finish.SetResult(); }
        await Assert.ThrowsAsync<IOException>(() => first);
        using var database = new FileStream(data.Source.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var mutex = new Mutex(false, SharedFolderOperation.Name(SaveDestination.FileIdentity(database.SafeFileHandle), id));
        var acquired = false;
        var owner = new Thread(() => acquired = mutex.WaitOne(0));
        owner.Start(); Assert.True(owner.Join(TimeSpan.FromSeconds(5))); // Deliberately abandon this newly-created test mutex.
        Assert.True(acquired);
        Assert.Equal(2, await SharedFolderOperation.Run(data.Source, id, () => Task.FromResult(2)));
        Assert.Equal(3, await SharedFolderOperation.Run(data.Source, id, () => Task.FromResult(3)));
    }

    [Fact] public async Task Shared_operation_locks_the_same_database_through_a_different_file_alias()
    {
        var data = await NewJournal(); using var journal = data.Journal; var id = data.Document.Id;
        var aliasPath = Path.Combine(data.Root, "same-database-alias.db");
        Assert.True(CreateHardLink(aliasPath, data.Source.DatabasePath, IntPtr.Zero), Marshal.GetLastWin32Error().ToString());
        var alias = new Db("Data Source=" + aliasPath); // Only acquire its lock; never run SQLite through the alias/WAL name.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = SharedFolderOperation.Run(data.Source, id, async () => { entered.SetResult(); await finish.Task; return true; });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try { Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => SharedFolderOperation.Run(alias, id, () => Task.FromResult(true)))).Status); }
        finally { finish.SetResult(); }
        Assert.True(await active); Assert.True(await SharedFolderOperation.Run(alias, id, () => Task.FromResult(true)));
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string fileName, string existingFile, IntPtr security);

    private sealed class PauseCopy : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string database;
        private readonly bool afterInvalidation;
        private readonly List<IDisposable> subscriptions = [];
        private int paused;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public PauseCopy(string database, bool afterInvalidation)
        {
            this.database = database; this.afterInvalidation = afterInvalidation;
            subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }
        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "Microsoft.EntityFrameworkCore")
                subscriptions.Add(listener.Subscribe(this, name => name == RelationalEventId.CommandExecuted.Name));
        }
        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is not CommandEventData data || data.Connection.DataSource != database) return;
            var command = data.Command.CommandText;
            if (afterInvalidation ? !(command.StartsWith("UPDATE \"attachments\"", StringComparison.Ordinal) && command.Contains("\"copied_at\"", StringComparison.Ordinal))
                : !(command.StartsWith("UPDATE \"registered_mail_folders\"", StringComparison.Ordinal) && command.Contains("\"resolved_root\"", StringComparison.Ordinal))) return;
            if (Interlocked.Exchange(ref paused, 1) != 0) return;
            Reached.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(25))) throw new TimeoutException("Test copy pause was not released.");
        }
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void Dispose() { Release.Set(); foreach (var subscription in subscriptions) subscription.Dispose(); Release.Dispose(); }
    }
}
