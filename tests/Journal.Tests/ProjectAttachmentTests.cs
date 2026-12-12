using System.Diagnostics;
using Journal.Contracts;
using Journal.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class ProjectAttachmentTests(SqliteFixture fixture)
{
    private static readonly byte[] Bytes = [0, 1, 2, 255];

    private (string Root, Db Source, IConfiguration Config) NewData()
    {
        var root = Path.Combine(fixture.RunRoot, "project-files_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root);
        return (root, source, Configuration(root, source.ConnectionString));
    }

    private static IConfiguration Configuration(string root, string connection, string? limit = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["ConnectionStrings:Database"] = connection, ["Storage:Root"] = Path.Combine(root, "files"), ["Storage:MaxFileBytes"] = limit }).Build();

    private static async Task<string> Input(string root)
    {
        var path = Path.Combine(root, "синтетический.bin");
        await File.WriteAllBytesAsync(path, Bytes);
        return path;
    }

    [Fact] public async Task Local_upload_download_scope_limit_and_delete_are_independent_of_linked_documents()
    {
        var data = NewData();
        using var journal = new LocalJournal(Configuration(data.Root, data.Source.ConnectionString, "4"));
        await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Первый", "", "", ""));
        var other = await journal.SaveCustomerOrder(null, 0, new("Второй", "", "", ""));
        var document = await journal.Save(null, new() { Title = "Входящий" });
        var input = await Input(data.Root);
        await journal.Upload(document.Id, document.Version, input);
        await journal.LinkCustomerOrderDocument(order.Id, document.Id);
        var attachment = await journal.UploadProjectAttachment(order.Id, input);
        Assert.Equal(attachment, Assert.Single(await journal.ProjectAttachments(order.Id)));
        Assert.Empty(await journal.ProjectAttachments(other.Id));
        var download = Path.Combine(data.Root, "download.bin");
        Assert.Equal(404, (await Assert.ThrowsAsync<ApiError>(() => journal.DownloadProjectAttachment(other.Id, attachment.Id, download))).Status);
        await journal.DownloadProjectAttachment(order.Id, attachment.Id, download);
        Assert.Equal(Bytes, File.ReadAllBytes(download));
        await File.AppendAllTextAsync(input, "!");
        Assert.Equal(413, (await Assert.ThrowsAsync<ApiError>(() => journal.UploadProjectAttachment(order.Id, input))).Status);
        await Assert.ThrowsAsync<IOException>(() => journal.DownloadProjectAttachment(order.Id, attachment.Id, download));
        journal.Dispose(); // Join the background cleaner before enqueueing the manual purge.
        var files = new FileStore(data.Source, data.Config);
        var projects = new ProjectAttachmentStore(data.Source, files, data.Config["Storage:Root"]!);
        await projects.Delete(order.Id, attachment.Id, attachment.Revision, journal.Actor);
        await files.Purge(default);
        Assert.Empty(await projects.List(order.Id));
        Assert.Empty(Directory.GetFiles(Path.Combine(data.Root, "files", "projects"), "*", SearchOption.AllDirectories));
        Assert.Equal(document.Id, Assert.Single(await new CustomerOrderStore(data.Source).Documents(order.Id)).Id);
        Assert.Single((await new DocumentStore(data.Source).Get(document.Id)).Attachments);
        Assert.Equal(Bytes, File.ReadAllBytes(download));
    }

    [Fact] public async Task Project_search_matches_original_file_names_without_duplicates_or_linked_attachments()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var owner = await journal.SaveCustomerOrder(null, 0, new("Первый", "", "", ""));
        var other = await journal.SaveCustomerOrder(null, 0, new("Второй", "", "", ""));
        var input = Path.Combine(data.Root, "СМЁТА 100%_.bin");
        await using (var file = new FileStream(input, FileMode.CreateNew)) await file.WriteAsync(Bytes);
        var first = await journal.UploadProjectAttachment(owner.Id, input);
        await journal.UploadProjectAttachment(owner.Id, input);
        var document = await journal.Save(null, new() { Title = "Входящий" });
        await journal.Upload(document.Id, document.Version, input);
        await journal.LinkCustomerOrderDocument(other.Id, document.Id);

        var result = await journal.SearchCustomerOrders("  мёта 100%_  ");
        Assert.Equal(1, result.Total);
        Assert.Equal(owner, Assert.Single(result.Items));
        Assert.Empty((await journal.SearchCustomerOrders("100__")).Items);
        Assert.Empty((await journal.SearchCustomerOrders(first.CopyName)).Items);
    }

    [Fact] public async Task File_date_changes_and_clears_without_changing_the_published_copy()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Проект", "", "", ""));
        var other = await journal.SaveCustomerOrder(null, 0, new("Другой проект", "", "", ""));
        var file = await journal.UploadProjectAttachment(order.Id, await Input(data.Root));
        Assert.Null(file.FileDate);
        var folder = Directory.CreateDirectory(Path.Combine(data.Root, "mirror")).FullName;
        var published = await journal.CopyProjectAttachment(order.Id, file.Id, file.Revision, folder);
        Assert.Equal(ProjectAttachmentState.Published, published.State);
        var date = new DateOnly(2026, 11, 23);
        Assert.Equal(404, (await Assert.ThrowsAsync<ApiError>(() =>
            journal.SetProjectAttachmentDate(other.Id, file.Id, published.Revision, date))).Status);
        var dated = await journal.SetProjectAttachmentDate(order.Id, file.Id, published.Revision, date);
        Assert.NotEqual(published.Revision, dated.Revision);
        Assert.Equal(published with { Revision = dated.Revision, FileDate = date }, dated);
        Assert.Equal(dated, Assert.Single(await journal.ProjectAttachments(order.Id)));
        Assert.Equal(dated, await journal.SetProjectAttachmentDate(order.Id, file.Id, dated.Revision, date));
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() =>
            journal.SetProjectAttachmentDate(order.Id, file.Id, published.Revision, null))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() =>
            journal.DeleteProjectAttachment(order.Id, file.Id, published.Revision))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() =>
            journal.CopyProjectAttachment(order.Id, file.Id, published.Revision, folder))).Status);
        var cleared = await journal.SetProjectAttachmentDate(order.Id, file.Id, dated.Revision, null);
        Assert.NotEqual(dated.Revision, cleared.Revision);
        Assert.Equal(published with { Revision = cleared.Revision }, cleared);
        Assert.Equal(cleared, Assert.Single(await journal.ProjectAttachments(order.Id)));
        Assert.Equal(Bytes, File.ReadAllBytes(Path.Combine(folder, published.CopyName)));
    }

    [Fact] public async Task Remote_path_is_refused_without_a_copy_plan_and_retry_does_not_replace_existing_file()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Первый", "", "", ""));
        var file = await journal.UploadProjectAttachment(order.Id, await Input(data.Root));
        var refused = await journal.CopyProjectAttachment(order.Id, file.Id, file.Revision, @"\\example.invalid\isolated\projects");
        Assert.Contains(ProjectShare.Unsupported, refused.CopyError!);
        Assert.Equal(ProjectAttachmentState.Local, refused.State); Assert.Null(refused.CopyFolder);
        var mirror = Directory.CreateDirectory(Path.Combine(data.Root, "mirror")).FullName;
        var target = Path.Combine(mirror, file.CopyName);
        await File.WriteAllBytesAsync(target, Bytes); // Identical content is not proof of ownership.
        var conflict = await journal.CopyProjectAttachment(order.Id, file.Id, refused.Revision, mirror);
        Assert.Equal(ProjectAttachmentState.Local, conflict.State); Assert.Null(conflict.CopyFolder); Assert.NotNull(conflict.CopyError);
        Assert.Equal(Bytes, File.ReadAllBytes(target)); Assert.Equal(target, Assert.Single(Directory.EnumerateFileSystemEntries(mirror)));
        File.Move(target, Path.Combine(mirror, "канарейка.bin"));
        var copied = await journal.CopyProjectAttachment(order.Id, file.Id, conflict.Revision, mirror);
        Assert.Equal(ProjectAttachmentState.Published, copied.State); Assert.Null(copied.CopyError);
        Assert.Equal(Bytes, File.ReadAllBytes(target));
        Assert.Equal(copied, await journal.CopyProjectAttachment(order.Id, file.Id, copied.Revision, null));
        await journal.DeleteProjectAttachment(order.Id, file.Id, copied.Revision);
        Assert.Empty(await journal.ProjectAttachments(order.Id));
        Assert.Equal(Bytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(mirror))));
    }

    [Fact] public async Task Download_refuses_same_size_local_edit_before_opening_destination()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Проект", "", "", ""));
        var file = await journal.UploadProjectAttachment(order.Id, await Input(data.Root));
        var path = new FileStore(data.Source, data.Config).Resolve($"{FileStore.ProjectPrefix}{order.Id:N}/{file.Id:N}");
        byte[] changed = [4, 3, 2, 1];
        await File.WriteAllBytesAsync(path, changed);
        await using var db = data.Source.CreateDbContext();
        var stored = await db.CustomerOrderAttachments.SingleAsync();
        using (var edited = File.OpenRead(path))
            Assert.Equal(stored.LocalIdentity, ProjectShare.CaptureIdentity(edited.SafeFileHandle, create: false));
        var output = Path.Combine(data.Root, "download.bin");
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.DownloadProjectAttachment(order.Id, file.Id, output))).Status);
        Assert.False(File.Exists(output));
        Assert.Equal(changed, File.ReadAllBytes(path));
        Assert.Equal(file, Assert.Single(await journal.ProjectAttachments(order.Id)));
    }

    [Theory]
    [InlineData("missing")][InlineData("same-bytes-different-file")][InlineData("changed")][InlineData("root-replaced")][InlineData("remote-plan")]
    public async Task Unsafe_deletion_keeps_local_bytes_and_the_foreign_copy(string condition)
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Проект", "", "", ""));
        var file = await journal.UploadProjectAttachment(order.Id, await Input(data.Root));
        var mirror = Directory.CreateDirectory(Path.Combine(data.Root, "mirror")).FullName;
        var target = Path.Combine(mirror, file.CopyName);
        var copied = await journal.CopyProjectAttachment(order.Id, file.Id, file.Revision, mirror);
        Assert.Equal(ProjectAttachmentState.Published, copied.State);
        var expected = Bytes;
        if (condition == "root-replaced")
        {
            Directory.Move(mirror, mirror + "_original");
            Directory.CreateDirectory(mirror);
            await File.WriteAllBytesAsync(target, expected);
        }
        else if (condition == "remote-plan")
        {
            await using var plan = data.Source.CreateDbContext();
            const string remote = @"\\example.invalid\isolated\projects";
            await plan.CustomerOrderAttachments.ExecuteUpdateAsync(u => u.SetProperty(f => f.Root, remote));
        }
        else if (condition == "changed")
        {
            expected = [4, 3, 2, 1];
            await File.WriteAllBytesAsync(target, expected);
        }
        else
        {
            File.Move(target, target + ".original");
            if (condition != "missing") await File.WriteAllBytesAsync(target, expected);
        }

        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.DeleteProjectAttachment(order.Id, file.Id, copied.Revision))).Status);
        var kept = Assert.Single(await journal.ProjectAttachments(order.Id));
        Assert.Equal(ProjectAttachmentState.Published, kept.State); Assert.NotNull(kept.CopyError);
        if (condition == "missing") Assert.False(File.Exists(target));
        else Assert.Equal(expected, File.ReadAllBytes(target));
        var download = Path.Combine(data.Root, "kept.bin");
        await journal.DownloadProjectAttachment(order.Id, file.Id, download);
        Assert.Equal(Bytes, File.ReadAllBytes(download));
        await using var db = data.Source.CreateDbContext();
        Assert.Empty(await db.FileDeletions.ToListAsync());
    }

    [Fact] public async Task Retry_recovers_a_known_stage_but_missing_copy_after_delete_intent_is_not_acknowledged()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Проект", "", "", ""));
        var file = await journal.UploadProjectAttachment(order.Id, await Input(data.Root));
        var mirror = Directory.CreateDirectory(Path.Combine(data.Root, "mirror")).FullName;
        var copied = await journal.CopyProjectAttachment(order.Id, file.Id, file.Revision, mirror);
        Assert.Equal(ProjectAttachmentState.Published, copied.State);
        var target = Path.Combine(mirror, file.CopyName);
        await using var db = data.Source.CreateDbContext();
        var row = await db.CustomerOrderAttachments.SingleAsync();
        File.Move(target, Path.Combine(mirror, row.StageName!));
        await db.CustomerOrderAttachments.ExecuteUpdateAsync(u => u.SetProperty(f => f.State, ProjectAttachmentState.Prepared));
        copied = await journal.CopyProjectAttachment(order.Id, file.Id, copied.Revision, null);
        Assert.Equal(ProjectAttachmentState.Published, copied.State);
        Assert.Equal(target, Assert.Single(Directory.GetFiles(mirror)));
        await db.CustomerOrderAttachments.ExecuteUpdateAsync(u => u.SetProperty(f => f.State, ProjectAttachmentState.DeletePending));
        File.Delete(target);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.DeleteProjectAttachment(order.Id, file.Id, copied.Revision))).Status);
        Assert.Equal(ProjectAttachmentState.DeletePending, Assert.Single(await journal.ProjectAttachments(order.Id)).State);
        Assert.Equal(Bytes, File.ReadAllBytes(new FileStore(data.Source, data.Config).Resolve(row.StorageKey)));
    }

    [Theory]
    [InlineData(ProjectAttachmentState.Prepared)][InlineData(ProjectAttachmentState.Published)][InlineData(ProjectAttachmentState.DeletePending)]
    public async Task Backup_restores_project_payload_without_arming_operations_against_the_original_copy(ProjectAttachmentState externalState)
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Проект", "", "", ""));
        var file = await journal.UploadProjectAttachment(order.Id, await Input(data.Root));
        var mirror = Directory.CreateDirectory(Path.Combine(data.Root, "mirror")).FullName;
        var copied = await journal.CopyProjectAttachment(order.Id, file.Id, file.Revision, mirror);
        Assert.Equal(ProjectAttachmentState.Published, copied.State);
        var dated = await journal.SetProjectAttachmentDate(order.Id, file.Id, copied.Revision, new DateOnly(2026, 11, 23));
        await using var db = data.Source.CreateDbContext();
        await db.CustomerOrderAttachments.ExecuteUpdateAsync(u => u.SetProperty(f => f.State, externalState));
        var backup = Path.Combine(data.Root, "project.journalbackup");
        Assert.Equal(1, (await journal.CreateBackup(backup)).AttachmentCount);
        var restored = Path.Combine(data.Root, "restore");
        Assert.Equal(1, (await journal.RestoreBackup(backup, restored)).AttachmentCount);
        using var recovered = new LocalJournal(Configuration(restored, "Data Source=" + Path.Combine(restored, "journal.db")));
        await recovered.OpenLocal();
        var state = Assert.Single(await recovered.ProjectAttachments(order.Id));
        Assert.Equal(ProjectAttachmentState.Detached, state.State); Assert.Null(state.CopyFolder);
        Assert.Equal(dated.FileDate, state.FileDate);
        Assert.NotEqual(dated.Revision, state.Revision);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => recovered.CopyProjectAttachment(order.Id, file.Id, state.Revision, null))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => recovered.DeleteProjectAttachment(order.Id, file.Id, state.Revision))).Status);
        Assert.Equal(externalState, Assert.Single(await journal.ProjectAttachments(order.Id)).State);
        Assert.Equal(Bytes, File.ReadAllBytes(Path.Combine(mirror, file.CopyName)));
        var download = Path.Combine(restored, "download.bin");
        await recovered.DownloadProjectAttachment(order.Id, file.Id, download);
        Assert.Equal(Bytes, File.ReadAllBytes(download));
        var stored = await db.CustomerOrderAttachments.SingleAsync();
        await using var restoredDb = new Db("Data Source=journal.db", restored).CreateDbContext();
        var restoredAttachment = await restoredDb.CustomerOrderAttachments.SingleAsync();
        Assert.Null(restoredAttachment.CopyIdentity); Assert.Null(restoredAttachment.DirectoryIdentity); Assert.Null(restoredAttachment.StageName);
        Assert.NotEqual(stored.LocalIdentity, restoredAttachment.LocalIdentity);
        Assert.Equal(1, (await recovered.CreateBackup(Path.Combine(restored, "recheck.journalbackup"))).AttachmentCount);
        await File.WriteAllBytesAsync(new FileStore(data.Source, data.Config).Resolve(stored.StorageKey), [1, 1, 1, 1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => journal.CreateBackup(Path.Combine(data.Root, "tampered.journalbackup")));
    }

    [Fact] public async Task Restore_rekeys_live_local_blobs_and_drops_only_project_deletion_plans()
    {
        var data = NewData();
        using var journal = new LocalJournal(data.Config);
        await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Проект", "", "", ""));
        var input = await Input(data.Root);
        var queued = await journal.UploadProjectAttachment(order.Id, input);
        var retained = await journal.UploadProjectAttachment(order.Id, input);
        journal.Dispose(); // No background cleanup until both queue states have been examined.
        var files = new FileStore(data.Source, data.Config);
        var storage = data.Config["Storage:Root"]!;
        await new ProjectAttachmentStore(data.Source, files, storage).Delete(order.Id, queued.Id, queued.Revision, fixture.Admin);
        var ordinaryKey = $"{Guid.NewGuid():N}/{Guid.NewGuid():N}";
        await using var db = data.Source.CreateDbContext();
        db.FileDeletions.Add(new FileDeletion { StorageKey = ordinaryKey });
        await db.SaveChangesAsync();
        var backup = new BackupStore(data.Source, files, storage);
        var archive = Path.Combine(data.Root, "queue.journalbackup");
        backup.Create(archive, default);
        var output = Path.Combine(data.Root, "restored");
        backup.Restore(archive, output, default);
        var restored = new Db("Data Source=journal.db", output);
        await using var restoredDb = restored.CreateDbContext();
        Assert.Equal(2, await db.FileDeletions.CountAsync());
        Assert.Equal(ordinaryKey, (await restoredDb.FileDeletions.SingleAsync()).StorageKey);
        var state = (await restoredDb.CustomerOrderAttachments.SingleAsync()).Info();
        Assert.Equal(retained.Id, state.Id);
        Assert.Equal(ProjectAttachmentState.Local, state.State);
        Assert.NotEqual(retained.Revision, state.Revision);
        var config = Configuration(output, restored.ConnectionString);
        var restoredFiles = new FileStore(restored, config);
        var project = new ProjectAttachmentStore(restored, restoredFiles, config["Storage:Root"]!);
        await project.Delete(order.Id, state.Id, state.Revision, fixture.Admin);
        await restoredFiles.Purge(default);
        Assert.False(await restoredDb.FileDeletions.AnyAsync(f => f.StorageKey.StartsWith(FileStore.ProjectPrefix)));
        Assert.Empty(Directory.GetFiles(Path.Combine(output, "files", "projects"), "*", SearchOption.AllDirectories));
        Assert.Equal(Bytes, File.ReadAllBytes(files.Resolve($"{FileStore.ProjectPrefix}{order.Id:N}/{queued.Id:N}")));
    }

    [Fact] public async Task Same_display_names_use_independent_copy_plans_and_stale_confirmations_do_no_io()
    {
        var data = NewData(); using var first = new LocalJournal(data.Config); await first.OpenLocal();
        using var second = new LocalJournal(data.Config); await second.OpenLocal();
        var order = await first.SaveCustomerOrder(null, 0, new("Проект", "", "", ""));
        var input = await Input(data.Root);
        var a = await first.UploadProjectAttachment(order.Id, input);
        var b = await second.UploadProjectAttachment(order.Id, input);
        Assert.Equal(a.FileName, b.FileName);
        Assert.NotEqual(a.CopyName, b.CopyName);
        var mirror = Directory.CreateDirectory(Path.Combine(data.Root, "mirror")).FullName;
        var originalName = Path.Combine(mirror, a.FileName);
        await File.WriteAllBytesAsync(originalName, [77]);
        var copies = await Task.WhenAll(first.CopyProjectAttachment(order.Id, a.Id, a.Revision, mirror),
            second.CopyProjectAttachment(order.Id, b.Id, b.Revision, mirror));
        Assert.All(copies, copy => Assert.Equal(ProjectAttachmentState.Published, copy.State));
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => second.DeleteProjectAttachment(order.Id, a.Id, a.Revision))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => second.CopyProjectAttachment(order.Id, a.Id, a.Revision, mirror))).Status);
        Assert.Equal(Bytes, File.ReadAllBytes(Path.Combine(mirror, a.CopyName)));
        await first.DeleteProjectAttachment(order.Id, a.Id, copies[0].Revision);
        Assert.False(File.Exists(Path.Combine(mirror, a.CopyName)));
        Assert.Equal(Bytes, File.ReadAllBytes(Path.Combine(mirror, b.CopyName)));
        Assert.Equal(new byte[] { 77 }, File.ReadAllBytes(originalName));
    }

    [Fact] public async Task Concurrent_confirmations_are_rejected_before_copy_delete_or_date_change()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Проект", "", "", ""));
        var file = await journal.UploadProjectAttachment(order.Id, await Input(data.Root));
        var mirror = Directory.CreateDirectory(Path.Combine(data.Root, "mirror")).FullName;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = SharedFolderOperation.Run(data.Source, file.Id, () => { entered.SetResult(); return release.Task; });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.CopyProjectAttachment(order.Id, file.Id, file.Revision, mirror))).Status);
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.DeleteProjectAttachment(order.Id, file.Id, file.Revision))).Status);
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() =>
                journal.SetProjectAttachmentDate(order.Id, file.Id, file.Revision, new DateOnly(2026, 11, 23)))).Status);
            Assert.Empty(Directory.GetFileSystemEntries(mirror));
            Assert.Equal(file, Assert.Single(await journal.ProjectAttachments(order.Id)));
        }
        finally { release.TrySetResult(true); await holder; }
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task Failed_database_acknowledgement_after_external_io_recovers_conservatively(bool delete)
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Проект", "", "", ""));
        var file = await journal.UploadProjectAttachment(order.Id, await Input(data.Root));
        var mirror = Directory.CreateDirectory(Path.Combine(data.Root, "mirror")).FullName;
        if (delete) file = await journal.CopyProjectAttachment(order.Id, file.Id, file.Revision, mirror);
        await using var db = data.Source.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(delete
            ? "CREATE TRIGGER simulated_crash BEFORE DELETE ON customer_order_attachments BEGIN SELECT RAISE(ABORT, 'interrupted'); END;"
            : "CREATE TRIGGER simulated_crash BEFORE UPDATE ON customer_order_attachments WHEN NEW.copy_state=2 BEGIN SELECT RAISE(ABORT, 'interrupted'); END;");
        if (delete) await Assert.ThrowsAsync<ApiError>(() => journal.DeleteProjectAttachment(order.Id, file.Id, file.Revision));
        else await Assert.ThrowsAsync<ApiError>(() => journal.CopyProjectAttachment(order.Id, file.Id, file.Revision, mirror));
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER simulated_crash;");
        journal.Dispose();
        using var reopened = new LocalJournal(data.Config); await reopened.OpenLocal();
        var pending = Assert.Single(await reopened.ProjectAttachments(order.Id));
        Assert.Equal(delete ? ProjectAttachmentState.DeletePending : ProjectAttachmentState.Prepared, pending.State);
        Assert.NotEqual(file.Revision, pending.Revision);
        var external = Path.Combine(mirror, file.CopyName);
        if (delete)
        {
            Assert.False(File.Exists(external));
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => reopened.DeleteProjectAttachment(order.Id, file.Id, pending.Revision))).Status);
            await reopened.DownloadProjectAttachment(order.Id, file.Id, Path.Combine(data.Root, "kept.bin"));
            Assert.Equal(Bytes, File.ReadAllBytes(Path.Combine(data.Root, "kept.bin")));
            Assert.Empty(await db.FileDeletions.ToListAsync());
        }
        else
        {
            var verified = await reopened.CopyProjectAttachment(order.Id, file.Id, pending.Revision, null);
            Assert.Equal(ProjectAttachmentState.Published, verified.State);
            Assert.Equal(Bytes, File.ReadAllBytes(external));
        }
    }

    [Fact] public async Task Publication_collision_after_prepare_keeps_both_the_foreign_file_and_the_verified_stage()
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Проект", "", "", ""));
        var file = await journal.UploadProjectAttachment(order.Id, await Input(data.Root));
        journal.Dispose();
        var files = new FileStore(data.Source, data.Config);
        var store = new ProjectAttachmentStore(data.Source, files, data.Config["Storage:Root"]!);
        var mirror = Directory.CreateDirectory(Path.Combine(data.Root, "mirror")).FullName;
        var target = Path.Combine(mirror, file.CopyName);
        CustomerOrderAttachmentInfo blocked;
        using (new OnDatabaseEvent(data.Source.DatabasePath, after: true, () => File.WriteAllBytes(target, Bytes)))
            blocked = await store.Copy(order.Id, file.Id, file.Revision, mirror);
        Assert.Equal(ProjectAttachmentState.Prepared, blocked.State);
        Assert.Contains("заблокирована", blocked.CopyError!);
        var stage = Assert.Single(Directory.GetFiles(mirror, "*.part"));
        var retried = await store.Copy(order.Id, file.Id, blocked.Revision, null);
        Assert.Equal(ProjectAttachmentState.Prepared, retried.State);
        Assert.Contains("занято", retried.CopyError!);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => store.Delete(order.Id, file.Id, retried.Revision, fixture.Admin))).Status);
        Assert.Equal(Bytes, File.ReadAllBytes(stage));
        Assert.Equal(Bytes, File.ReadAllBytes(target));
        Assert.Equal(Bytes, File.ReadAllBytes(files.Resolve($"{FileStore.ProjectPrefix}{order.Id:N}/{file.Id:N}")));
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task A_proven_SQL_rejection_discards_only_the_owned_stage(bool upload)
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Проект", "", "", ""));
        var input = await Input(data.Root);
        var original = await journal.UploadProjectAttachment(order.Id, input);
        var mirror = Directory.CreateDirectory(Path.Combine(data.Root, "mirror")).FullName;
        var canary = Path.Combine(mirror, "чужой.part");
        await File.WriteAllBytesAsync(canary, Bytes);
        await using var db = data.Source.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(upload
            ? "CREATE TRIGGER rejected_stage BEFORE INSERT ON customer_order_attachments BEGIN SELECT RAISE(ABORT, 'rejected'); END;"
            : "CREATE TRIGGER rejected_stage BEFORE UPDATE ON customer_order_attachments WHEN NEW.copy_state=1 BEGIN SELECT RAISE(ABORT, 'rejected'); END;");
        if (upload) await Assert.ThrowsAsync<ApiError>(() => journal.UploadProjectAttachment(order.Id, input));
        else await Assert.ThrowsAsync<ApiError>(() => journal.CopyProjectAttachment(order.Id, original.Id, original.Revision, mirror));
        Assert.Equal(original, Assert.Single(await journal.ProjectAttachments(order.Id)));
        Assert.Equal(original.Id.ToString("N"), Path.GetFileName(Assert.Single(Directory.GetFiles(
            Path.Combine(data.Root, "files", "projects"), "*", SearchOption.AllDirectories))));
        Assert.Equal(canary, Assert.Single(Directory.GetFiles(mirror)));
        Assert.Equal(Bytes, File.ReadAllBytes(canary));
        Assert.Single(await db.Audit.Where(a => a.Action == "Добавление файла проекта").ToListAsync());
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task Ambiguous_plan_commit_requires_a_fresh_positive_match_before_publication(bool committed)
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Проект", "", "", ""));
        var file = await journal.UploadProjectAttachment(order.Id, await Input(data.Root));
        journal.Dispose();
        var files = new FileStore(data.Source, data.Config);
        var store = new ProjectAttachmentStore(data.Source, files, data.Config["Storage:Root"]!);
        var mirror = Directory.CreateDirectory(Path.Combine(data.Root, "mirror")).FullName;
        using (new OnDatabaseEvent(data.Source.DatabasePath, after: committed, () => throw new IOException("lost acknowledgement")))
        {
            if (committed)
                Assert.Equal(ProjectAttachmentState.Published, (await store.Copy(order.Id, file.Id, file.Revision, mirror)).State);
            else
                await Assert.ThrowsAsync<IOException>(() => store.Copy(order.Id, file.Id, file.Revision, mirror));
        }
        var kept = Assert.Single(await store.List(order.Id));
        Assert.Equal(committed ? ProjectAttachmentState.Published : ProjectAttachmentState.Local, kept.State);
        var onlyFile = Assert.Single(Directory.GetFiles(mirror));
        if (committed) Assert.Equal(file.CopyName, Path.GetFileName(onlyFile));
        else Assert.True(ProjectShare.IsStageName(Path.GetFileName(onlyFile)));
        Assert.Equal(Bytes, File.ReadAllBytes(onlyFile));
    }

    [Theory]
    [InlineData("fresh", false)][InlineData("stage", false)][InlineData("published-file", false)]
    [InlineData("fresh", true)][InlineData("stage", true)][InlineData("published-file", true)]
    public async Task Publication_acknowledgement_holds_the_verified_file_and_directory(string location, bool databaseFailure)
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Проект", "", "", ""));
        var file = await journal.UploadProjectAttachment(order.Id, await Input(data.Root));
        journal.Dispose();
        var storage = data.Config["Storage:Root"]!;
        var store = new ProjectAttachmentStore(data.Source, new FileStore(data.Source, data.Config), storage);
        var mirror = Directory.CreateDirectory(Path.Combine(data.Root, "mirror")).FullName;
        var target = Path.Combine(mirror, file.CopyName);
        if (location != "fresh")
        {
            file = await store.Copy(order.Id, file.Id, file.Revision, mirror);
            await using var db = data.Source.CreateDbContext();
            var row = await db.CustomerOrderAttachments.SingleAsync();
            if (location == "stage") File.Move(target, Path.Combine(mirror, row.StageName!));
            await db.CustomerOrderAttachments.ExecuteUpdateAsync(u => u.SetProperty(f => f.State, ProjectAttachmentState.Prepared));
        }

        void AssertPinned()
        {
            Assert.True(File.Exists(target));
            Assert.Throws<IOException>(() => File.OpenRead(target).Dispose());
            using var directory = new SaveDestination(mirror, data.Source.DatabasePath, storage, directoryTarget: true);
            Assert.Throws<IOException>(() => directory.OpenDirectoryForMove()?.Dispose());
        }
        bool Publishing(DbContext db) =>
            db.ChangeTracker.Entries<CustomerOrderAttachment>().Single().Entity.State == ProjectAttachmentState.Published;
        var before = false;
        var after = false;
        using (new OnDatabaseEvent(data.Source.DatabasePath, CoreEventId.SaveChangesStarting.Name!, Publishing, () =>
        {
            AssertPinned(); before = true;
            if (databaseFailure) throw new IOException("acknowledgement failed");
        }))
        using (new OnDatabaseEvent(data.Source.DatabasePath, CoreEventId.SaveChangesCompleted.Name!, Publishing, () =>
        {
            AssertPinned(); after = true;
        }))
        {
            var copy = store.Copy(order.Id, file.Id, file.Revision, mirror);
            if (databaseFailure) Assert.Equal("acknowledgement failed", (await Assert.ThrowsAsync<IOException>(() => copy)).Message);
            else Assert.Equal(ProjectAttachmentState.Published, (await copy).State);
        }
        Assert.True(before);
        Assert.Equal(!databaseFailure, after);
        Assert.Equal(Bytes, File.ReadAllBytes(target));
        var saved = Assert.Single(await store.List(order.Id));
        Assert.Null(saved.CopyError);
        if (databaseFailure)
        {
            Assert.Equal(ProjectAttachmentState.Prepared, saved.State);
            Assert.Equal(ProjectAttachmentState.Published, (await store.Copy(order.Id, file.Id, saved.Revision, null)).State);
        }
    }

    [Theory][InlineData("unchanged")][InlineData("changed-plan")][InlineData("removed-plan")]
    [InlineData("project-reference")][InlineData("document-reference")]
    public async Task Purge_verifies_outside_the_writer_and_rechecks_current_plan_and_live_references(string scenario)
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Проект", "", "", ""));
        var document = await journal.Save(null, new() { Title = "Документ" });
        var file = await journal.UploadProjectAttachment(order.Id, await Input(data.Root));
        var files = new FileStore(data.Source, data.Config);
        await using var db = data.Source.CreateDbContext();
        var attachment = await db.CustomerOrderAttachments.AsNoTracking().SingleAsync();
        journal.Dispose();
        var store = new ProjectAttachmentStore(data.Source, files, data.Config["Storage:Root"]!);
        await store.Delete(order.Id, file.Id, file.Revision, fixture.Admin);
        var plan = await db.FileDeletions.AsNoTracking().SingleAsync();
        var path = files.Resolve(plan.StorageKey);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = files.Purge(default, () => { entered.SetResult(); return release.Task; });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Throws<IOException>(() => File.OpenRead(path).Dispose());
            Assert.Throws<IOException>(() => Directory.Move(Path.GetDirectoryName(path)!, Path.GetDirectoryName(path)! + "-moved"));
            await new FileStore(data.Source, data.Config).Purge(default).WaitAsync(TimeSpan.FromSeconds(5));
            var afterCompetitor = await db.FileDeletions.AsNoTracking().SingleAsync();
            Assert.Equal(plan.QueuedAt, afterCompetitor.QueuedAt);
            Assert.Null(afterCompetitor.LastError);
            await Task.Run(async () =>
            {
                await using var writer = data.Source.CreateDbContext();
                writer.Database.SetCommandTimeout(1);
                Assert.Equal(1, await writer.CustomerOrders.ExecuteUpdateAsync(u => u.SetProperty(o => o.Description, "Обновление проекта")));
                if (scenario == "changed-plan")
                    await writer.FileDeletions.ExecuteUpdateAsync(u => u.SetProperty(d => d.LocalHash, new string('A', 64))
                        .SetProperty(d => d.QueuedAt, plan.QueuedAt.AddMinutes(1)).SetProperty(d => d.LastError, "Новый план"));
                else if (scenario == "removed-plan")
                    await writer.FileDeletions.ExecuteDeleteAsync();
                else if (scenario == "project-reference")
                {
                    attachment.StorageKey = plan.StorageKey.ToUpperInvariant();
                    writer.CustomerOrderAttachments.Add(attachment);
                }
                else if (scenario == "document-reference")
                    writer.Attachments.Add(new Attachment { DocumentId = document.Id, FileName = file.FileName,
                        Size = file.Size, StorageKey = plan.StorageKey.ToUpperInvariant() });
                await writer.SaveChangesAsync();
            }).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { release.TrySetResult(); await cleanup.WaitAsync(TimeSpan.FromSeconds(5)); }

        if (scenario == "unchanged")
        {
            Assert.False(File.Exists(path));
            Assert.Empty(await db.FileDeletions.ToListAsync());
        }
        else if (scenario == "removed-plan")
        {
            Assert.Equal(Bytes, File.ReadAllBytes(path));
            Assert.Empty(await db.FileDeletions.ToListAsync());
        }
        else
        {
            Assert.Equal(Bytes, File.ReadAllBytes(path));
            var kept = await db.FileDeletions.AsNoTracking().SingleAsync();
            if (scenario == "changed-plan")
            {
                Assert.Equal(new string('A', 64), kept.LocalHash);
                Assert.Equal(plan.QueuedAt.AddMinutes(1), kept.QueuedAt);
                Assert.Equal("Новый план", kept.LastError);
            }
            else Assert.NotNull(kept.LastError);
        }
    }

    [Theory][InlineData("replacement")][InlineData("missing-identity")][InlineData("same-size-edit")][InlineData("missing")][InlineData("locked")]
    public async Task Purge_requires_present_matching_identity_size_and_content(string condition)
    {
        var data = NewData(); using var journal = new LocalJournal(data.Config); await journal.OpenLocal();
        var order = await journal.SaveCustomerOrder(null, 0, new("Проект", "", "", ""));
        var file = await journal.UploadProjectAttachment(order.Id, await Input(data.Root));
        var files = new FileStore(data.Source, data.Config);
        await using var db = data.Source.CreateDbContext();
        var attachment = await db.CustomerOrderAttachments.SingleAsync();
        journal.Dispose(); // Keep background cleanup out of this deterministic queue test.
        var store = new ProjectAttachmentStore(data.Source, files, data.Config["Storage:Root"]!);
        await store.Delete(order.Id, file.Id, file.Revision, fixture.Admin);
        var queued = await db.FileDeletions.AsNoTracking().SingleAsync();
        Assert.Equal(attachment.LocalIdentity, queued.LocalIdentity);
        Assert.Equal(attachment.Hash, queued.LocalHash);
        Assert.Equal(attachment.Size, queued.LocalSize);
        var path = files.Resolve(queued.StorageKey);
        var expected = Bytes;
        if (condition == "missing-identity") await db.FileDeletions.ExecuteUpdateAsync(u => u.SetProperty(f => f.LocalIdentity, (string?)null));
        else if (condition == "same-size-edit") await File.WriteAllBytesAsync(path, expected = [4, 3, 2, 1]);
        else if (condition == "missing") File.Delete(path);
        else if (condition == "replacement")
        {
            File.Move(path, path + ".original");
            using var safe = new SaveDestination(path, data.Source.DatabasePath, data.Config["Storage:Root"]!, privateStorage: true);
            using var replacement = safe.CreateTemporary(readWrite: true);
            replacement.Write(Bytes); replacement.Flush(flushToDisk: true);
            Assert.NotEqual(queued.LocalIdentity, ProjectShare.CaptureIdentity(replacement.SafeFileHandle, create: true));
            safe.Commit(replacement.SafeFileHandle, replaceIfExists: false);
        }
        using (var external = condition == "locked" ? File.OpenRead(path) : null) await files.Purge(default);
        if (condition == "missing") Assert.False(File.Exists(path));
        else Assert.Equal(expected, File.ReadAllBytes(path));
        Assert.NotNull((await db.FileDeletions.AsNoTracking().SingleAsync()).LastError);
        if (condition == "replacement") Assert.Equal(Bytes, File.ReadAllBytes(path + ".original"));
        if (condition == "locked")
        {
            await files.Purge(default);
            Assert.False(File.Exists(path));
            Assert.Empty(await db.FileDeletions.ToListAsync());
        }
    }

    [Fact] public async Task Migration_from_customer_orders_preserves_legacy_queue_and_links_and_refuses_downgrade()
    {
        const string previous = "20261119125247_CustomerOrders", attachments = "20261120081445_ProjectAttachments",
            current = "20261212075630_LocalJournalAttachments";
        var data = NewData();
        var queued = $"{Guid.NewGuid():N}/{Guid.NewGuid():N}";
        await using var db = data.Source.CreateDbContext();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(previous);
        var order = await new CustomerOrderStore(data.Source).Save(null, 0, new("Проект", "", "", ""));
        var document = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO documents (id, registration_year, registration_number, registration_date, title) VALUES ({document}, 2026, 1, {new DateOnly(2026, 1, 1)}, 'Документ');");
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO customer_order_documents (order_id, document_id) VALUES ({order.Id}, {document});");
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO file_deletions (storage_key) VALUES ({queued});");
        await migrator.MigrateAsync(attachments);
        var id = Guid.NewGuid();
        var key = $"projects/{order.Id:N}/{id:N}";
        var revision = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO customer_order_attachments (id, order_id, file_name, storage_key, size, hash, local_identity, revision, copy_state)
            VALUES ({id}, {order.Id}, 'existing.bin', {key}, 3, {new string('A', 64)}, {new string('B', 80)}, {revision}, 0);
            """);
        await data.Source.Initialize();
        Assert.Equal(current, (await db.Database.GetAppliedMigrationsAsync()).Last());
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal(queued, (await db.FileDeletions.SingleAsync()).StorageKey);
        Assert.Null((await db.FileDeletions.SingleAsync()).LocalIdentity);
        Assert.Equal(document, Assert.Single(await new CustomerOrderStore(data.Source).Documents(order.Id)).Id);
        var existing = await db.CustomerOrderAttachments.SingleAsync();
        Assert.Equal((id, key, revision), (existing.Id, existing.StorageKey, existing.Revision));
        Assert.Null(existing.FileDate);
        Assert.Empty(await db.Set<ProjectNetworkFolder>().ToListAsync());
        Assert.Empty(await db.Set<ProjectNetworkFile>().ToListAsync());
        Assert.Equal("ok", await db.Database.SqlQueryRaw<string>("SELECT integrity_check AS Value FROM pragma_integrity_check").SingleAsync());
        Assert.Empty(await db.Database.SqlQueryRaw<string>("SELECT \"table\" AS Value FROM pragma_foreign_key_check").ToListAsync());
        await db.Database.OpenConnectionAsync();
        await using var command = ((SqliteConnection)db.Database.GetDbConnection()).CreateCommand();
        command.Parameters.AddWithValue("$key", $"projects/{Guid.NewGuid():N}/{Guid.NewGuid():N}");
        foreach (var table in new[] { "attachments", "customer_order_attachments" })
        {
            command.CommandText = $"EXPLAIN QUERY PLAN SELECT EXISTS (SELECT 1 FROM {table} WHERE storage_key COLLATE NOCASE = $key)";
            await using var plan = await command.ExecuteReaderAsync();
            var details = new List<string>();
            while (await plan.ReadAsync()) details.Add(plan.GetString(3));
            Assert.Contains($"SEARCH {table} USING COVERING INDEX IX_{table}_storage_key_nocase (storage_key=?)", details);
        }
        Assert.Throws<NotSupportedException>(() => migrator.GenerateScript(current, "20261125194144_ProjectNetworkCopies"));
        Assert.Throws<NotSupportedException>(() => migrator.GenerateScript(current, attachments));
        Assert.Throws<NotSupportedException>(() => migrator.GenerateScript(attachments, previous));
    }

    private sealed class OnDatabaseEvent : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string database;
        private readonly string eventName;
        private readonly Func<DbContext, bool> matches;
        private readonly Action action;
        private readonly List<IDisposable> subscriptions = [];
        private int fired;

        internal OnDatabaseEvent(string database, bool after, Action action) :
            this(database, (after ? RelationalEventId.TransactionCommitted : RelationalEventId.TransactionCommitting).Name!, _ => true, action) { }

        internal OnDatabaseEvent(string database, string eventName, Func<DbContext, bool> matches, Action action)
        {
            this.database = database;
            this.eventName = eventName;
            this.matches = matches;
            this.action = action;
            subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "Microsoft.EntityFrameworkCore")
                subscriptions.Add(listener.Subscribe(this, name => name == eventName));
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key == eventName && value.Value is DbContextEventData { Context: { } context } &&
                context.Database.GetDbConnection().DataSource == database &&
                matches(context) && Interlocked.Exchange(ref fired, 1) == 0) action();
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void Dispose() { foreach (var subscription in subscriptions) subscription.Dispose(); }
    }
}
