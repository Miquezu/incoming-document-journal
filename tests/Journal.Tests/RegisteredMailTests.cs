using System.Diagnostics;
using Journal.Contracts;
using Journal.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class RegisteredMailTests(SqliteFixture f)
{
    private async Task<(LocalJournal Journal, Db Source, IConfiguration Config, string Root, string Share)> NewJournal(bool shareExists = true)
    {
        var root = Path.Combine(f.RunRoot, "mail_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Database"] = source.ConnectionString, ["Storage:Root"] = Path.Combine(root, "files") }).Build();
        var journal = new LocalJournal(config);
        await journal.OpenLocal();
        var share = Path.Combine(root, "Зарегистрированная почта");
        if (shareExists) Directory.CreateDirectory(share);
        await journal.SetRegisteredMailRoot(share);
        return (journal, source, config, root, share);
    }

    private static async Task<string> Original(string root, string directory, string name, byte[] bytes)
    {
        var parent = Path.Combine(root, directory); Directory.CreateDirectory(parent);
        var path = Path.Combine(parent, name); await File.WriteAllBytesAsync(path, bytes); return path;
    }
    private static string Folder(string share, DocumentDetail document) => Path.Combine(share, document.Year.ToString(), document.Number.ToString());

    [Fact] public async Task Registration_correction_requires_consent_keeps_the_old_folder_and_stops_further_copying_across_restart()
    {
        var data = await NewJournal(); Guid id; string folder; Dictionary<string, byte[]> before;
        using (var journal = data.Journal)
        {
            var d = await journal.Save(null, new() { RegistrationDate = new(2462, 1, 1) }); id = d.Id;
            await journal.Upload(id, d.Version, await Original(data.Root, "first", "old.bin", [1, 2])); d = await journal.GetDocument(id);
            var request = new RegistrationCorrection(new(2463, 2, 3), 2463, 10, "Ошибка реквизитов", d.Version);
            // Confirmation can bind a folder without changing the form version, even after the correction dialog opened.
            Assert.Null(await journal.ConfirmSharedCopy(id, d.Version, data.Share)); folder = Folder(data.Share, d);
            before = Directory.GetFiles(folder).ToDictionary(p => p, File.ReadAllBytes);
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.CorrectRegistration(id, request))).Status);
            d = await journal.CorrectRegistration(id, request with { KeepExistingFolder = true });
            Assert.Equal(folder, d.SharedCopy!.Folder); Assert.True(d.SharedCopy.RegistrationMismatch); Assert.True(d.SharedCopy.NeedsRetry);
            Assert.Equal(before.Keys.Order(), Directory.GetFiles(folder).Order()); foreach (var pair in before) Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key));
            Assert.False(Directory.Exists(Folder(data.Share, d)));
            Assert.NotNull(await journal.Upload(id, d.Version, await Original(data.Root, "later", "new.bin", [3, 4])));
            d = await journal.GetDocument(id); Assert.Equal(2, d.Attachments.Count); Assert.Equal(1, d.SharedCopy!.Copied);
            Assert.Contains("переноса/переименования", await journal.RetrySharedCopy(id));
            Assert.Equal(before.Keys.Order(), Directory.GetFiles(folder).Order()); foreach (var pair in before) Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key));
            Assert.False(Directory.Exists(Folder(data.Share, d)));
            var history = await journal.History(new() { DocumentId = id });
            Assert.Contains(history.Items, a => a.Action == "Исправление регистрации" && a.Data.Contains("\"KeepExistingFolder\":true", StringComparison.Ordinal));
        }
        using var restarted = new LocalJournal(data.Config); await restarted.OpenLocal();
        var loaded = await restarted.GetDocument(id); Assert.True(loaded.SharedCopy!.RegistrationMismatch); Assert.Equal(folder, loaded.SharedCopy.Folder);
        Assert.NotNull(await restarted.RetrySharedCopy(id)); Assert.Equal(before.Keys.Order(), Directory.GetFiles(folder).Order());
        var next = await restarted.Save(null, new() { RegistrationDate = new(2463, 1, 1) }); Assert.Equal(11, next.Number);
        var unbound = await restarted.Save(null, new() { RegistrationDate = new(2464, 1, 1) });
        unbound = await restarted.CorrectRegistration(unbound.Id, new(new(2465, 1, 1), 2465, 15, "До подтверждения папки", unbound.Version));
        Assert.Null(unbound.SharedCopy); Assert.Null(await restarted.ConfirmSharedCopy(unbound.Id, unbound.Version, data.Share));
        Assert.True(Directory.Exists(Folder(data.Share, unbound))); Assert.False((await restarted.GetDocument(unbound.Id)).SharedCopy!.RegistrationMismatch);
    }

    [Fact] public async Task Confirmation_copies_all_local_files_later_additions_and_case_collisions_without_moving_sources()
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var document = await journal.Save(null, new() { RegistrationDate = new(2025, 12, 31) });
        var first = await Original(data.Root, "first", "Письмо.txt", [1, 2, 255]);
        var second = await Original(data.Root, "second", "письмо.TXT", [3, 4]);
        Assert.Null(await journal.Upload(document.Id, document.Version, first)); document = await journal.GetDocument(document.Id);
        Assert.Null(await journal.Upload(document.Id, document.Version, second)); document = await journal.GetDocument(document.Id);
        Assert.Null(document.SharedCopy); Assert.Empty(Directory.GetFileSystemEntries(data.Share));
        Assert.Null(await journal.ConfirmSharedCopy(document.Id, document.Version, data.Share));
        document = await journal.GetDocument(document.Id);
        Assert.Equal(2, document.SharedCopy!.Copied); Assert.False(document.SharedCopy.NeedsRetry);
        var folder = Folder(data.Share, document);
        Assert.Equal(new byte[] { 1, 2, 255 }, File.ReadAllBytes(Path.Combine(folder, "Письмо.txt")));
        Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(Path.Combine(folder, "письмо (1).TXT")));
        var later = await Original(data.Root, "later", "Письмо.txt", []);
        var firstBlob = Path.Combine(data.Root, "files", document.Id.ToString("N"), document.Attachments[0].Id.ToString("N"));
        using (var oldBlobLocked = new FileStream(firstBlob, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Null(await journal.Upload(document.Id, document.Version, later)); // Adding one file must not reread every previously confirmed blob.
        document = await journal.GetDocument(document.Id);
        Assert.Equal(3, document.SharedCopy!.Copied); Assert.Empty(File.ReadAllBytes(Path.Combine(folder, "Письмо (2).txt")));
        var names = Directory.GetFiles(folder).Order().ToArray();
        Assert.Null(await journal.RetrySharedCopy(document.Id)); Assert.Equal(names, Directory.GetFiles(folder).Order());
        Assert.Equal(new byte[] { 1, 2, 255 }, File.ReadAllBytes(first)); Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(second)); Assert.True(File.Exists(later));
        Assert.Empty(Directory.GetFiles(data.Share, "*.part", SearchOption.AllDirectories));
        await using var db = data.Source.CreateDbContext();
        Assert.All(await db.Attachments.Where(a => a.DocumentId == document.Id).ToListAsync(), a =>
        { Assert.NotNull(a.CopiedAt); Assert.Equal(64, a.CopyHash!.Length); Assert.True(File.Exists(Path.Combine(data.Root, "files", a.StorageKey))); });
    }

    [Fact] public async Task Offline_root_preserves_local_uploads_and_durable_warnings_and_retry_works_after_restart()
    {
        var data = await NewJournal(shareExists: false);
        Guid id; int version;
        using (var journal = data.Journal)
        {
            var document = await journal.Save(null, new()); id = document.Id;
            var first = await Original(data.Root, "first", "Первое.bin", [5, 6]);
            await journal.Upload(id, document.Version, first); document = await journal.GetDocument(id);
            Assert.NotNull(await journal.ConfirmSharedCopy(id, document.Version, data.Share));
            var second = await Original(data.Root, "second", "Второе.bin", [7, 8]);
            Assert.NotNull(await journal.Upload(id, document.Version, second)); document = await journal.GetDocument(id); version = document.Version;
            Assert.NotNull(document.SharedCopy!.LastError); Assert.True(document.SharedCopy.NeedsRetry); Assert.False(Directory.Exists(data.Share));
            Assert.Equal(2, document.Attachments.Count);
        }
        using var restarted = new LocalJournal(data.Config);
        await restarted.OpenLocal();
        Assert.Equal(data.Share, await restarted.RegisteredMailRoot());
        var pending = await restarted.GetDocument(id); Assert.Equal(version, pending.Version); Assert.NotNull(pending.SharedCopy!.LastError);
        foreach (var file in pending.Attachments)
        {
            var output = Path.Combine(data.Root, file.Id + ".download"); await restarted.Download(id, file.Id, output); Assert.Equal(2, new FileInfo(output).Length);
        }
        Directory.CreateDirectory(data.Share);
        Assert.Null(await restarted.RetrySharedCopy(id));
        var copied = await restarted.GetDocument(id); Assert.Equal(2, copied.SharedCopy!.Copied); Assert.False(copied.SharedCopy.NeedsRetry);
        Assert.Equal(new byte[] { 5, 6 }, File.ReadAllBytes(Path.Combine(Folder(data.Share, copied), "Первое.bin")));
        Assert.Equal(new byte[] { 7, 8 }, File.ReadAllBytes(Path.Combine(Folder(data.Share, copied), "Второе.bin")));
        Assert.Equal(version, copied.Version); Assert.Equal(2, copied.Attachments.Count);
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task Recreated_directory_restores_old_copies_or_keeps_missing_files_pending_across_restart(bool unreadableOldBlob)
    {
        var data = await NewJournal();
        Guid id; string folder; Guid oldId;
        using (var journal = data.Journal)
        {
            var document = await journal.Save(null, new()); id = document.Id;
            await journal.Upload(id, document.Version, await Original(data.Root, "old-source", "old.bin", [1, 2])); document = await journal.GetDocument(id);
            oldId = Assert.Single(document.Attachments).Id;
            Assert.Null(await journal.ConfirmSharedCopy(id, document.Version, data.Share));
            folder = Folder(data.Share, document);
            Directory.Move(folder, folder + ".removed-test"); // Only this new test directory; retain its bytes instead of deleting them.
            var oldBlob = Path.Combine(data.Root, "files", id.ToString("N"), oldId.ToString("N"));
            using var locked = unreadableOldBlob ? new FileStream(oldBlob, FileMode.Open, FileAccess.Read, FileShare.None) : null;
            var warning = await journal.Upload(id, document.Version, await Original(data.Root, "new-source", "new.bin", [3, 4]));
            document = await journal.GetDocument(id);
            Assert.Equal(unreadableOldBlob, warning is not null);
            Assert.Equal(unreadableOldBlob ? 1 : 2, document.SharedCopy!.Copied);
            Assert.Equal(unreadableOldBlob, document.SharedCopy.NeedsRetry);
            Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(Path.Combine(folder, "new.bin")));
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(folder + ".removed-test", "old.bin")));
            await using var db = data.Source.CreateDbContext();
            Assert.Equal(unreadableOldBlob, await db.Attachments.Where(a => a.Id == oldId).Select(a => a.CopiedAt == null).SingleAsync());
            Assert.Equal(!unreadableOldBlob, File.Exists(Path.Combine(folder, "old.bin")));
        }
        using var restarted = new LocalJournal(data.Config); await restarted.OpenLocal();
        Assert.Equal(unreadableOldBlob, (await restarted.GetDocument(id)).SharedCopy!.NeedsRetry);
        Assert.Null(await restarted.RetrySharedCopy(id));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(folder, "old.bin")));
        Assert.Equal(2, (await restarted.GetDocument(id)).SharedCopy!.Copied);
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task Confirmation_rejects_a_changed_or_cleared_UI_root_without_binding_or_copying(bool clear)
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var document = await journal.Save(null, new());
        await journal.Upload(document.Id, document.Version, await Original(data.Root, "source", "local.bin", [5])); document = await journal.GetDocument(document.Id);
        var shownRoot = await journal.RegisteredMailRoot();
        var nextRoot = clear ? "" : Path.Combine(data.Root, "Другой корень");
        if (!clear) Directory.CreateDirectory(nextRoot);
        await journal.SetRegisteredMailRoot(nextRoot);
        var error = await Assert.ThrowsAsync<ApiError>(() => journal.ConfirmSharedCopy(document.Id, document.Version, shownRoot));
        Assert.Equal(409, error.Status); Assert.Contains("подтвердите", error.Message);
        var loaded = await journal.GetDocument(document.Id); Assert.Null(loaded.SharedCopy); Assert.Equal(document.Version, loaded.Version);
        await using var db = data.Source.CreateDbContext();
        Assert.Empty(await db.RegisteredMailFolders.ToListAsync());
        Assert.Empty(await db.Audit.Where(a => a.DocumentId == document.Id && a.Action == "Подтверждение общей копии").ToListAsync());
        Assert.Empty(Directory.GetFileSystemEntries(data.Share));
        if (!clear)
        {
            Assert.Empty(Directory.GetFileSystemEntries(nextRoot));
            Assert.Null(await journal.ConfirmSharedCopy(document.Id, document.Version, nextRoot));
            Assert.Equal(new byte[] { 5 }, File.ReadAllBytes(Path.Combine(Folder(nextRoot, document), "local.bin")));
            await journal.SetRegisteredMailRoot(shownRoot);
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => journal.ConfirmSharedCopy(document.Id, document.Version, shownRoot))).Status);
            Assert.Equal(Folder(nextRoot, document), (await journal.GetDocument(document.Id)).SharedCopy!.Folder);
            Assert.Empty(Directory.GetFileSystemEntries(shownRoot));
        }
    }

    [Fact] public async Task Observed_missing_file_stays_pending_when_the_restore_budget_expires_and_after_restart()
    {
        var data = await NewJournal();
        Guid id; string path;
        using (var journal = data.Journal)
        {
            var document = await journal.Save(null, new()); id = document.Id;
            await journal.Upload(id, document.Version, await Original(data.Root, "source", "missing.bin", [8])); document = await journal.GetDocument(id);
            Assert.Null(await journal.ConfirmSharedCopy(id, document.Version, data.Share));
            var attachment = Assert.Single(document.Attachments);
            path = Path.Combine(Folder(data.Share, document), "missing.bin"); File.Move(path, path + ".removed-test");
            using var stop = new CancellationTokenSource();
            using var cancelRestore = new CancelOldVerification(data.Source.DatabasePath, attachment.Id, stop.Cancel, cancelOnInvalidation: true);
            var copier = new RegisteredMailStore(data.Source, new FileStore(data.Source, data.Config), Path.Combine(data.Root, "files"));
            Assert.NotNull(await copier.TryCopy(id, verifyCompleted: true, stop.Token));
            Assert.True(cancelRestore.Observed); Assert.False(File.Exists(path));
            Assert.Equal(0, (await journal.GetDocument(id)).SharedCopy!.Copied);
        }
        using var restarted = new LocalJournal(data.Config); await restarted.OpenLocal();
        var pending = await restarted.GetDocument(id); Assert.Equal(0, pending.SharedCopy!.Copied); Assert.True(pending.SharedCopy.NeedsRetry);
        Assert.Null(await restarted.RetrySharedCopy(id)); Assert.Equal(new byte[] { 8 }, File.ReadAllBytes(path));
    }

    [Theory][InlineData(0)][InlineData(1)][InlineData(2)]
    public async Task Retry_copies_pending_work_before_old_verification_and_timeout_does_not_promote_healthy_copies(int scenario)
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var document = await journal.Save(null, new());
        await journal.Upload(document.Id, document.Version, await Original(data.Root, "old-one", "old-one.bin", [1])); document = await journal.GetDocument(document.Id);
        var oldId = Assert.Single(document.Attachments).Id;
        await journal.Upload(document.Id, document.Version, await Original(data.Root, "old-two", "old-two.bin", [2])); document = await journal.GetDocument(document.Id);
        Assert.Null(await journal.ConfirmSharedCopy(document.Id, document.Version, data.Share));
        var files = new FileStore(data.Source, data.Config);
        await using (var input = new MemoryStream([3]))
            await files.Upload(document.Id, document.Version, "pending.bin", input, 1, journal.Actor, default);
        document = await journal.GetDocument(document.Id);
        var pending = Assert.Single(document.Attachments, a => a.FileName == "pending.bin");
        if (scenario == 1)
        {
            Assert.Null(await journal.RetrySharedCopy(document.Id));
            await using var db = data.Source.CreateDbContext();
            await db.Attachments.Where(a => a.Id == pending.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.CopyError, "Прежняя ошибка"));
        }
        if (scenario == 2)
        {
            await using var db = data.Source.CreateDbContext();
            await db.Attachments.Where(a => a.Id == oldId).ExecuteUpdateAsync(u => u.SetProperty(a => a.CopyError, "Прежняя проверка не успела"));
        }
        using var stop = new CancellationTokenSource();
        using (var cancelOldRead = new CancelOldVerification(data.Source.DatabasePath, oldId, stop.Cancel))
        {
            var copier = new RegisteredMailStore(data.Source, files, Path.Combine(data.Root, "files"));
            Assert.NotNull(await copier.TryCopy(document.Id, verifyCompleted: true, stop.Token));
            Assert.True(cancelOldRead.Observed); // Deterministic expiry as old verification starts, without a real 15-minute wait.
        }
        document = await journal.GetDocument(document.Id);
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(Path.Combine(Folder(data.Share, document), "pending.bin")));
        Assert.Equal(scenario == 2 ? 2 : 3, document.SharedCopy!.Copied); Assert.NotNull(document.SharedCopy.LastError);
        await using (var db = data.Source.CreateDbContext())
            Assert.All(await db.Attachments.Where(a => a.DocumentId == document.Id).ToListAsync(), a =>
            {
                Assert.NotNull(a.CopiedAt);
                if (scenario == 2 && a.Id == oldId) Assert.NotNull(a.CopyError); else Assert.Null(a.CopyError);
            });
        Assert.Null(await journal.RetrySharedCopy(document.Id));
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task Existing_foreign_number_directory_is_never_claimed_or_modified(bool marker)
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var document = await journal.Save(null, new());
        var file = await Original(data.Root, "source", "Новое.bin", [1]); await journal.Upload(document.Id, document.Version, file); document = await journal.GetDocument(document.Id);
        var folder = Folder(data.Share, document); Directory.CreateDirectory(folder);
        var canary = Path.Combine(folder, "Чужое.bin"); File.WriteAllBytes(canary, [9, 9]);
        if (marker) File.WriteAllText(Path.Combine(folder, RegisteredMailStore.OwnerFile), $"DocumentJournal/1\n{Guid.NewGuid():N}\n{document.Id:D}\n{document.Year}/{document.Number}\n");
        var before = Directory.GetFiles(folder).ToDictionary(p => p, File.ReadAllBytes);
        Assert.NotNull(await journal.ConfirmSharedCopy(document.Id, document.Version, data.Share)); Assert.NotNull(await journal.RetrySharedCopy(document.Id));
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(folder).Order()); foreach (var pair in before) Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key));
        var loaded = await journal.GetDocument(document.Id); Assert.True(loaded.SharedCopy!.NeedsRetry); Assert.Equal(0, loaded.SharedCopy.Copied);
        Assert.NotNull(loaded.SharedCopy.LastError); Assert.True(File.Exists(file));
        Assert.Equal(document.Number, loaded.Number);
    }

    [Fact] public async Task Preexisting_identical_files_and_owner_marker_name_get_suffixes_without_overwriting()
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var document = await journal.Save(null, new()); Assert.Null(await journal.ConfirmSharedCopy(document.Id, document.Version, data.Share));
        var folder = Folder(data.Share, document); var owner = File.ReadAllBytes(Path.Combine(folder, RegisteredMailStore.OwnerFile));
        File.WriteAllBytes(Path.Combine(folder, "same.bin"), [4]);
        var file = await Original(data.Root, "source", "same.bin", [4]);
        Assert.Null(await journal.Upload(document.Id, document.Version, file)); document = await journal.GetDocument(document.Id);
        Assert.Equal("same (1).bin", Assert.Single(document.Attachments).CopyName);
        var markerNamedFile = await Original(data.Root, "source", RegisteredMailStore.OwnerFile, [8]);
        Assert.Null(await journal.Upload(document.Id, document.Version, markerNamedFile)); document = await journal.GetDocument(document.Id);
        Assert.Equal(owner, File.ReadAllBytes(Path.Combine(folder, RegisteredMailStore.OwnerFile)));
        Assert.Contains(document.Attachments, a => a.FileName == RegisteredMailStore.OwnerFile && a.CopyName != RegisteredMailStore.OwnerFile);
        Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(Path.Combine(folder, "same.bin"))); Assert.Equal(2, document.SharedCopy!.Copied);
        Directory.CreateDirectory(Path.Combine(folder, "directory.bin"));
        var directoryNamedFile = await Original(data.Root, "source", "directory.bin", [6]);
        Assert.Null(await journal.Upload(document.Id, document.Version, directoryNamedFile)); document = await journal.GetDocument(document.Id);
        Assert.Contains(document.Attachments, a => a.FileName == "directory.bin" && a.CopyName == "directory (1).bin");
        Assert.True(Directory.Exists(Path.Combine(folder, "directory.bin")));
    }

    [Fact] public async Task Published_copy_with_lost_SQLite_ack_is_recovered_without_duplicate_and_external_edits_are_preserved()
    {
        var data = await NewJournal();
        Guid id; Guid attachmentId; string folder;
        using (var journal = data.Journal)
        {
            var document = await journal.Save(null, new()); id = document.Id;
            await journal.Upload(id, document.Version, await Original(data.Root, "source", "Документ.bin", [1, 5, 9])); document = await journal.GetDocument(id);
            Assert.Null(await journal.ConfirmSharedCopy(id, document.Version, data.Share)); folder = Folder(data.Share, document);
            attachmentId = Assert.Single(document.Attachments).Id;
            await using var db = data.Source.CreateDbContext();
            await db.Attachments.Where(a => a.Id == attachmentId).ExecuteUpdateAsync(u => u.SetProperty(a => a.CopiedAt, (DateTimeOffset?)null));
        }
        using var restarted = new LocalJournal(data.Config); await restarted.OpenLocal();
        var names = Directory.GetFiles(folder).Order().ToArray(); Assert.Null(await restarted.RetrySharedCopy(id)); Assert.Equal(names, Directory.GetFiles(folder).Order());
        Assert.False((await restarted.GetDocument(id)).SharedCopy!.NeedsRetry);
        File.WriteAllBytes(Path.Combine(folder, "Документ.bin"), [99]); // External edits/partial copies are never replaced, even on retry.
        Assert.Null(await restarted.RetrySharedCopy(id));
        var loaded = await restarted.GetDocument(id); Assert.Equal("Документ (1).bin", Assert.Single(loaded.Attachments).CopyName);
        Assert.Equal(new byte[] { 99 }, File.ReadAllBytes(Path.Combine(folder, "Документ.bin")));
        Assert.Equal(new byte[] { 1, 5, 9 }, File.ReadAllBytes(Path.Combine(folder, "Документ (1).bin")));
    }

    [Fact] public async Task One_unreadable_local_blob_does_not_lose_or_block_other_files_and_error_survives_restart()
    {
        var data = await NewJournal();
        Guid id; string blob;
        using (var journal = data.Journal)
        {
            var document = await journal.Save(null, new()); id = document.Id;
            await journal.Upload(id, document.Version, await Original(data.Root, "one", "one.bin", [1])); document = await journal.GetDocument(id);
            var firstId = Assert.Single(document.Attachments).Id;
            await journal.Upload(id, document.Version, await Original(data.Root, "two", "two.bin", [2])); document = await journal.GetDocument(id);
            blob = Path.Combine(data.Root, "files", id.ToString("N"), firstId.ToString("N"));
            using var locked = new FileStream(blob, FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.NotNull(await journal.ConfirmSharedCopy(id, document.Version, data.Share));
            document = await journal.GetDocument(id); Assert.Equal(1, document.SharedCopy!.Copied); Assert.True(document.SharedCopy.FolderReady);
            Assert.NotNull(Assert.Single(document.Attachments, a => a.Id == firstId).CopyError);
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Path.Combine(Folder(data.Share, document), "two.bin")));
        }
        using var restarted = new LocalJournal(data.Config); await restarted.OpenLocal();
        Assert.NotNull((await restarted.GetDocument(id)).SharedCopy!.LastError);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(blob)); Assert.Null(await restarted.RetrySharedCopy(id));
        Assert.Equal(2, (await restarted.GetDocument(id)).SharedCopy!.Copied);
    }

    [Fact] public async Task Changing_or_clearing_settings_never_redirects_existing_cards_and_delete_keeps_shared_folder()
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var document = await journal.Save(null, new()); Assert.Null(await journal.ConfirmSharedCopy(document.Id, document.Version, data.Share));
        var otherShare = Path.Combine(data.Root, "Другая папка"); Directory.CreateDirectory(otherShare); await journal.SetRegisteredMailRoot(otherShare);
        await journal.Upload(document.Id, document.Version, await Original(data.Root, "source", "stay.bin", [7])); document = await journal.GetDocument(document.Id);
        var folder = Folder(data.Share, document); Assert.True(File.Exists(Path.Combine(folder, "stay.bin"))); Assert.Empty(Directory.GetFileSystemEntries(otherShare));
        var other = await journal.Save(null, new()); Assert.Null(await journal.ConfirmSharedCopy(other.Id, other.Version, otherShare)); Assert.True(Directory.Exists(Folder(otherShare, other)));
        await journal.SetRegisteredMailRoot(""); Assert.Null(await journal.RetrySharedCopy(document.Id));
        var unconfirmed = await journal.Save(null, new()); Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.ConfirmSharedCopy(unconfirmed.Id, unconfirmed.Version, ""))).Status);
        var before = Directory.GetFiles(folder).ToDictionary(p => p, File.ReadAllBytes);
        var file = Assert.Single(document.Attachments);
        await journal.DeleteFile(document.Id, file.Id, document.Version); document = await journal.GetDocument(document.Id);
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(folder).Order());
        await journal.Upload(document.Id, document.Version, await Original(data.Root, "second", "keep-on-card-delete.bin", [6])); document = await journal.GetDocument(document.Id);
        before = Directory.GetFiles(folder).ToDictionary(p => p, File.ReadAllBytes);
        await journal.Archive(document.Id, document.Version, true); await journal.Delete(document.Id, document.Version + 1);
        await new FileStore(data.Source, data.Config).Purge(default);
        await using var db = data.Source.CreateDbContext(); Assert.False(await db.RegisteredMailFolders.AnyAsync(s => s.DocumentId == document.Id));
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(folder).Order()); foreach (var pair in before) Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key));
        Assert.Contains((await journal.History(new() { DocumentId = document.Id })).Items, a => a.Action == "Окончательное удаление");
    }

    [Fact] public async Task Every_local_instance_can_configure_confirm_and_retry_shared_copies_but_stale_versions_are_rejected()
    {
        var data = await NewJournal(); using var admin = data.Journal;
        var document = await admin.Save(null, new());
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiError>(() => admin.ConfirmSharedCopy(document.Id, document.Version + 1, data.Share))).Status);
        using var other = new LocalJournal(data.Config); await other.OpenLocal();
        Assert.Equal(data.Share, await other.RegisteredMailRoot());
        await other.SetRegisteredMailRoot(data.Share);
        Assert.Null(await other.ConfirmSharedCopy(document.Id, document.Version, data.Share));
        Assert.Null(await other.RetrySharedCopy(document.Id));
        var visible = await other.GetDocument(document.Id); Assert.NotNull(visible.SharedCopy); Assert.Contains(data.Share, visible.SharedCopy.Folder);
        Assert.Null(await admin.RetrySharedCopy(document.Id));
        Assert.Single(Directory.GetDirectories(data.Share));
    }

    [Fact] public async Task Lost_marker_or_changed_canonical_root_never_reclaims_a_directory_or_redirects_a_retry()
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var document = await journal.Save(null, new());
        await journal.Upload(document.Id, document.Version, await Original(data.Root, "source", "owned.bin", [2])); document = await journal.GetDocument(document.Id);
        Assert.Null(await journal.ConfirmSharedCopy(document.Id, document.Version, data.Share));
        var folder = Folder(data.Share, document); var marker = Path.Combine(folder, RegisteredMailStore.OwnerFile);
        File.Move(marker, marker + ".held");
        try
        {
            Assert.NotNull(await journal.RetrySharedCopy(document.Id)); Assert.False(File.Exists(marker));
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Path.Combine(folder, "owned.bin")));
        }
        finally { File.Move(marker + ".held", marker); }
        await using var db = data.Source.CreateDbContext();
        await db.RegisteredMailFolders.Where(s => s.DocumentId == document.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.ResolvedRoot, "another resource"));
        Assert.Contains("другой диск/ресурс", await journal.RetrySharedCopy(document.Id));
        Assert.Equal(2, Directory.GetFiles(folder).Length);
    }

    [Fact] public async Task Internal_storage_and_changed_registration_binding_fail_closed_without_touching_files()
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var document = await journal.Save(null, new());
        await journal.SetRegisteredMailRoot(Path.Combine(data.Root, "files"));
        await journal.Upload(document.Id, document.Version, await Original(data.Root, "source", "safe.bin", [3])); document = await journal.GetDocument(document.Id);
        Assert.NotNull(await journal.ConfirmSharedCopy(document.Id, document.Version, Path.Combine(data.Root, "files")));
        Assert.False(Directory.Exists(Path.Combine(data.Root, "files", document.Year.ToString())));
        Assert.Single((await journal.GetDocument(document.Id)).Attachments);
        await using var db = data.Source.CreateDbContext();
        await db.RegisteredMailFolders.Where(s => s.DocumentId == document.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Year, document.Year + 1));
        var warning = await journal.RetrySharedCopy(document.Id); Assert.Contains("переноса/переименования", warning);
        Assert.Empty(Directory.GetFileSystemEntries(data.Share));
    }

    [Fact] public async Task No_replace_publish_rejects_a_file_created_during_copy_and_preserves_the_canary()
    {
        var data = await NewJournal(); using var journal = data.Journal;
        var destination = Path.Combine(data.Share, "race.bin");
        using var safe = new SaveDestination(destination, data.Source.DatabasePath, Path.Combine(data.Root, "files"), allowNetwork: true);
        await using (var output = safe.CreateTemporary())
        {
            await output.WriteAsync(new byte[] { 1, 2 }); output.Flush(true);
            File.WriteAllBytes(destination, [9, 8]);
            try { Assert.Throws<IOException>(() => safe.Commit(output.SafeFileHandle, replaceIfExists: false)); }
            finally { SaveDestination.Discard(output.SafeFileHandle); }
        }
        Assert.Equal(new byte[] { 9, 8 }, File.ReadAllBytes(destination)); Assert.Empty(Directory.GetFiles(data.Share, "*.part"));
    }

    [Fact] public async Task Additive_migration_preserves_a_real_initial_schema_accounts_blobs_history_and_counters()
    {
        var root = Path.Combine(f.RunRoot, "old_mail_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root);
        var user = Guid.NewGuid(); var doc = Guid.NewGuid(); var attachment = Guid.NewGuid();
        var key = $"{doc:N}/{attachment:N}"; var hash = "opaque-legacy-hash";
        await using (var old = source.CreateDbContext())
        {
            await old.GetService<IMigrator>().MigrateAsync("20261112061751_InitialSqlite");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO users(id,login,full_name,password_hash,is_admin) VALUES({user},{"admin"},{"Существующий администратор"},{hash},1)");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO documents(id,registration_year,registration_number,registration_date,title) VALUES({doc},2024,12,{new DateOnly(2024, 3, 4)},{"Существующая карточка"})");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO annual_counters(year,last_number) VALUES(2024,20)");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO attachments(id,document_id,file_name,storage_key,size) VALUES({attachment},{doc},{"Старое.bin"},{key},3)");
            await old.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO audit(actor_id,actor,action,data,document_id,registration_year,registration_number) VALUES({user},{"Автор"},{"Прежняя история"},{"{}"},{doc},2024,12)");
        }
        var storage = Path.Combine(root, "files"); Directory.CreateDirectory(Path.Combine(storage, doc.ToString("N"))); File.WriteAllBytes(Path.Combine(storage, key), [1, 2, 3]);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Database"] = source.ConnectionString, ["Storage:Root"] = storage }).Build();
        using var journal = new LocalJournal(config); await journal.OpenLocal();
        var loaded = await journal.GetDocument(doc); Assert.Equal(12, loaded.Number); Assert.Equal(1, loaded.Version); Assert.Null(loaded.SharedCopy);
        Assert.Equal(attachment, Assert.Single(loaded.Attachments).Id); Assert.Equal("Существующая карточка", loaded.Title);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(storage, key)));
        await using var db = source.CreateDbContext(); Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal(hash, await db.Users.Where(u => u.Id == user).Select(u => u.PasswordHash).SingleAsync());
        Assert.Empty(await db.RegisteredMailFolders.ToListAsync()); Assert.Empty(await journal.RegisteredMailRoot());
        Assert.Contains((await journal.History(new() { DocumentId = doc })).Items, a => a.Action == "Прежняя история");
        Assert.Equal(21, (await journal.Save(null, new() { RegistrationDate = loaded.RegistrationDate })).Number);
    }

    [Theory][InlineData("relative\\folder")][InlineData(@"\\?\C:\folder")][InlineData(@"\\.\C:\folder")]
    [InlineData(@"C:\folder\..\other")][InlineData(@"C:\folder:stream")][InlineData(@"C:\folder.")][InlineData(@"C:\")][InlineData(@"\\server\share\")]
    public void Settings_reject_ambiguous_device_and_root_only_paths_without_accessing_the_network(string path) => Assert.Throws<ApiError>(() => SaveDestination.SharedPath(path));

    [Fact] public void UNC_syntax_and_suffixed_maximum_length_names_are_validated_without_network_IO()
    {
        Assert.Equal(@"\\server\share\Зарегистрированная почта", SaveDestination.SharedPath(@"\\server\share\Зарегистрированная почта\"));
        foreach (var original in new[] { "file", "Документ.pdf", new string('a', 251) + ".txt", "a." + new string('x', 253), "a." + new string('x', 244) + " ." + new string('x', 7), new string('a', 248) + "😀.bin" })
        {
            var name = RegisteredMailStore.CopyName(original, 1234); Assert.True(name.Length <= 255); Assert.Contains(" (1234)", name); Assert.NotEqual(original, name); Assert.Equal(name, FileStore.ValidateName(name));
        }
    }

    private sealed class CancelOldVerification : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string database;
        private readonly Guid attachment;
        private readonly Action cancel;
        private readonly bool cancelOnInvalidation;
        private readonly List<IDisposable> subscriptions = [];
        public bool Observed { get; private set; }
        public CancelOldVerification(string database, Guid attachment, Action cancel, bool cancelOnInvalidation = false)
        {
            this.database = database; this.attachment = attachment; this.cancel = cancel; this.cancelOnInvalidation = cancelOnInvalidation;
            subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }
        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "Microsoft.EntityFrameworkCore")
                subscriptions.Add(listener.Subscribe(this, name => name == RelationalEventId.CommandExecuted.Name));
        }
        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (Observed || value.Value is not CommandEventData data || data.Connection.DataSource != database) return;
            if (cancelOnInvalidation
                ? !data.Command.CommandText.StartsWith("UPDATE \"attachments\" SET \"copied_at\"", StringComparison.Ordinal)
                : !data.Command.CommandText.StartsWith("SELECT", StringComparison.Ordinal)) return;
            foreach (System.Data.Common.DbParameter parameter in data.Command.Parameters)
                if (Guid.TryParse(parameter.Value?.ToString(), out var id) && id == attachment)
                { Observed = true; cancel(); break; }
        }
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void Dispose() { foreach (var subscription in subscriptions) subscription.Dispose(); }
    }
}
