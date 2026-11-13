using System.Diagnostics;
using System.Reflection;
using Journal.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class FileCleanupTests(SqliteFixture f)
{
    [Theory][InlineData(false)][InlineData(true)]
    public async Task Busy_acknowledgement_or_requeue_during_cancellation_stops_cleanly_and_keeps_the_job(bool blockFile)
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
        using var errors = new BusyObserver(source.DatabasePath, stop.Cancel);
        var cleanup = Task.Run(() => new FileCleanup(files).Run(stop.Token));
        try
        {
            await cleanup.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.True(errors.Observed); // Cancel at the real SQLite error, before the worker's catch filter.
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

    private sealed class BusyObserver : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string database;
        private readonly Action cancel;
        private readonly List<IDisposable> subscriptions = [];
        public bool Observed { get; private set; }
        public BusyObserver(string database, Action cancel)
        {
            this.database = database; this.cancel = cancel;
            subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }
        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "Microsoft.EntityFrameworkCore")
                subscriptions.Add(listener.Subscribe(this, name => name == RelationalEventId.CommandError.Name));
        }
        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is CommandErrorEventData { Exception: SqliteException { SqliteErrorCode: 5 or 6 } } data && data.Connection.DataSource == database)
            {
                Observed = true;
                cancel();
            }
        }
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void Dispose() { foreach (var subscription in subscriptions) subscription.Dispose(); }
    }
}
