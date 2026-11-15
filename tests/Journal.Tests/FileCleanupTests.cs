using System.Reflection;
using Journal.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class FileCleanupTests(SqliteFixture f)
{
    [Theory][InlineData(false)][InlineData(true)]
    public async Task Busy_writer_during_cancellation_stops_cleanly_and_keeps_the_job_and_bytes(bool blockFile)
    {
        var root = Path.Combine(f.RunRoot, "cleanup_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root);
        var storage = Path.Combine(root, "files");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Storage:Root"] = storage }).Build();
        await source.Initialize();
        var files = new FileStore(source, config);
        var key = $"{Guid.NewGuid():N}/{Guid.NewGuid():N}";
        var path = Path.Combine(storage, key.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (blockFile) Directory.CreateDirectory(path); else await File.WriteAllBytesAsync(path, [1]);
        await using var db = source.CreateDbContext();
        db.FileDeletions.Add(new FileDeletion { StorageKey = key }); await db.SaveChangesAsync();
        await using var writer = await db.Database.BeginTransactionAsync();
        using var stop = new CancellationTokenSource();
        var busy = await Assert.ThrowsAsync<SqliteException>(() => Task.Run(() => files.Purge(default)).WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.Contains(busy.SqliteErrorCode, new[] { 5, 6 });
        if (!blockFile) Assert.Equal(new byte[] { 1 }, await File.ReadAllBytesAsync(path));
        var cleanup = Task.Run(() => new FileCleanup(files).Run(stop.Token));
        try
        {
            await Task.Delay(100);
            stop.Cancel(); // BEGIN is provider I/O without EF CommandError; cancellation must still bound shutdown.
            await cleanup.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.True(await db.FileDeletions.AsNoTracking().AnyAsync(d => d.StorageKey == key));
        }
        finally
        {
            stop.Cancel();
            await writer.RollbackAsync();
            await cleanup.WaitAsync(TimeSpan.FromSeconds(8));
        }
        if (blockFile) Directory.Delete(path);
        await files.Purge(default);
        Assert.False(await db.FileDeletions.AsNoTracking().AnyAsync(d => d.StorageKey == key));
        Assert.False(File.Exists(path));
    }

    [Theory][InlineData(false)][InlineData(true)]
    public void Dispose_does_not_propagate_a_faulted_or_cancelled_cleanup_task(bool cancelled)
    {
        var config = new ConfigurationBuilder().AddConfiguration(f.Configuration).AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Database"] = f.ConnectionString }).Build();
        using var journal = new LocalJournal(config);
        var task = cancelled ? Task.FromCanceled(new CancellationToken(true)) : Task.FromException(new SqliteException("database is locked", 5));
        typeof(LocalJournal).GetField("cleanup", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(journal, task);
        Assert.Null(Record.Exception(journal.Dispose));
        Assert.Null(Record.Exception(journal.Dispose));
    }
}
