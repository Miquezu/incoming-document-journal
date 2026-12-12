using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Journal.Contracts;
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

    internal BackupResult Create(string destination, CancellationToken ct, bool temporaryInMemory = false)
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
            var attachments = ValidateDatabase(snapshot, ct, temporaryInMemory);
            var entries = new List<BackupEntry>();
            using var archive = target.CreateTemporary(readWrite: true);
            var archiveHandle = archive.SafeFileHandle;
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
                        using var safe = new SaveDestination(files.Resolve(attachment.Key), source.DatabasePath, storageRoot, readOnly: true,
                            privateStorage: attachment.LocalIdentity is not null);
                        using var input = (attachment.LocalIdentity is null ? safe.OpenRead() : safe.OpenProjectCopy(exclusive: false))
                            ?? throw new InvalidDataException($"Отсутствует локальное вложение: {attachment.Key}. Копия не создана.");
                        if (input.Length != attachment.Size) throw new InvalidDataException($"Размер вложения не совпадает с БД: {attachment.Key}.");
                        if (attachment.LocalIdentity is { } identity && !ProjectShare.MatchesIdentity(input.SafeFileHandle, identity))
                            throw new InvalidDataException($"Идентификатор вложения проекта не совпадает с БД: {attachment.Key}.");
                        var entry = Add(zip, "files/" + attachment.Key, input, attachment.Size, ct);
                        if (attachment.Hash is not null && entry.Sha256 != attachment.Hash)
                            throw new InvalidDataException($"SHA-256 вложения не совпадает с БД: {attachment.Key}.");
                        entries.Add(entry);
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
                target.Commit(archiveHandle, replaceIfExists: false);
                committed = true;
                return new(destination, created, DateTimeOffset.UtcNow, attachments.Count);
            }
            finally { if (!committed) SaveDestination.DiscardStage(archiveHandle); }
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
        SaveDestination.RejectRestoreStage(localDestination);
        if (manifest.Files.Sum(e => e.Length) + 4096 > new DriveInfo(Path.GetPathRoot(localDestination)!).AvailableFreeSpace)
            throw new IOException("Недостаточно свободного места для изолированного восстановления.");
        using var target = new SaveDestination(destination, source.DatabasePath, storageRoot, directoryTarget: true);
        if (File.Exists(target.Path) || Directory.Exists(target.Path))
            throw new IOException("Нужна новая, ещё не существующая папка. Существующие папки не используются и не изменяются.");
        var stageName = SaveDestination.RestoreStagePrefix + Guid.NewGuid().ToString("N");
        using var stage = new SaveDestination(Path.Combine(Path.GetDirectoryName(target.Path)!, stageName),
            source.DatabasePath, storageRoot, canonical: true, directoryTarget: true);
        using var lease = stage.CreateRestoreStage();
        try
        {
            var result = ExtractRestore(zip, manifest, stage.Path, destination, ct);
            ct.ThrowIfCancellationRequested();
            target.Commit(lease, replaceIfExists: false);
            return result;
        }
        catch (Exception ex)
        {
            // Retain incomplete output for inspection; deleting or replacing user data is never a recovery step.
            throw new InvalidDataException($"Восстановление НЕ завершено. Назначение не заменено. Служебная папка «{stageName}» оставлена для разбора и не открывается в журнале. " +
                "Рабочие данные и архив не изменялись.\n" + ex.Message, ex);
        }
    }

    private BackupResult ExtractRestore(ZipArchive zip, BackupManifest manifest, string stage, string destination, CancellationToken ct)
    {
        var database = Path.Combine(stage, "journal.db");
        using var safeDatabase = new SaveDestination(database, source.DatabasePath, storageRoot, canonical: true, restoreStage: stage);
        using var rawDatabase = new FileStream(database, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        VerifyEntry(zip, manifest.Files.Single(e => e.Path == "journal.db"), rawDatabase, ct);
        rawDatabase.Flush(flushToDisk: true);
        using var databaseLease = safeDatabase.OpenRead(shareWrite: true) ?? throw new InvalidDataException("Не удалось закрепить восстановленную SQLite.");
        rawDatabase.Dispose();
        var attachments = ValidateDatabase(database, ct);
        var expected = attachments.ToDictionary(a => "files/" + a.Key, StringComparer.Ordinal);
        if (manifest.Files.Count != expected.Count + 1 || manifest.Files.Where(e => e.Path != "journal.db")
            .Any(e => !expected.TryGetValue(e.Path, out var file) || file.Size != e.Length ||
                file.Hash is not null && !e.Sha256.Equals(file.Hash, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Состав вложений архива не совпадает с SQLite. Восстановление отклонено.");

        using var storage = RestoreDirectory(Path.Combine(stage, "files"), stage);
        using var projects = attachments.Any(a => a.LocalIdentity is not null) ? RestoreDirectory(Path.Combine(storage.Path, "projects"), stage) : null;
        using (var restored = Connection(database, SqliteOpenMode.ReadWrite))
        {
            restored.Open();
            using var tx = restored.BeginTransaction(deferred: false);
            using var update = restored.CreateCommand();
            update.Transaction = tx;
            update.CommandText = $"""
                UPDATE customer_order_attachments
                SET local_identity=$identity, revision=$revision,
                    copy_state=CASE WHEN copy_state={(int)ProjectAttachmentState.Local} THEN copy_state
                                    ELSE {(int)ProjectAttachmentState.Detached} END,
                    root=NULL, directory_identity=NULL, copy_identity=NULL, stage_name=NULL,
                    copy_error=NULL
                WHERE storage_key=$key;
                """;
            var key = update.Parameters.Add("$key", SqliteType.Text);
            var identity = update.Parameters.Add("$identity", SqliteType.Text);
            var revision = update.Parameters.Add("$revision", SqliteType.Text);
            foreach (var group in manifest.Files.Where(e => e.Path.StartsWith("files/", StringComparison.Ordinal))
                .GroupBy(e => e.Path[6..e.Path.LastIndexOf('/')], StringComparer.OrdinalIgnoreCase))
            {
                using var folder = RestoreDirectory(Path.Combine(storage.Path, group.Key), stage);
                foreach (var entry in group)
                {
                    var project = expected[entry.Path].LocalIdentity is not null;
                    using var blob = new SaveDestination(Path.Combine(folder.Path, Path.GetFileName(entry.Path)),
                        source.DatabasePath, storageRoot, canonical: true, restoreStage: stage);
                    using var output = blob.CreateTemporary(readWrite: project);
                    var handle = output.SafeFileHandle;
                    var committed = false;
                    try
                    {
                        VerifyEntry(zip, entry, output, ct);
                        output.Flush(flushToDisk: true);
                        if (project)
                        {
                            key.Value = entry.Path[6..];
                            identity.Value = ProjectShare.CaptureIdentity(handle, create: true);
                            revision.Value = Guid.NewGuid();
                            if (update.ExecuteNonQuery() != 1) throw new InvalidDataException("Не удалось обновить идентификатор восстановленного вложения проекта.");
                        }
                        blob.Commit(handle, replaceIfExists: false);
                        committed = true;
                    }
                    finally { if (!committed) SaveDestination.DiscardStage(handle); }
                }
            }
            using var clear = restored.CreateCommand();
            clear.Transaction = tx;
            clear.CommandText = """
                DELETE FROM file_deletions WHERE storage_key GLOB 'projects/*';
                DELETE FROM project_network_files WHERE network_deletion = 0;
                DELETE FROM project_network_folders WHERE order_id NOT IN (SELECT order_id FROM project_network_files);
                UPDATE project_network_files SET token = file_id, copied = 0, network_identity = NULL;
                UPDATE project_network_folders SET parent = '', leaf = '', canonical_category = NULL, ready = 0, error = NULL;
                UPDATE attachments SET network_identity = NULL;
                """;
            clear.ExecuteNonQuery(); // Keep deletion suppression, not authority over old external files.
            ct.ThrowIfCancellationRequested();
            tx.Commit();
        }
        var verified = DateTimeOffset.UtcNow;
        var text = $"Изолированное восстановление проверено: {verified:O}\nСнимок: {manifest.CreatedAtUtc:O}\nВложений: {attachments.Count}\n" +
            "Рабочие данные и конфигурация приложения не изменялись. Эта папка не подключена к приложению.\n" +
            "Внешние папки не копировались и не проверялись. Планы внешних копий проектов сняты.\n" +
            "Не запускайте восстановленную БД параллельно с рабочей. Переход и общие папки требуют отдельного решения администратора.\n";
        using (var output = new FileStream(Path.Combine(stage, "RESTORE-VERIFIED.txt"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(Encoding.UTF8.GetBytes(text));
            output.Flush(flushToDisk: true);
        }
        return new(destination, manifest.CreatedAtUtc, verified, attachments.Count);
    }

    private SaveDestination RestoreDirectory(string path, string stage)
    {
        var directory = new SaveDestination(path, source.DatabasePath, storageRoot, canonical: true, directoryTarget: true, restoreStage: stage);
        try { directory.CreatePinnedDirectory(); return directory; }
        catch { directory.Dispose(); throw; }
    }

    private List<(string Key, long Size, string? Hash, string? LocalIdentity)> ValidateDatabase(string path, CancellationToken ct,
        bool temporaryInMemory = false)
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
        using var guard = new BackupDatabaseGuard(connection, ct, temporaryInMemory);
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
        var attachments = new List<(string Key, long Size, string? Hash, string? LocalIdentity)>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT storage_key, size, document_id, id, file_name, local_hash, NULL, 0 FROM attachments
                UNION ALL
                SELECT storage_key, size, order_id, id, file_name, hash, local_identity, 1 FROM customer_order_attachments;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                guard.CheckBudget();
                var hash = reader.IsDBNull(5) ? null : reader.GetString(5);
                var identity = reader.IsDBNull(6) ? null : reader.GetString(6);
                var storageKey = reader.GetString(0);
                var project = reader.GetBoolean(7);
                var key = FileStore.ValidateKey(!project ? storageKey : storageKey.StartsWith(FileStore.ProjectPrefix, StringComparison.Ordinal)
                    ? storageKey[FileStore.ProjectPrefix.Length..] : "");
                var size = reader.GetInt64(1);
                if (size < 0 || size > 10 * GiB || !keys.Add(storageKey) || Guid.ParseExact(key[..32], "N") != reader.GetGuid(2) ||
                    Guid.ParseExact(key[33..], "N") != reader.GetGuid(3) || project &&
                    (key != $"{reader.GetGuid(2):N}/{reader.GetGuid(3):N}" || hash is null || !ProjectShare.UpperHex(hash, 64) ||
                        identity is null || !ProjectShare.UpperHex(identity, 80)))
                    throw new InvalidDataException("Повреждены ссылки/размеры локальных вложений.");
                FileStore.ValidateName(reader.GetString(4));
                attachments.Add((storageKey, size, hash, identity));
                if (attachments.Count > MaxAttachments) throw new InvalidDataException("В копии поддерживается не более 100000 вложений.");
            }
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT storage_key, local_identity, local_hash, local_size FROM file_deletions LIMIT {MaxAttachments + 1};";
            using var reader = command.ExecuteReader();
            var count = 0;
            while (reader.Read())
            {
                guard.CheckBudget();
                if (++count > MaxAttachments) throw new InvalidDataException("Слишком большая очередь удаления в копии.");
                var key = FileStore.ValidateBlobKey(reader.GetString(0));
                if (keys.Contains(key)) throw new InvalidDataException("Очередь удаления пересекается с действующими вложениями.");
                if (key.StartsWith(FileStore.ProjectPrefix, StringComparison.Ordinal)
                    ? reader.IsDBNull(1) || !ProjectShare.UpperHex(reader.GetString(1), 80) ||
                      reader.IsDBNull(2) || !ProjectShare.UpperHex(reader.GetString(2), 64) ||
                      reader.IsDBNull(3) || reader.GetInt64(3) is < 0 or > 10 * GiB
                    : !reader.IsDBNull(1) || !reader.IsDBNull(2) || !reader.IsDBNull(3))
                    throw new InvalidDataException("Повреждён план в очереди удаления файлов.");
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
                FileStore.ValidateBlobKey(entry.Path[6..]);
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
