using Journal.Contracts;
using Journal.Data;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[CollectionDefinition("SQLite", DisableParallelization = true)]
public sealed class SqliteCollection : ICollectionFixture<SqliteFixture>;

public sealed class SqliteFixture : IAsyncLifetime
{
    public Db Source { get; private set; } = null!;
    public DocumentStore Documents { get; private set; } = null!;
    public FileStore Files { get; private set; } = null!;
    public AuditActor Admin { get; } = new(Guid.NewGuid(), "fixture", "Тестовый автор");
    public string ConnectionString { get; private set; } = "";
    public string StorageRoot { get; private set; } = "";
    public string RunRoot { get; private set; } = "";
    public IConfiguration Configuration { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var name = "sqlite_" + Guid.NewGuid().ToString("N");
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Journal.sln"))) root = root.Parent;
        RunRoot = Path.Combine(root?.FullName ?? throw new InvalidOperationException("Project root not found"), ".local", "test-runs", name);
        StorageRoot = Path.Combine(RunRoot, "files");
        Source = new Db("Data Source=journal.db", RunRoot);
        ConnectionString = Source.ConnectionString;
        Documents = new DocumentStore(Source);
        Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Storage:Root"] = StorageRoot, ["Storage:MaxFileBytes"] = "1024" }).Build();
        await Source.Initialize();
        Files = new FileStore(Source, Configuration);
    }

    // Test databases/files are retained for inspection; never delete a configured or pre-existing database.
    public Task DisposeAsync() => Task.CompletedTask;

}
