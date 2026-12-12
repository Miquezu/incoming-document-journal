using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Journal.Data;

internal sealed class BackupHistory(string databasePath, string storageRoot)
{
    internal string PathForHistory()
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(databasePath)));
        // Backup publication already excludes the private attachment tree.
        return Db.LocalPath(Path.Combine(storageRoot, ".documentjournal-state", $"{key}.backup-date"), storageRoot);
    }

    internal DateTimeOffset? Read()
    {
        try { return Read(PathForHistory()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    private static DateTimeOffset? Read(string path)
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > 40) return null;
            using var reader = new StreamReader(input);
            return DateTimeOffset.TryParseExact(reader.ReadToEnd(), "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) && date <= DateTimeOffset.UtcNow ? date.ToUniversalTime() : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal bool TryRecord(DateTimeOffset date)
    {
        try
        {
            var path = PathForHistory();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var gate = new FileStream(Db.LocalPath(path + ".lock", storageRoot), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            if (Read(path) >= date) return true;
            var temporary = path + $".{Guid.NewGuid():N}.part";
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                try
                {
                    output.Write(Encoding.ASCII.GetBytes(date.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
                    output.Flush(flushToDisk: true);
                }
                catch { output.Dispose(); File.Delete(temporary); throw; }
            }
            try { File.Move(temporary, path, overwrite: true); }
            finally { File.Delete(temporary); }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }
}
