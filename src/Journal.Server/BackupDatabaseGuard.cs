using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Journal.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using SQLitePCL;

namespace Journal.Data;

internal sealed class BackupDatabaseGuard : IDisposable
{
    private sealed record SchemaObject(string Type, string Name, string Table, string? Sql);
    private sealed record ValueColumn(string Name, bool Nullable, Func<object, bool> Accept);
    private static readonly Lazy<(List<SchemaObject> Objects, string Fingerprint)> ExpectedSchema = new(CreateExpectedSchema);
    internal static string ExpectedFingerprint => ExpectedSchema.Value.Fingerprint;
    private readonly SqliteConnection connection;
    private readonly CancellationToken cancellationToken;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private int progressSteps;
    private bool Exhausted => progressSteps > 100_000 || clock.Elapsed > TimeSpan.FromSeconds(30);

    internal BackupDatabaseGuard(SqliteConnection connection, CancellationToken ct, bool temporaryInMemory = false)
    {
        this.connection = connection;
        cancellationToken = ct;
        var handle = connection.Handle!;
        foreach (var (setting, value) in new[]
        {
            (raw.SQLITE_DBCONFIG_DEFENSIVE, 1), (raw.SQLITE_DBCONFIG_TRUSTED_SCHEMA, 0),
            (raw.SQLITE_DBCONFIG_ENABLE_VIEW, 0), (raw.SQLITE_DBCONFIG_ENABLE_TRIGGER, 0),
            (raw.SQLITE_DBCONFIG_ENABLE_LOAD_EXTENSION, 0)
        })
            if (raw.sqlite3_db_config(handle, setting, value, out var actual) != raw.SQLITE_OK || actual != value)
                throw new InvalidDataException("SQLite не поддерживает обязательную безопасную проверку копии.");
        foreach (var (limit, value) in new[]
        {
            (raw.SQLITE_LIMIT_LENGTH, 4 * 1024 * 1024), (raw.SQLITE_LIMIT_SQL_LENGTH, 64 * 1024),
            (raw.SQLITE_LIMIT_COLUMN, 100), (raw.SQLITE_LIMIT_EXPR_DEPTH, 32),
            (raw.SQLITE_LIMIT_COMPOUND_SELECT, 16), (raw.SQLITE_LIMIT_VDBE_OP, 100_000),
            (raw.SQLITE_LIMIT_FUNCTION_ARG, 64), (raw.SQLITE_LIMIT_VARIABLE_NUMBER, 100),
            (raw.SQLITE_LIMIT_ATTACHED, 0), (raw.SQLITE_LIMIT_TRIGGER_DEPTH, 0),
            (raw.SQLITE_LIMIT_WORKER_THREADS, 0)
        }) raw.sqlite3_limit(handle, limit, value);
        raw.sqlite3_progress_handler(handle, 1000, _ =>
        {
            progressSteps++;
            return ct.IsCancellationRequested || Exhausted ? 1 : 0;
        }, null);
        // These settings do not read application tables; views and triggers are disabled before preparing SQL.
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA query_only=ON; PRAGMA cell_size_check=ON; PRAGMA mmap_size=0; PRAGMA cache_size=-4096;";
        command.CommandText += temporaryInMemory ? " PRAGMA temp_store=MEMORY;" : " PRAGMA temp_store=FILE;";
        command.ExecuteNonQuery();
        if (temporaryInMemory)
        {
            command.CommandText = "SELECT 1 WHERE (SELECT temp_store FROM pragma_temp_store) = 2 AND NOT sqlite_compileoption_used('TEMP_STORE=0');";
            if (command.ExecuteScalar() is not 1L)
                throw new InvalidDataException("SQLite не поддерживает проверку копии без временных файлов.");
        }
    }

    internal void RequireSchema()
    {
        CheckBudget();
        var expected = ExpectedSchema.Value.Objects;
        var actual = ReadSchema(connection, expected.Count);
        if (!actual.SequenceEqual(expected))
            throw new InvalidDataException("Схема SQLite не совпадает с доверенными миграциями: изменены типы/таблицы, индексы, ограничения или обязательные триггеры. Копия отклонена.");
        CheckBudget();
    }

    internal void CheckBudget()
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Exhausted) throw new InvalidDataException("Исчерпан бюджет проверки SQLite. Копия не признана проверенной.");
    }

    internal void RequireValues(IModel model)
    {
        CheckBudget();
        foreach (var table in model.GetRelationalModel().Tables)
        {
            var columns = table.Columns.Select(column =>
            {
                var mappings = column.PropertyMappings.ToArray();
                if (table.Schema is not null || mappings.Length != 1)
                    throw new InvalidDataException($"Неподдерживаемое сопоставление SQLite: {table.Name}.{column.Name}.");
                var accept = ValueValidator(mappings[0].Property, column.StoreType);
                var maximum = table.Name == "customer_orders" ? column.Name switch
                {
                    "title" => CustomerOrderWrite.TitleLimit, "customer" => CustomerOrderWrite.CustomerLimit,
                    "number" => CustomerOrderWrite.NumberLimit, "description" => CustomerOrderWrite.DescriptionLimit, _ => 0
                } : 0;
                return new ValueColumn(column.Name, column.IsNullable, maximum == 0 ? accept :
                    value => accept(value) && value is string text && CustomerOrderStore.ValidText(text, maximum, column.Name == "title"));
            }).ToArray();
            RequireValues(table.Name, columns);
        }
        RequireValues("__EFMigrationsHistory", [
            new("MigrationId", false, value => value is string),
            new("ProductVersion", false, value => value is string)
        ]);
        // A nonempty migration lock is never a compatible restore, regardless of its timestamp's representation.
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM main.__EFMigrationsLock LIMIT 1;";
        if (command.ExecuteScalar() is not null) throw new InvalidDataException("Незавершённая блокировка миграций SQLite.");
        var sequences = ExpectedSchema.Value.Objects.Where(o => o.Type == "table" && o.Sql?.Contains("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase) == true)
            .Select(o => o.Name).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        RequireValues("sqlite_sequence", [
            new("name", false, value => value is string name && sequences.Contains(name) && seen.Add(name)),
            new("seq", false, value => value is long number && number >= 0)
        ]);
        CheckBudget();
    }

    private void RequireValues(string table, ValueColumn[] columns)
    {
        CheckBudget();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {string.Join(",", columns.Select(c => Quote(c.Name)))} FROM main.{Quote(table)};";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            CheckBudget(); // Short SQLite steps do not necessarily invoke the native progress handler.
            for (var i = 0; i < columns.Length; i++)
            {
                var column = columns[i];
                var value = reader.GetValue(i); // Preserve SQLite storage classes; converting getters can truncate/coerce bad data.
                if (!(value is DBNull ? column.Nullable : column.Accept(value)))
                    throw new InvalidDataException($"Несовместимое типизированное значение SQLite: {table}.{column.Name}.");
            }
        }
        CheckBudget();
    }

    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    private static Func<object, bool> ValueValidator(IProperty property, string storeType)
    {
        var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        var converter = property.GetTypeMapping().Converter;
        if (type == typeof(DateTimeOffset) && storeType == "INTEGER" && converter is UtcTicksConverter)
            return value => value is long ticks && ticks >= 0 && ticks <= DateTimeOffset.MaxValue.UtcTicks &&
                converter.ConvertFromProvider(value) is DateTimeOffset;
        if (type == typeof(ProjectAttachmentState) && storeType == "INTEGER")
            return value => value is long number && number is >= (int)ProjectAttachmentState.Local and <= (int)ProjectAttachmentState.Detached;
        if (type == typeof(NetworkDeletionState) && storeType == "INTEGER")
            return value => value is long number && number is >= (int)NetworkDeletionState.None and <= (int)NetworkDeletionState.Confirmed;
        if (converter is null)
        {
            if (storeType == "INTEGER")
            {
                if (type == typeof(bool)) return value => value is long number && number is 0 or 1;
                if (type == typeof(int)) return value => value is long number && number is >= int.MinValue and <= int.MaxValue;
                if (type == typeof(long)) return value => value is long;
            }
            if (storeType == "TEXT")
            {
                if (type == typeof(string))
                    return property.GetColumnName() switch
                    {
                        "memo_type" => value => value is string text && (text == "" || Memo.Types.ContainsKey(text)),
                        "nomenclature_code" or "owner_code" or "move_code" =>
                            value => value is string text && (text == "" || Registration.Codes.Contains(text)),
                        "token" => value => value is string text && text.Length == 32 && Guid.TryParseExact(text, "N", out _),
                        "copy_hash" => value => value is string text && text.Length == 64 && UpperHex(text),
                        "network_identity" => value => value is string text && text.Length == 80 && UpperHex(text),
                        "move_directory_id" => value => value is string text && text.Length == 25 && text[8] == ':' &&
                            UpperHex(text[..8]) && UpperHex(text[9..]),
                        _ => value => value is string
                    };
                if (type == typeof(DateOnly))
                    return value => value is string text && text.Length == 10 &&
                        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
                // EF binds Guid parameters as uppercase D text; other spellings break BINARY key lookups even if GetGuid succeeds.
                if (type == typeof(Guid))
                    return value => value is string text && text.Length == 36 && Guid.TryParseExact(text, "D", out var guid) &&
                        text == guid.ToString("D").ToUpperInvariant();
            }
        }
        throw new InvalidDataException($"Неподдерживаемое сопоставление типа SQLite: {property.DeclaringType.Name}.{property.Name}.");
    }

    private static bool UpperHex(string text) => text.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static (List<SchemaObject> Objects, string Fingerprint) CreateExpectedSchema()
    {
        // Only compiled application migrations, never DDL or migration claims supplied by the archive.
        using var memory = new SqliteConnection("Data Source=:memory:;Pooling=False");
        memory.Open();
        UnicodeSqliteInterceptor.Configure(memory);
        using var db = new JournalDbContext(new DbContextOptionsBuilder<JournalDbContext>().UseSqlite(memory).Options);
        db.Database.Migrate();
        var objects = ReadSchema(memory, 256);
        return (objects, Fingerprint(objects, db.Database.GetMigrations()));
    }

    internal static string SchemaFingerprint(SqliteConnection connection, IEnumerable<string> migrations) =>
        Fingerprint(ReadSchema(connection, 256), migrations);

    private static string Fingerprint(List<SchemaObject> objects, IEnumerable<string> migrations) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { Migrations = migrations.Order(StringComparer.Ordinal).ToArray(), Objects = objects })));

    private static List<SchemaObject> ReadSchema(SqliteConnection connection, int maximum)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT type,name,tbl_name,sql FROM main.sqlite_schema ORDER BY name COLLATE BINARY;";
        using var reader = command.ExecuteReader();
        var result = new List<SchemaObject>();
        while (reader.Read())
        {
            if (result.Count == maximum) throw new InvalidDataException("В SQLite лишние объекты схемы.");
            result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3).Replace("\r\n", "\n").Trim()));
        }
        return result;
    }

    internal void RequireInvariants()
    {
        CheckBudget();
        connection.CreateFunction<string, string>("trip_person_key", value => { CheckBudget(); return TripOrder.PersonKey(value); }, isDeterministic: true);
        using var command = connection.CreateCommand();
        command.CommandText = """
            WITH issued(trips,orders,memo,outgoing,year,number) AS (
                SELECT is_trip_order,is_order,is_memo,is_outgoing,registration_year,registration_number FROM documents
                UNION ALL SELECT is_trip_order,is_order,is_memo,is_outgoing,registration_year,registration_number FROM audit
                    WHERE registration_year BETWEEN 1900 AND 9999 AND registration_number>0
                UNION ALL SELECT is_trip_order,is_order,is_memo,CASE WHEN nomenclature_code='' THEN 0 ELSE 1 END,registration_year,registration_number FROM registered_mail_folders
            ), counters(trips,orders,memo,outgoing,year,last,reserved) AS (
                SELECT 0,0,0,0,year,last_number,reserved_through FROM annual_counters
                UNION ALL SELECT 0,0,0,1,year,last_number,0 FROM outgoing_annual_counters
                UNION ALL SELECT 0,0,1,0,year,last_number,0 FROM memo_annual_counters
                UNION ALL SELECT 0,1,0,0,year,last_number,0 FROM order_annual_counters
                UNION ALL SELECT 1,0,0,0,year,last_number,0 FROM trip_order_annual_counters
            ), reservations(trips,orders,memo,outgoing,year,number) AS (
                SELECT 0,0,0,0,year,number FROM registration_reservations
                UNION ALL SELECT 0,0,0,1,year,number FROM outgoing_registration_reservations
                UNION ALL SELECT 0,0,1,0,year,number FROM memo_registration_reservations
                UNION ALL SELECT 0,1,0,0,year,number FROM order_registration_reservations
                UNION ALL SELECT 1,0,0,0,year,number FROM trip_order_registration_reservations
            )
            SELECT 1 FROM issued i LEFT JOIN counters c ON c.trips=i.trips AND c.orders=i.orders AND c.memo=i.memo AND c.outgoing=i.outgoing AND c.year=i.year
                WHERE c.year IS NULL OR c.last<i.number OR typeof(i.year)<>'integer' OR typeof(i.number)<>'integer' OR (i.number>c.reserved AND NOT EXISTS (
                    SELECT 1 FROM reservations r WHERE r.trips=i.trips AND r.orders=i.orders AND r.memo=i.memo AND r.outgoing=i.outgoing AND r.year=i.year AND r.number=i.number))
            UNION ALL SELECT 1 FROM reservations r LEFT JOIN counters c ON c.trips=r.trips AND c.orders=r.orders AND c.memo=r.memo AND c.outgoing=r.outgoing AND c.year=r.year
                WHERE c.year IS NULL OR c.last<r.number OR typeof(r.year)<>'integer' OR typeof(r.number)<>'integer'
            UNION ALL SELECT 1 FROM counters WHERE reserved<0 OR reserved>last OR typeof(year)<>'integer' OR typeof(last)<>'integer' OR typeof(reserved)<>'integer'
            LIMIT 1;
            """;
        if (command.ExecuteScalar() is not null) throw new InvalidDataException("Нарушены счётчики или бессрочные резервации номеров.");
        command.CommandText = """
            SELECT 1 FROM documents WHERE COALESCE((
                ((is_memo=0 AND ((is_outgoing=0 AND nomenclature_code='') OR (is_outgoing=1 AND nomenclature_code IN ('01','02','03','04','05','06','07')))
                    AND memo_type='' AND author_id IS NULL AND transferred_to_id IS NULL AND transferred_to='' AND payment_recipient='' AND amount_kopecks IS NULL)
                OR (is_memo=1 AND is_outgoing=0 AND nomenclature_code='' AND author_id IS NOT NULL AND length(transferred_to)<=500
                    AND (transferred_to_id IS NULL OR transferred_to='') AND incoming_date IS NULL AND incoming_number='' AND sender=''
                    AND recipient='' AND executor='' AND content='' AND
                    ((memo_type='payment' AND title='' AND length(trim(payment_recipient)) BETWEEN 1 AND 2000 AND typeof(amount_kopecks)='integer' AND amount_kopecks>0)
                    OR (memo_type='report' AND length(trim(title)) BETWEEN 1 AND 500 AND payment_recipient='' AND amount_kopecks IS NULL))))
                AND ((is_order=0 AND developer_id IS NULL AND developer='') OR
                    (is_order=1 AND is_memo=0 AND is_outgoing=0 AND nomenclature_code='' AND length(title)<=500 AND length(developer)<=500
                    AND (developer_id IS NULL OR developer='') AND incoming_date IS NULL AND incoming_number='' AND sender=''
                    AND recipient='' AND executor='' AND content=''))
                AND (is_trip_order=0 OR (is_order=0 AND is_memo=0 AND is_outgoing=0 AND nomenclature_code='' AND length(title)<=500
                    AND incoming_date IS NULL AND incoming_number='' AND sender='' AND recipient='' AND executor='' AND content=''))
            ),0)=0 LIMIT 1;
            """;
        if (command.ExecuteScalar() is not null) throw new InvalidDataException("Нарушены инварианты раздела или реквизитов документа.");
        command.CommandText = """
            SELECT 1 FROM documents WHERE registration_year<>CAST(substr(registration_date,1,4) AS INTEGER)
            UNION ALL SELECT 1 FROM audit WHERE
                (registration_year IS NULL)<>(registration_number IS NULL) OR
                registration_year NOT BETWEEN 1900 AND 9999 OR registration_number<=0 OR
                is_trip_order+is_order+is_memo+is_outgoing>1 OR
                (is_outgoing=0 AND nomenclature_code<>'') OR (is_outgoing=1 AND nomenclature_code='')
            UNION ALL SELECT 1 FROM registered_mail_folders WHERE
                registration_year NOT BETWEEN 1900 AND 9999 OR registration_number<=0 OR
                (owner_year IS NULL)<>(owner_number IS NULL) OR owner_year NOT BETWEEN 1900 AND 9999 OR owner_number<=0 OR
                (move_year IS NULL)<>(move_number IS NULL) OR move_year NOT BETWEEN 1900 AND 9999 OR move_number<=0 OR
                is_trip_order+is_order+is_memo>1 OR
                ((is_memo=1 OR is_order=1 OR is_trip_order=1) AND (nomenclature_code<>'' OR COALESCE(owner_code,'')<>'' OR COALESCE(move_code,'')<>''))
            UNION ALL SELECT 1 FROM registered_mail_folders f JOIN documents d ON d.id=f.document_id
                WHERE f.is_trip_order<>d.is_trip_order OR f.is_order<>d.is_order OR f.is_memo<>d.is_memo
            UNION ALL SELECT 1 FROM document_trips t JOIN documents d ON d.id=t.document_id WHERE d.is_trip_order<>1
            UNION ALL SELECT 1 FROM document_employees e JOIN documents d ON d.id=e.document_id WHERE d.is_trip_order=1
            UNION ALL SELECT 1 FROM document_trips t LEFT JOIN employees e ON e.id=t.employee_id
                WHERE trip_person_key(coalesce(e.full_name,t.full_name))<>''
                GROUP BY t.document_id,trip_person_key(coalesce(e.full_name,t.full_name)) HAVING count(*)>1
            UNION ALL SELECT 1 FROM users WHERE failed_attempts<0
            LIMIT 1;
            """;
        if (command.ExecuteScalar() is not null) throw new InvalidDataException("Нарушены диапазоны/nullable-пары регистрации или строковые коды разделов.");
        command.CommandText = """
            SELECT 1 FROM customer_order_documents l JOIN documents d ON d.id=l.document_id
                WHERE d.is_memo<>0 OR d.is_order<>0 OR d.is_trip_order<>0 LIMIT 1;
            """;
        if (command.ExecuteScalar() is not null) throw new InvalidDataException("К проекту привязан документ из неподдерживаемого раздела.");
        command.CommandText = """
            SELECT root, directory_identity, stage_name, copy_identity
                FROM customer_order_attachments WHERE copy_identity IS NOT NULL;
            """;
        using var copies = command.ExecuteReader();
        while (copies.Read())
        {
            CheckBudget();
            var root = copies.GetString(0);
            var directory = copies.GetString(1);
            var separator = directory.LastIndexOf('|');
            var stage = copies.GetString(2);
            if (root.Length > 32767 || root.StartsWith(@"\\", StringComparison.Ordinal) || SaveDestination.SharedPath(root) != root ||
                separator < 0 || directory.Length != separator + 26 ||
                !directory.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) || directory[separator + 9] != ':' ||
                !ProjectShare.UpperHex(directory.Substring(separator + 1, 8), 8) || !ProjectShare.UpperHex(directory[(separator + 10)..], 16) ||
                !ProjectShare.IsStageName(stage) ||
                !ProjectShare.UpperHex(copies.GetString(3), 80))
                throw new InvalidDataException("Повреждён план общей копии вложения проекта.");
        }
        CheckBudget();
    }

    public void Dispose() => raw.sqlite3_progress_handler(connection.Handle!, 0, null, null);
}
