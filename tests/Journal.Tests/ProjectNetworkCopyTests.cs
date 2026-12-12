using Journal.Contracts;
using Journal.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class ProjectNetworkCopyTests(SqliteFixture fixture)
{
    [Fact] public Task Project_copies_are_append_only_and_retry_survives_reopen() => Scenario(fixture.RunRoot);

    [RegisteredMailTests.SmbFact] public Task Project_copies_on_real_smb() =>
        Scenario(Environment.GetEnvironmentVariable("JOURNAL_TEST_SMB_ROOT")!);

    [Fact] public async Task Upload_committed_during_another_project_pass_keeps_its_automatic_attempt()
    {
        var root = Directory.CreateDirectory(Path.Combine(fixture.RunRoot, "project-concurrent-" + Guid.NewGuid().ToString("N"))).FullName;
        var source = new Db("Data Source=" + Path.Combine(root, "journal.db"));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Database"] = source.ConnectionString,
            ["Storage:Root"] = Path.Combine(root, "files")
        }).Build();
        using var journal = new LocalJournal(config);
        await journal.OpenLocal();
        await journal.SetRegisteredMailRoot(root + "-share");
        Directory.CreateDirectory(root + "-share");
        var project = await journal.SaveCustomerOrder(null, 0, new("Одновременные файлы", "", "", ""));
        var input = Path.Combine(root, "source.txt"); await File.WriteAllTextAsync(input, "содержимое");
        var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = SharedFolderOperation.Run(source, project.Id, async () =>
        {
            locked.SetResult();
            await release.Task;
            return true;
        }, wait: true, project: true);
        Task upload = Task.CompletedTask;
        try
        {
            await locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            upload = journal.UploadProjectAttachment(project.Id, input);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var interval = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
            while ((await journal.ProjectNetworkStatus(project.Id)).Pending == 0)
                await interval.WaitForNextTickAsync(timeout.Token);
            await upload.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, (await journal.ProjectNetworkStatus(project.Id)).Pending);
            var row = Assert.Single(await journal.ReadNetworkQueue());
            Assert.True(row.IsProject && row.CanRetry);
            Assert.Equal(project.Id, row.Id);
            var warning = await journal.RetryNetworkQueue(row).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("Другая операция", warning);
            Assert.Equal(1, (await journal.ProjectNetworkStatus(project.Id)).Pending);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(first, upload).WaitAsync(TimeSpan.FromSeconds(20));
        }
        using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
        ProjectNetworkCopyInfo status;
        while ((status = await journal.ProjectNetworkStatus(project.Id)).Pending != 0)
            await tick.WaitForNextTickAsync(completion.Token);
        Assert.Equal(0, status.Pending);
        Assert.Equal("содержимое", Assert.Single(Contents(status.Folder!)));
    }

    [Fact] public async Task Unlink_winning_the_source_lock_prevents_writing_even_a_staging_file()
    {
        var root = Directory.CreateDirectory(Path.Combine(fixture.RunRoot, "project-unlink-" + Guid.NewGuid().ToString("N"))).FullName;
        var source = new Db("Data Source=" + Path.Combine(root, "journal.db"));
        using var journal = Open(source, root);
        await journal.OpenLocal();
        var parent = Path.Combine(root, "share");
        await journal.SetRegisteredMailRoot(parent);
        var project = await journal.SaveCustomerOrder(null, 0, new("Отвязка", "", "", ""));
        var document = await journal.Save(null, new());
        var input = Path.Combine(root, "input.txt"); await File.WriteAllTextAsync(input, "вложение");
        await journal.Upload(document.Id, document.Version, input);
        await journal.LinkCustomerOrderDocument(project.Id, document.Id);
        Directory.CreateDirectory(parent);

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unlink = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remove = SharedFolderOperation.Run(source, document.Id, async () =>
        {
            held.SetResult();
            await unlink.Task;
            await new CustomerOrderStore(source).Unlink(project.Id, document.Id);
        });
        Task copy = Task.CompletedTask;
        try
        {
            await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
            copy = journal.RetryProjectNetworkCopy(project.Id);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var interval = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
            await using var db = source.CreateDbContext();
            while (!await db.Set<ProjectNetworkFile>().AnyAsync(f => f.Hash != null, timeout.Token))
                await interval.WaitForNextTickAsync(timeout.Token);
            var folder = (await journal.ProjectNetworkStatus(project.Id)).Folder!;
            Assert.Equal(".documentjournal-project-owner", Path.GetFileName(Assert.Single(Directory.EnumerateFileSystemEntries(folder))));
        }
        finally
        {
            unlink.TrySetResult();
            await Task.WhenAll(remove, copy).WaitAsync(TimeSpan.FromSeconds(20));
        }
        var status = await journal.ProjectNetworkStatus(project.Id);
        Assert.Equal(0, status.Pending);
        Assert.Empty(Contents(status.Folder!));
    }

    private static LocalJournal Open(Db source, string root) => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:Database"] = source.ConnectionString,
        ["Storage:Root"] = Path.Combine(root, "files")
    }).Build());

    private async Task Scenario(string share)
    {
        var root = Directory.CreateDirectory(Path.Combine(fixture.RunRoot, "project-copy-" + Guid.NewGuid().ToString("N"))).FullName;
        var parent = Path.Combine(share, "journal-project-copy-" + Guid.NewGuid().ToString("N"));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Database"] = "Data Source=" + Path.Combine(root, "journal.db"),
            ["Storage:Root"] = Path.Combine(root, "files")
        }).Build();
        var before = Path.Combine(root, "before.txt"); await File.WriteAllTextAsync(before, "старое");
        var direct = Path.Combine(root, "direct.txt"); await File.WriteAllTextAsync(direct, "проект");
        var later = Path.Combine(root, "later.txt"); await File.WriteAllTextAsync(later, "письмо");
        var rejected = Path.Combine(root, "rejected.txt"); await File.WriteAllTextAsync(rejected, "не отправлять");
        Guid projectId, documentId, directId;
        string folder;
        using (var journal = new LocalJournal(config))
        {
            await journal.OpenLocal();
            var project = await journal.SaveCustomerOrder(null, 0, new("Проект А / тест", "", "", ""));
            projectId = project.Id;
            var document = await journal.Save(null, new());
            documentId = document.Id;
            Assert.Null(await journal.Upload(document.Id, document.Version, before));
            await journal.UploadProjectAttachment(project.Id, before); // Not enrolled before a root is configured.
            await journal.SetRegisteredMailRoot(parent + "-wrong");
            var file = await journal.UploadProjectAttachment(project.Id, direct);
            directId = file.Id;
            Assert.False(await journal.RevealProjectNetworkFile(project.Id, directId, AcceptPath));
            await journal.LinkCustomerOrderDocument(project.Id, document.Id);
            await journal.LinkCustomerOrderDocument(project.Id, document.Id);
            document = await journal.GetDocument(document.Id);
            Assert.Null(await journal.Upload(document.Id, document.Version, later));
            Assert.False(Directory.Exists(parent + "-wrong"));
            var status = await journal.ProjectNetworkStatus(project.Id);
            Assert.Equal(3, status.Pending);
            Assert.NotNull(status.Error);
            var warning = await journal.RetryNetworkQueue(Assert.Single(await journal.ReadNetworkQueue(), row => row.IsProject));
            Assert.NotNull(warning);
            Assert.Equal((await journal.ProjectNetworkStatus(project.Id)).Error, warning);
            folder = status.Folder!;
            Assert.StartsWith(Path.Combine(parent + "-wrong", "Проекты", "Проект А _ тест"), folder, StringComparison.Ordinal);
            await journal.SaveCustomerOrder(project.Id, project.Version, new("Новое имя", "", "", ""));
            Assert.Equal(folder, (await journal.ProjectNetworkStatus(project.Id)).Folder);
        }

        using var restarted = new LocalJournal(config);
        await restarted.OpenLocal();
        await restarted.SetRegisteredMailRoot(parent);
        await restarted.RetryProjectNetworkCopy(projectId);
        Assert.False(Directory.Exists(parent));
        var corrected = (await restarted.ProjectNetworkStatus(projectId)).Folder!;
        Assert.Equal(Path.Combine(parent, "Проекты", Path.GetFileName(folder)), corrected);
        folder = corrected;
        Directory.CreateDirectory(folder); // Interruption after creation, before any ownership marker has been published.
        var foreign = Path.Combine(folder, "foreign.txt");
        await File.WriteAllTextAsync(foreign, "чужой");
        await restarted.RetryProjectNetworkCopy(projectId);
        Assert.Equal(foreign, Assert.Single(Directory.EnumerateFileSystemEntries(folder)));
        Assert.Equal("чужой", await File.ReadAllTextAsync(foreign));
        var completed = await restarted.ProjectNetworkStatus(projectId);
        Assert.NotEqual(folder, completed.Folder);
        folder = completed.Folder!;
        Assert.Equal(0, completed.Pending);
        Assert.Null(completed.Error);
        Assert.Equal(new[] { "письмо", "проект", "старое" }, Contents(folder));

        var publication = Directory.GetFiles(folder, "*-direct.txt").Single();
        Assert.True(await restarted.RevealProjectNetworkFile(projectId, directId, path =>
        {
            Assert.Equal(publication, path);
            return Task.FromResult(true);
        }));
        await File.WriteAllTextAsync(publication, "другое");
        Assert.False(await restarted.RevealProjectNetworkFile(projectId, directId, AcceptPath));
        await using (var db = new Db(config.GetConnectionString("Database")!).CreateDbContext())
            await db.Set<ProjectNetworkFile>().Where(f => f.FileId == directId)
                .ExecuteUpdateAsync(f => f.SetProperty(x => x.Copied, false)); // Simulate a lost SQLite acknowledgement.
        await File.WriteAllTextAsync(publication, "подмена");
        Assert.False(await restarted.RevealProjectNetworkFile(projectId, directId, AcceptPath));
        await restarted.RetryProjectNetworkCopy(projectId);
        Assert.Equal(1, (await restarted.ProjectNetworkStatus(projectId)).Pending);
        Assert.Equal("подмена", await File.ReadAllTextAsync(publication));
        await File.WriteAllTextAsync(publication, "проект");
        await restarted.RetryProjectNetworkCopy(projectId);
        Assert.Equal(0, (await restarted.ProjectNetworkStatus(projectId)).Pending);
        Assert.Equal(3, Contents(folder).Length);

        var second = await restarted.SaveCustomerOrder(null, 0, new("Проект А / тест", "", "", ""));
        Assert.False(await restarted.RevealProjectNetworkFile(second.Id, directId, AcceptPath));
        await restarted.LinkCustomerOrderDocument(second.Id, documentId);
        var secondFolder = (await restarted.ProjectNetworkStatus(second.Id)).Folder!;
        Assert.NotEqual(folder, secondFolder);
        var document2 = await restarted.GetDocument(documentId);
        await restarted.Upload(documentId, document2.Version, rejected);
        Assert.Equal(new[] { "не отправлять", "письмо", "проект", "старое" }, Contents(folder));
        Assert.Equal(new[] { "не отправлять", "письмо", "старое" }, Contents(secondFolder));
        await restarted.UnlinkCustomerOrderDocument(projectId, documentId);
        var own = (await restarted.ProjectAttachments(projectId)).Single(f => f.Id == directId);
        await restarted.DeleteProjectAttachment(projectId, own.Id, own.Revision);
        Assert.DoesNotContain(await restarted.ProjectAttachments(projectId), f => f.Id == own.Id);
        Assert.False(await restarted.RevealProjectNetworkFile(projectId, directId, AcceptPath));
        Assert.Equal(4, Contents(folder).Length);
        Assert.Equal("проект", await File.ReadAllTextAsync(publication));
        await restarted.LinkCustomerOrderDocument(projectId, documentId);
        Assert.Equal(4, Contents(folder).Length);

        var archive = Path.Combine(root, "project.journalbackup");
        await restarted.CreateBackup(archive);
        var restored = Path.Combine(root, "restore");
        await restarted.RestoreBackup(archive, restored);
        await using var snapshot = new Db("Data Source=" + Path.Combine(restored, "journal.db")).CreateDbContext();
        Assert.Empty(await snapshot.Set<ProjectNetworkFolder>().ToListAsync());
        Assert.Empty(await snapshot.Set<ProjectNetworkFile>().ToListAsync());
    }

    private static string[] Contents(string folder) => Directory.GetFiles(folder, "*.txt")
        .Select(File.ReadAllText).Order(StringComparer.Ordinal).ToArray();

    private static Task<bool> AcceptPath(string _) => Task.FromResult(true);
}
