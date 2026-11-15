using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Journal.Data;

public sealed record BackupResult(string Location, DateTimeOffset CreatedAtUtc, DateTimeOffset VerifiedAtUtc, int AttachmentCount);

internal sealed record BackupEntry(string Path, long Length, string Sha256);
internal sealed record BackupManifest(int FormatVersion, DateTimeOffset CreatedAtUtc, List<BackupEntry> Files);

internal sealed class BackupStore(Db source, FileStore files, string storageRoot)
{
    private const int MaxManifestBytes = 16 * 1024 * 1024, MaxAttachments = 100_000;
    private const long GiB = 1024L * 1024 * 1024, MaxTotalBytes = 1024 * GiB;
    private static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    internal BackupResult Create(string destination, CancellationToken ct)
    {
        using var target = new SaveDestination(destination, source.DatabasePath, storageRoot);
        using (var existing = target.OpenRead())
            if (existing is not null) throw new IOException("Архив уже существует. Выберите новое имя: резервные копии не перезаписываются.");
        var workPath = Path.Combine(Path.GetDirectoryName(target.Path)!, ".documentjournal-backup-" + Guid.NewGuid().ToString("N"));
        using var work = new SaveDestination(workPath, source.DatabasePath, storageRoot, canonical: true, directoryTarget: true);
        work.CreateNewDirectory();
        var snapshot = Path.Combine(work.Path, "journal.db");
        try
        {
            // Deny replacing the live DB; the separate writer connection also serializes uploads and cleanup.
            using var databaseLease = new FileStream(source.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var blocker = Connection(source.DatabasePath, SqliteOpenMode.ReadWrite);
            blocker.Open();
            using var freeze = blocker.BeginTransaction(deferred: false);
            var created = DateTimeOffset.UtcNow;
            using (new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            using (var input = Connection(source.DatabasePath, SqliteOpenMode.ReadOnly))
            using (var output = Connection(snapshot, SqliteOpenMode.ReadWrite))
            {
                input.Open(); output.Open();
                // Never back up from the connection holding the write transaction (SQLITE_LOCKED).
                input.BackupDatabase(output);
                Execute(output, "PRAGMA journal_mode=DELETE;"); // A standalone DB, not a raw copy missing its WAL.
            }
            var attachments = ValidateDatabase(snapshot, ct);
            var entries = new List<BackupEntry>();
            using var archive = target.CreateTemporary(readWrite: true);
            var committed = false;
            try
            {
                using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using (var input = new FileStream(snapshot, FileMode.Open, FileAccess.Read, FileShare.Read))
                        entries.Add(Add(zip, "journal.db", input, input.Length, ct));
                    foreach (var attachment in attachments)
                    {
                        ct.ThrowIfCancellationRequested();
                        using var safe = new SaveDestination(files.Resolve(attachment.Key), source.DatabasePath, storageRoot, readOnly: true);
                        using var input = safe.OpenRead() ?? throw new InvalidDataException($"Отсутствует локальное вложение: {attachment.Key}. Копия не создана.");
                        if (input.Length != attachment.Size) throw new InvalidDataException($"Размер вложения не совпадает с БД: {attachment.Key}.");
                        entries.Add(Add(zip, "files/" + attachment.Key, input, attachment.Size, ct));
                    }
                    var manifest = new BackupManifest(1, created, entries);
                    ValidateManifest(manifest);
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
                    if (bytes.Length > MaxManifestBytes) throw new InvalidDataException("Слишком большой манифест резервной копии.");
                    using var stream = zip.CreateEntry("manifest.json").Open();
                    stream.Write(bytes);
                }
                // Release live writers before rereading the finished archive; all snapshot bytes are now independent.
                freeze.Rollback();
                archive.Flush(flushToDisk: true);
                archive.Position = 0;
                using (var bounded = new BackupReadStream(archive, ct))
                using (var verify = new ZipArchive(bounded, ZipArchiveMode.Read, leaveOpen: true))
                {
                    var manifest = ReadManifest(verify, bounded, ct);
                    foreach (var entry in manifest.Files) VerifyEntry(verify, entry, null, ct);
                }
                ct.ThrowIfCancellationRequested();
                target.Validate();
                target.Commit(archive.SafeFileHandle, replaceIfExists: false);
                committed = true;
                return new(destination, created, DateTimeOffset.UtcNow, attachments.Count);
            }
            finally { if (!committed) SaveDestination.Discard(archive.SafeFileHandle); }
        }
        finally
        {
            // Only our newly created SQLite scratch files; never recurse or remove unknown contents.
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                try { File.Delete(snapshot + suffix); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceWarning("Backup scratch remains: {0}", ex.Message); }
            work.Dispose();
            try { Directory.Delete(work.Path, recursive: false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceWarning("Backup scratch directory remains: {0}", ex.Message); }
        }
    }

    internal BackupResult Restore(string archivePath, string destination, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        ct = deadline.Token;
        using var safe = new SaveDestination(archivePath, source.DatabasePath, storageRoot);
        using var input = safe.OpenRead() ?? throw new FileNotFoundException("Архив не найден.", archivePath);
        using var bounded = new BackupReadStream(input, ct);
        using var zip = new ZipArchive(bounded, ZipArchiveMode.Read);
        var manifest = ReadManifest(zip, bounded, ct); // Reject paths/duplicates/unknown entries before creating any output.
        var localDestination = Db.LocalPath(destination, Environment.CurrentDirectory);
        if (manifest.Files.Sum(e => e.Length) + 4096 > new DriveInfo(Path.GetPathRoot(localDestination)!).AvailableFreeSpace)
            throw new IOException("Недостаточно свободного места для изолированного восстановления.");
        using var target = new SaveDestination(destination, source.DatabasePath, storageRoot, directoryTarget: true);
        target.CreateNewDirectory(); // Even a pre-existing empty directory is refused, never merged.
        try
        {
            var database = Path.Combine(target.Path, "journal.db");
            using (var output = new FileStream(database, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                VerifyEntry(zip, manifest.Files.Single(e => e.Path == "journal.db"), output, ct);
                output.Flush(flushToDisk: true);
            }
            var attachments = ValidateDatabase(database, ct);
            var expected = attachments.ToDictionary(a => "files/" + a.Key, a => a.Size, StringComparer.Ordinal);
            if (manifest.Files.Count != expected.Count + 1 || manifest.Files.Where(e => e.Path != "journal.db")
                .Any(e => !expected.TryGetValue(e.Path, out var size) || size != e.Length))
                throw new InvalidDataException("Состав вложений архива не совпадает с SQLite. Восстановление отклонено.");
            using var storage = new SaveDestination(Path.Combine(target.Path, "files"), source.DatabasePath, storageRoot, canonical: true, directoryTarget: true);
            storage.CreateNewDirectory();
            foreach (var group in manifest.Files.Where(e => e.Path.StartsWith("files/", StringComparison.Ordinal)).GroupBy(e => e.Path.Split('/')[1], StringComparer.OrdinalIgnoreCase))
            {
                using var folder = new SaveDestination(Path.Combine(storage.Path, group.Key), source.DatabasePath, storageRoot, canonical: true, directoryTarget: true);
                folder.CreateNewDirectory();
                foreach (var entry in group)
                {
                    using var output = new FileStream(Path.Combine(folder.Path, entry.Path.Split('/')[2]), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    VerifyEntry(zip, entry, output, ct);
                    output.Flush(flushToDisk: true);
                }
            }
            ct.ThrowIfCancellationRequested();
            var verified = DateTimeOffset.UtcNow;
            using (var marker = new SaveDestination(Path.Combine(target.Path, "RESTORE-VERIFIED.txt"), source.DatabasePath, storageRoot, canonical: true))
            using (var output = marker.CreateTemporary())
            {
                var published = false;
                try
                {
                    var text = $"Изолированное восстановление проверено: {verified:O}\nСнимок: {manifest.CreatedAtUtc:O}\nВложений: {attachments.Count}\n" +
                        "Рабочие данные и конфигурация приложения не изменялись. Эта папка не подключена к приложению.\n" +
                        "Внешние общие папки не копировались и не проверялись; их исторические пути/планы остались в SQLite.\n" +
                        "Не запускайте восстановленную БД параллельно с рабочей. Переход и общие папки требуют отдельного решения администратора.\n";
                    output.Write(Encoding.UTF8.GetBytes(text)); output.Flush(flushToDisk: true);
                    marker.Validate(); marker.Commit(output.SafeFileHandle, replaceIfExists: false);
                    published = true;
                }
                finally { if (!published) SaveDestination.Discard(output.SafeFileHandle); }
            }
            return new(destination, manifest.CreatedAtUtc, verified, attachments.Count);
        }
        catch (Exception ex)
        {
            // Retain incomplete output for inspection; deleting or replacing user data is never a recovery step.
            throw new InvalidDataException($"Восстановление НЕ завершено. Новая папка «{destination}» может содержать неполные данные; не используйте её. " +
                "Она не удалялась. Рабочие данные и архив не изменялись.\n" + ex.Message, ex);
        }
    }

    private List<(string Key, long Size)> ValidateDatabase(string path, CancellationToken ct)
    {
        using (var header = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Span<byte> bytes = stackalloc byte[100];
            header.ReadExactly(bytes);
            if (!bytes[..16].SequenceEqual("SQLite format 3\0"u8) || bytes[18] != 1 || bytes[19] != 1)
                throw new InvalidDataException("Нужна самостоятельная SQLite без зависимости от WAL.");
        }
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 1 }.ToString());
        connection.Open();
        using var guard = new BackupDatabaseGuard(connection, ct);
        UnicodeSqliteInterceptor.Configure(connection);
        guard.RequireSchema(); // Check object types and trusted definitions before reading ANY application table, including migration history.
        using var model = source.CreateDbContext();
        guard.RequireValues(model.Model);
        var expectedMigrations = model.Database.GetMigrations().ToList();
        var migrations = Strings(connection, $"SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId LIMIT {expectedMigrations.Count + 1};");
        if (!migrations.SequenceEqual(expectedMigrations))
            throw new InvalidDataException("Версия схемы копии не совпадает с приложением. Автоматическое обновление/сброс не выполнялись.");
        if (!Strings(connection, "PRAGMA integrity_check;").SequenceEqual(["ok"]) ||
            Strings(connection, "SELECT 1 FROM pragma_foreign_key_check LIMIT 1;").Count != 0 ||
            Strings(connection, "SELECT Id FROM __EFMigrationsLock LIMIT 1;").Count != 0)
            throw new InvalidDataException("SQLite повреждена, содержит нарушенные ссылки или незавершённую блокировку миграций.");
        guard.RequireInvariants();
        var attachments = new List<(string Key, long Size)>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT storage_key, size, document_id, id, file_name FROM attachments;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                guard.CheckBudget();
                var key = FileStore.ValidateKey(reader.GetString(0));
                var size = reader.GetInt64(1);
                if (size < 0 || size > 10 * GiB || !keys.Add(key) || Guid.ParseExact(key[..32], "N") != reader.GetGuid(2) ||
                    Guid.ParseExact(key[33..], "N") != reader.GetGuid(3))
                    throw new InvalidDataException("Повреждены ссылки/размеры локальных вложений.");
                FileStore.ValidateName(reader.GetString(4));
                attachments.Add((key, size));
                if (attachments.Count > MaxAttachments) throw new InvalidDataException("В копии поддерживается не более 100000 вложений.");
            }
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT storage_key FROM file_deletions LIMIT {MaxAttachments + 1};";
            using var reader = command.ExecuteReader();
            var count = 0;
            while (reader.Read())
            {
                guard.CheckBudget();
                if (++count > MaxAttachments) throw new InvalidDataException("Слишком большая очередь удаления в копии.");
                if (keys.Contains(FileStore.ValidateKey(reader.GetString(0)))) throw new InvalidDataException("Очередь удаления пересекается с действующими вложениями.");
            }
        }
        guard.CheckBudget();
        return attachments;
    }

    private static BackupManifest ReadManifest(ZipArchive zip, BackupReadStream bounded, CancellationToken ct)
    {
        // .NET 10 parses central headers incrementally, not from an attacker-sized allocation. Keep the allocation regression on runtime upgrades.
        var entries = zip.Entries;
        bounded.MetadataComplete();
        if (entries.Count > MaxAttachments + 2) throw new InvalidDataException("Слишком много файлов в архиве.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (!names.Add(entry.FullName) || unixType is not (0 or 0x8000) ||
                (entry.ExternalAttributes & (int)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("В архиве повторяющиеся имена, ссылки или специальные файлы.");
        }
        var metadata = zip.GetEntry("manifest.json") ?? throw new InvalidDataException("В архиве нет manifest.json.");
        if (metadata.Length is < 1 or > MaxManifestBytes) throw new InvalidDataException("Недопустимый размер манифеста.");
        using var bytes = new MemoryStream();
        using (var stream = metadata.Open()) CopyAndHash(stream, bytes, metadata.Length, ct);
        bytes.Position = 0;
        var manifest = JsonSerializer.Deserialize<BackupManifest>(bytes, Json) ?? throw new InvalidDataException("Пустой манифест.");
        ValidateManifest(manifest);
        if (entries.Count != manifest.Files.Count + 1 ||
            manifest.Files.Any(e => zip.GetEntry(e.Path) is not { } entry || entry.Length != e.Length))
            throw new InvalidDataException("Архив неполон или содержит лишние файлы.");
        return manifest;
    }

    private static void ValidateManifest(BackupManifest manifest)
    {
        if (manifest.FormatVersion != 1 || manifest.CreatedAtUtc == default || manifest.Files is null ||
            manifest.Files.Count is < 1 or > MaxAttachments + 1)
            throw new InvalidDataException("Неподдерживаемый формат резервной копии.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in manifest.Files)
        {
            if (entry is null || string.IsNullOrEmpty(entry.Path) || !names.Add(entry.Path) || entry.Length < 0 ||
                entry.Length > (entry.Path == "journal.db" ? 64 : 10) * GiB ||
                entry.Sha256 is null || entry.Sha256.Length != 64 || entry.Sha256.Any(c => !Uri.IsHexDigit(c)))
                throw new InvalidDataException("Недопустимые имена, размеры или SHA-256 в манифесте.");
            if (entry.Path != "journal.db")
            {
                if (!entry.Path.StartsWith("files/", StringComparison.Ordinal)) throw new InvalidDataException("Недопустимый путь в архиве.");
                FileStore.ValidateKey(entry.Path[6..]);
            }
            total += entry.Length;
            if (total > MaxTotalBytes) throw new InvalidDataException("Копия превышает поддерживаемый объём 1 ТиБ.");
        }
        if (!names.Contains("journal.db") || !manifest.Files.Any(e => e.Path == "journal.db"))
            throw new InvalidDataException("В копии нет SQLite.");
    }

    private static BackupEntry Add(ZipArchive zip, string name, Stream input, long length, CancellationToken ct)
    {
        using var output = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
        return new(name, length, CopyAndHash(input, output, length, ct));
    }

    private static void VerifyEntry(ZipArchive zip, BackupEntry entry, Stream? output, CancellationToken ct)
    {
        using var input = zip.GetEntry(entry.Path)!.Open();
        if (!CopyAndHash(input, output, entry.Length, ct).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"SHA-256 не совпадает: {entry.Path}.");
    }

    private static string CopyAndHash(Stream input, Stream? output, long length, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = input.Read(buffer)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            if (read > length - total) throw new InvalidDataException("Распакованные данные превышают заявленный размер.");
            total += read;
            hash.AppendData(buffer, 0, read);
            output?.Write(buffer, 0, read);
        }
        if (total != length) throw new InvalidDataException("Данные оборваны: размер не совпадает.");
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static SqliteConnection Connection(string path, SqliteOpenMode mode) => new(new SqliteConnectionStringBuilder
    { DataSource = path, Mode = mode, Cache = SqliteCacheMode.Private, Pooling = false, ForeignKeys = true, DefaultTimeout = 30 }.ToString());

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery();
    }

    private static List<string> Strings(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand(); command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read()) values.Add(reader.GetValue(0).ToString()!);
        return values;
    }
}
