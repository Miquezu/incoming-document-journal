using System.IO;
using Journal.Data;
using Microsoft.Extensions.Configuration;

namespace Journal.Client.Tests;

internal sealed class ClientDatabase : IDisposable
{
    public Db Source { get; }
    public LocalJournal Journal { get; }
    public IConfiguration Configuration { get; }

    public ClientDatabase()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Journal.sln"))) root = root.Parent;
        var run = Path.Combine(root?.FullName ?? throw new InvalidOperationException("Project root not found"), ".local", "test-runs", "client_" + Guid.NewGuid().ToString("N"));
        Source = new Db("Data Source=journal.db", run);
        Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Database"] = Source.ConnectionString, ["Storage:Root"] = Path.Combine(run, "files") }).Build();
        Journal = new LocalJournal(Configuration);
        Journal.OpenLocal().GetAwaiter().GetResult();
    }

    public void Dispose() => Journal.Dispose();
}
