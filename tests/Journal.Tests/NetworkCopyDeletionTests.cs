using Journal.Contracts;
using Journal.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class NetworkCopyDeletionTests(SqliteFixture fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deleting_attachment_only_affects_its_tracked_copies_when_requested(bool deleteNetworkCopies)
    {
        var (journal, root, share) = await Open();
        using var _ = journal;
        var (document, registered) = await RegisteredDocument(journal, root, share);
        var attachment = Assert.Single(document.Attachments);
        var project = await NewProject(journal, "Проект");
        await journal.LinkCustomerOrderDocument(project.Id, document.Id);
        var folder = await ProjectFolder(journal, project.Id);
        var projectCopy = Assert.Single(Directory.GetFiles(folder, "*.txt"));
        var unrelated = Path.Combine(folder, "чужой.txt");
        File.Copy(projectCopy, unrelated);

        await journal.DeleteFile(document.Id, attachment.Id, document.Version, deleteNetworkCopies);

        Assert.Empty((await journal.GetDocument(document.Id)).Attachments);
        Assert.Equal(!deleteNetworkCopies, File.Exists(projectCopy));
        Assert.Equal(!deleteNetworkCopies, File.Exists(registered));
        Assert.True(File.Exists(unrelated));
        Assert.True(File.Exists(Path.Combine(folder, ".documentjournal-project-owner")));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(registered)!, ".documentjournal-owner")));
    }

    [Fact]
    public async Task Replaced_copy_retains_archived_document_even_after_another_copy_was_removed()
    {
        var (journal, root, share) = await Open();
        using var _ = journal;
        var (document, registered) = await RegisteredDocument(journal, root, share);
        var project = await NewProject(journal, "Проект");
        await journal.LinkCustomerOrderDocument(project.Id, document.Id);
        var projectCopy = Assert.Single(Directory.GetFiles(await ProjectFolder(journal, project.Id), "*.txt"));
        var replacement = Path.Combine(root, "replacement.txt");
        File.Copy(projectCopy, replacement);
        File.Move(replacement, projectCopy, overwrite: true);
        await journal.Archive(document.Id, document.Version, true);
        var archived = await journal.GetDocument(document.Id);

        await Assert.ThrowsAsync<ApiError>(() => journal.Delete(archived.Id, document.Version, deleteNetworkCopies: true));
        Assert.True(File.Exists(registered));

        await using (var db = new Db("Data Source=" + journal.DatabasePath).CreateDbContext())
        {
            var folder = await db.RegisteredMailFolders.SingleAsync();
            folder.LastError = "Прежняя ошибка копирования";
            await db.SaveChangesAsync();
        }
        var stale = Assert.Single(await journal.ReadNetworkQueue(), r => r.Id == archived.Id);
        Assert.True(stale.CanRetry);
        var error = await Assert.ThrowsAsync<ApiError>(() => journal.Delete(archived.Id, archived.Version, deleteNetworkCopies: true));
        Assert.Contains("Локальные данные сохранены", error.Message);
        Assert.False(File.Exists(registered));
        Assert.True(File.Exists(projectCopy));
        var partial = await journal.GetDocument(archived.Id);
        var remaining = Assert.Single(partial.Attachments);
        Assert.Equal("Сетевая копия удалена", remaining.CopyStatus);
        Assert.True(partial.SharedCopy!.NeedsAttention);
        Assert.False(partial.SharedCopy.CanRetry);
        Assert.Equal(1, partial.SharedCopy.Deletions);
        Assert.DoesNotContain(await journal.ReadNetworkQueue(), row => row.Id == archived.Id);
        var row = Assert.Single(await journal.Rows(new() { Archive = "archived", SharedCopy = "attention" }));
        Assert.Equal(archived.Id, row.Id);
        Assert.Equal("attention", row.SharedCopyState);
        Assert.Empty(await journal.Rows(new() { Archive = "archived", SharedCopy = "completed" }));
        await journal.RetrySharedCopy(document.Id);
        await journal.RetryNetworkQueue(stale);
        var afterRetry = (await journal.GetDocument(document.Id)).SharedCopy!;
        Assert.Equal("Прежняя ошибка копирования", afterRetry.LastError);
        Assert.Equal(partial.SharedCopy.LastAttemptAt, afterRetry.LastAttemptAt);
        Assert.False(File.Exists(registered));

        var archive = Path.Combine(root, "partial-delete.journalbackup");
        var restored = Path.Combine(root, "restore-partial-delete");
        await journal.CreateBackup(archive);
        await journal.RestoreBackup(archive, restored);
        await using (var snapshot = new Db("Data Source=" + Path.Combine(restored, "journal.db")).CreateDbContext())
        {
            var file = await snapshot.Attachments.SingleAsync();
            Assert.Equal(NetworkDeletionState.Confirmed, file.NetworkDeletion);
            Assert.Null(file.NetworkIdentity);
            Assert.Empty(await snapshot.Set<ProjectNetworkFile>().ToListAsync());
        }

        await using (var db = new Db("Data Source=" + journal.DatabasePath).CreateDbContext())
            await db.RegisteredMailFolders.Where(f => f.DocumentId == archived.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(f => f.Year, archived.Year + 1));
        var mismatch = (await journal.GetDocument(archived.Id)).SharedCopy!;
        Assert.True(mismatch.RegistrationMismatch);
        Assert.False(Assert.Single(await journal.ReadNetworkQueue(), row => row.Id == archived.Id).CanRetry);
        Assert.Contains("переноса/переименования", await journal.RetryNetworkQueue(stale));
        Assert.Contains("переноса/переименования", await journal.RetrySharedCopy(archived.Id));
        Assert.Equal(mismatch, (await journal.GetDocument(archived.Id)).SharedCopy);
        Assert.False(File.Exists(registered));

        await journal.Delete(archived.Id, archived.Version);
        Assert.True(File.Exists(projectCopy));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deleting_project_keeps_linked_originals_other_projects_and_detached_copies(bool deleteNetworkCopies)
    {
        var (journal, root, share) = await Open();
        using var _ = journal;
        var (document, registered) = await RegisteredDocument(journal, root, share);
        var project = await NewProject(journal, "Удаляемый");
        var other = await NewProject(journal, "Другой");
        await journal.LinkCustomerOrderDocument(project.Id, document.Id);
        await journal.LinkCustomerOrderDocument(other.Id, document.Id);
        var folder = await ProjectFolder(journal, project.Id);
        var linkedCopy = Assert.Single(Directory.GetFiles(folder, "*.txt"));
        var detached = await journal.Save(null, new());
        await journal.Upload(detached.Id, detached.Version, await Input(root, "detached.txt"));
        await journal.LinkCustomerOrderDocument(project.Id, detached.Id);
        await journal.RetryProjectNetworkCopy(project.Id);
        var detachedCopy = Assert.Single(Directory.GetFiles(folder, "*-detached.txt"));
        await journal.UnlinkCustomerOrderDocument(project.Id, detached.Id);
        var own = await journal.UploadProjectAttachment(project.Id, await Input(root, "own.txt"));
        await journal.RetryProjectNetworkCopy(project.Id);
        var ownCopy = Assert.Single(Directory.GetFiles(folder, "*-own.txt"));
        var manual = Directory.CreateDirectory(Path.Combine(root, "manual")).FullName;
        var exported = await journal.CopyProjectAttachment(project.Id, own.Id, own.Revision, manual);
        Assert.True(exported.State == ProjectAttachmentState.Published, exported.CopyError);
        var manualCopy = Path.Combine(manual, exported.CopyName);
        Assert.True(File.Exists(manualCopy));
        var otherCopy = Assert.Single(Directory.GetFiles(await ProjectFolder(journal, other.Id), "*.txt"));

        var confirm = await journal.PrepareCustomerOrderDeletion(project.Id, project.Version);
        await confirm(deleteNetworkCopies);

        Assert.Equal(other.Id, Assert.Single((await journal.SearchCustomerOrders()).Items).Id);
        Assert.Single((await journal.GetDocument(document.Id)).Attachments);
        Assert.Single((await journal.GetDocument(detached.Id)).Attachments);
        Assert.Equal(!deleteNetworkCopies, File.Exists(linkedCopy));
        Assert.Equal(!deleteNetworkCopies, File.Exists(ownCopy));
        Assert.True(File.Exists(detachedCopy));
        Assert.True(File.Exists(otherCopy));
        Assert.True(File.Exists(registered));
        Assert.True(File.Exists(manualCopy));
        Assert.True(File.Exists(Path.Combine(folder, ".documentjournal-project-owner")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Project_deletion_requires_fresh_confirmation_when_materials_change(bool linkedFile)
    {
        var (journal, root, _) = await Open();
        using var lifetime = journal;
        var project = await NewProject(journal, "Проект");
        var document = await journal.Save(null, new());
        await journal.LinkCustomerOrderDocument(project.Id, document.Id);
        var confirm = await journal.PrepareCustomerOrderDeletion(project.Id, project.Version);

        var file = await Input(root, "new.txt");
        if (linkedFile) await journal.Upload(document.Id, document.Version, file);
        else await journal.UploadProjectAttachment(project.Id, file);
        await journal.RetryProjectNetworkCopy(project.Id);
        var copy = Assert.Single(Directory.GetFiles(await ProjectFolder(journal, project.Id), "*.txt"));

        var error = await Assert.ThrowsAsync<ApiError>(() => confirm(true));
        Assert.Contains("подтвердите удаление заново", error.Message);
        Assert.True(File.Exists(copy));
        Assert.Equal(project.Id, Assert.Single((await journal.SearchCustomerOrders()).Items).Id);
    }

    [Fact]
    public async Task Restore_does_not_republish_deleted_project_copy_when_document_is_relinked()
    {
        var (journal, root, _) = await Open();
        using var lifetime = journal;
        var project = await NewProject(journal, "Проект");
        var document = await journal.Save(null, new());
        await journal.Upload(document.Id, document.Version, await Input(root, "first.txt"));
        document = await journal.GetDocument(document.Id);
        await journal.Upload(document.Id, document.Version, await Input(root, "second.txt"));
        var attachments = (await journal.GetDocument(document.Id)).Attachments.OrderBy(a => a.Id).ToArray();
        await journal.LinkCustomerOrderDocument(project.Id, document.Id);
        var folder = await ProjectFolder(journal, project.Id);
        var removed = Assert.Single(Directory.GetFiles(folder, "*-" + attachments[0].FileName));
        var busy = Assert.Single(Directory.GetFiles(folder, "*-" + attachments[1].FileName));
        var confirm = await journal.PrepareCustomerOrderDeletion(project.Id, project.Version);
        using (File.OpenRead(busy)) await Assert.ThrowsAsync<ApiError>(() => confirm(true));
        Assert.False(File.Exists(removed));
        Assert.True(File.Exists(busy));

        var archive = Path.Combine(root, "project-partial-delete.journalbackup");
        var restored = Path.Combine(root, "restore-project-partial-delete");
        await journal.CreateBackup(archive);
        await journal.RestoreBackup(archive, restored);
        var share = Directory.CreateDirectory(Path.Combine(root, "new-share")).FullName;
        using var snapshot = new LocalJournal(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Database"] = "Data Source=" + Path.Combine(restored, "journal.db"),
            ["Storage:Root"] = Path.Combine(restored, "files")
        }).Build());
        await snapshot.OpenLocal();
        Assert.Null((await snapshot.ProjectNetworkStatus(project.Id)).Folder);
        await snapshot.SetRegisteredMailRoot(share);
        await snapshot.UnlinkCustomerOrderDocument(project.Id, document.Id);
        await snapshot.LinkCustomerOrderDocument(project.Id, document.Id);
        var newFolder = await ProjectFolder(snapshot, project.Id);
        Assert.NotEqual(Path.GetFileName(folder), Path.GetFileName(newFolder));
        Assert.EndsWith("-" + attachments[1].FileName, Assert.Single(Directory.GetFiles(newFolder, "*.txt")));
        Assert.False(File.Exists(removed));
    }

    [Fact]
    public async Task Deleting_project_file_keeps_metadata_and_local_bytes_when_network_copy_is_busy()
    {
        var (journal, root, _) = await Open();
        using var lifetime = journal;
        var project = await NewProject(journal, "Проект");
        var original = await Input(root, "own.txt");
        var file = await journal.UploadProjectAttachment(project.Id, original);
        var copy = Assert.Single(Directory.GetFiles(await ProjectFolder(journal, project.Id), "*.txt"));
        using (File.OpenRead(copy))
        {
            await Assert.ThrowsAsync<ApiError>(() => journal.DeleteProjectAttachment(project.Id, file.Id, file.Revision, deleteNetworkCopies: true));
            Assert.Equal(file.Id, Assert.Single(await journal.ProjectAttachments(project.Id)).Id);
            var downloaded = Path.Combine(root, "download.txt");
            await journal.DownloadProjectAttachment(project.Id, file.Id, downloaded);
            Assert.Equal(File.ReadAllBytes(original), File.ReadAllBytes(downloaded));
        }
        await journal.DeleteProjectAttachment(project.Id, file.Id, file.Revision, deleteNetworkCopies: true);
        Assert.Empty(await journal.ProjectAttachments(project.Id));
        Assert.False(File.Exists(copy));
    }

    [Fact]
    public async Task Same_size_corruption_blocks_download_and_both_first_copies_until_the_original_is_restored()
    {
        var (journal, root, share) = await Open();
        using var _ = journal;
        var document = await journal.Save(null, new());
        var original = await Input(root, "original.txt");
        await journal.Upload(document.Id, document.Version, original);
        document = await journal.GetDocument(document.Id);
        var attachment = Assert.Single(document.Attachments);
        var blob = Path.Combine(root, "files", document.Id.ToString("N"), attachment.Id.ToString("N"));
        var damaged = File.ReadAllBytes(blob);
        damaged[0] ^= 1;
        File.WriteAllBytes(blob, damaged);

        var destination = await Input(root, "existing.txt");
        await Assert.ThrowsAsync<IOException>(() => journal.Download(document.Id, attachment.Id, destination));
        Assert.Equal("existing.txt", File.ReadAllText(destination));
        Assert.NotNull(await journal.ConfirmSharedCopy(document.Id, document.Version, await journal.RegisteredMailRoot()));
        var project = await NewProject(journal, "Проект");
        await journal.LinkCustomerOrderDocument(project.Id, document.Id);
        await journal.RetryProjectNetworkCopy(project.Id);
        Assert.Equal(1, (await journal.ProjectNetworkStatus(project.Id)).Pending);
        Assert.Empty(Directory.GetFiles(share, "*.txt", SearchOption.AllDirectories));

        File.Copy(original, blob, overwrite: true);
        Assert.Null(await journal.RetrySharedCopy(document.Id));
        await ProjectFolder(journal, project.Id);
        var copies = Directory.GetFiles(share, "*.txt", SearchOption.AllDirectories);
        Assert.Equal(2, copies.Length);
        Assert.All(copies, path => Assert.Equal(File.ReadAllBytes(original), File.ReadAllBytes(path)));
    }

    private async Task<(LocalJournal Journal, string Root, string Share)> Open()
    {
        var root = Directory.CreateDirectory(Path.Combine(fixture.RunRoot, "delete-" + Guid.NewGuid().ToString("N"))).FullName;
        var share = Directory.CreateDirectory(Path.Combine(root, "share")).FullName;
        var journal = new LocalJournal(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Database"] = "Data Source=" + Path.Combine(root, "journal.db"),
            ["Storage:Root"] = Path.Combine(root, "files")
        }).Build());
        await journal.OpenLocal();
        await journal.SetRegisteredMailRoot(share);
        return (journal, root, share);
    }

    private static async Task<(DocumentDetail, string)> RegisteredDocument(LocalJournal journal, string root, string share)
    {
        var document = await journal.Save(null, new());
        await journal.Upload(document.Id, document.Version, await Input(root, "registered.txt"));
        document = await journal.GetDocument(document.Id);
        Assert.Null(await journal.ConfirmSharedCopy(document.Id, document.Version, await journal.RegisteredMailRoot()));
        document = await journal.GetDocument(document.Id);
        return (document, Assert.Single(Directory.GetFiles(share, "registered.txt", SearchOption.AllDirectories)));
    }

    private static Task<CustomerOrderInfo> NewProject(LocalJournal journal, string name) =>
        journal.SaveCustomerOrder(null, 0, new(name, "", "", ""));

    private static async Task<string> ProjectFolder(LocalJournal journal, Guid project)
    {
        await journal.RetryProjectNetworkCopy(project);
        var status = await journal.ProjectNetworkStatus(project);
        Assert.Equal(0, status.Pending);
        return Assert.IsType<string>(status.Folder);
    }

    private static async Task<string> Input(string root, string name)
    {
        var path = Path.Combine(root, name);
        await File.WriteAllTextAsync(path, name);
        return path;
    }
}
