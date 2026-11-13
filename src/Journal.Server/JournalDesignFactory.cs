using Microsoft.EntityFrameworkCore.Design;

namespace Journal.Data;

// Schema tooling must never seed users or open the working database.
public sealed class JournalDesignFactory : IDesignTimeDbContextFactory<JournalDbContext>
{
    public JournalDbContext CreateDbContext(string[] args) => new Db("Data Source=.local/schema-design/journal.db", Directory.GetCurrentDirectory()).CreateDbContext();
}
