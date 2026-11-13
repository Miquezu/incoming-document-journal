using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Journal.Data;

public sealed class ApiError(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed class Db : IDbContextFactory<JournalDbContext>
{
    public static string WorkingRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DocumentJournal", "data");
    public string DatabasePath { get; }
    public string ConnectionString { get; }
    private readonly DbContextOptions<JournalDbContext> options;

    public Db(string connectionString, string? baseDirectory = null)
    {
        var connection = Parse(connectionString, baseDirectory ?? AppContext.BaseDirectory);
        DatabasePath = connection.DataSource;
        ConnectionString = connection.ToString();
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        options = new DbContextOptionsBuilder<JournalDbContext>().UseSqlite(ConnectionString)
            .AddInterceptors(new UnicodeSqliteInterceptor()).Options;
    }

    public static SqliteConnectionStringBuilder Parse(string connectionString, string baseDirectory)
    {
        SqliteConnectionStringBuilder connection;
        try { connection = new SqliteConnectionStringBuilder(connectionString); }
        catch (ArgumentException ex) { throw new InvalidOperationException("Use a SQLite Data Source connection string for a persistent local file.", ex); }
        if (connection.Mode != SqliteOpenMode.ReadWriteCreate || connection.Cache == SqliteCacheMode.Shared ||
            string.IsNullOrWhiteSpace(connection.DataSource) || connection.DataSource == ":memory:" ||
            connection.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("SQLite requires a persistent local file, ReadWriteCreate mode and private cache.");
        connection.DataSource = LocalPath(connection.DataSource, baseDirectory);
        connection.ForeignKeys = true;
        connection.Cache = SqliteCacheMode.Private;
        connection.Pooling = false;
        connection.DefaultTimeout = 30;
        return connection;
    }

    public static string LocalPath(string path, string baseDirectory)
    {
        var fullPath = Path.GetFullPath(path, baseDirectory);
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(fullPath)!).DriveType == DriveType.Network)
            throw new InvalidOperationException("SQLite and attachments must be on a local disk, never a network share or mapped network drive.");
        FileSystemInfo? entry = File.Exists(fullPath) ? new FileInfo(fullPath) : new DirectoryInfo(fullPath);
        while (entry is not null)
        {
            if (entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Database/storage paths must not contain symbolic links or reparse points.");
            entry = entry is FileInfo file ? file.Directory : ((DirectoryInfo)entry).Parent;
        }
        return fullPath;
    }

    public JournalDbContext CreateDbContext() => new(options);
    public Task<JournalDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());

    public async Task Initialize()
    {
        await using var db = CreateDbContext();
        if ((await db.Database.GetAppliedMigrationsAsync()).Except(db.Database.GetMigrations()).Any())
            throw new InvalidOperationException("Unsupported database schema version. Use the matching application version; no data was reset.");
        await db.Database.MigrateAsync();
    }
}

internal sealed class UnicodeSqliteInterceptor : DbConnectionInterceptor
{
    private static void Configure(DbConnection connection)
    {
        var sqlite = (SqliteConnection)connection;
        // SQLite's built-in lower/NOCASE handle ASCII only; every EF connection needs Unicode semantics.
        sqlite.CreateFunction<string?, string?>("lower", value => value?.ToLowerInvariant(), isDeterministic: true);
        sqlite.CreateCollation("UNICODE_NOCASE", (left, right) => string.Compare(left, right, StringComparison.OrdinalIgnoreCase));
        sqlite.CreateFunction("registration_correction_allowed", () => false);
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => Configure(connection);
    public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Configure(connection);
        return Task.CompletedTask;
    }
}
