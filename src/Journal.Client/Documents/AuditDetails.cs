using System.Globalization;
using System.Text.Json;
using Journal.Contracts;

namespace Journal.Client;

public sealed record AuditChange(string Field, string Before, string After);

public sealed record AuditDetails(IReadOnlyList<AuditChange> Changes, string Description)
{
    internal static AuditDetails Empty { get; } = new([], "Выберите событие истории.");

    internal static AuditDetails Parse(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return new([], "Данные события отсутствуют. Исходный JSON доступен на соседней вкладке.");
        // shortcut: payloads over one million characters stay as raw JSON; add background comparison for larger previews.
        if (data.Length > 1_000_000) return new([], "Данные слишком велики для сравнения. Откройте вкладку «Исходный JSON».");
        try
        {
            using var document = JsonDocument.Parse(data, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            var before = Property(root, "Before"); var after = Property(root, "After");
            var hasSnapshots = before.ValueKind != JsonValueKind.Undefined || after.ValueKind != JsonValueKind.Undefined;
            var changes = new List<AuditChange>();
            if (hasSnapshots) Compare(before, after, "", changes);
            var description = hasSnapshots
                ? changes.Count == 0 ? "Различий в сохранённых снимках нет." : "Изменённые поля сохранённых снимков «Было → Стало»."
                : "Снимков «Было» и «Стало» нет. Показаны только записанные сведения события.";
            if (hasSnapshots)
                description += "\n«Нет данных» — поле или снимок не записаны в JSON; это не означает удаление значения.";
            var context = root.ValueKind == JsonValueKind.Object
                ? string.Join("\n", root.EnumerateObject().Where(p => p.Name is not ("Before" or "After"))
                    .Select(p => $"{Label(p.Name)}: {Format(p.Value, p.Name)}"))
                : Format(root);
            if (context.Length > 0) description += "\n\nСведения события:\n" + context;
            return new(changes, description);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new([], "JSON повреждён, содержит повторяющиеся поля или слишком глубокую структуру. Сравнение недоступно; исходные данные сохранены на вкладке «Исходный JSON».");
        }
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static void Compare(JsonElement before, JsonElement after, string path, List<AuditChange> changes, string name = "")
    {
        if (before.ValueKind == after.ValueKind &&
            (before.ValueKind == JsonValueKind.Undefined || JsonElement.DeepEquals(before, after))) return;
        if ((before.ValueKind == JsonValueKind.Object && after.ValueKind is JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined) ||
            (after.ValueKind == JsonValueKind.Object && before.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined))
        {
            var names = (before.ValueKind == JsonValueKind.Object ? before.EnumerateObject().Select(p => p.Name) : [])
                .Concat(after.ValueKind == JsonValueKind.Object ? after.EnumerateObject().Select(p => p.Name) : [])
                .Distinct(StringComparer.Ordinal).ToArray();
            if (names.Length > 0)
            {
                foreach (var propertyName in names)
                    Compare(Property(before, propertyName), Property(after, propertyName),
                        path.Length == 0 ? Label(propertyName) : path + " / " + Label(propertyName), changes, propertyName);
                return;
            }
        }
        changes.Add(new(path.Length == 0 ? "Значение" : path, Format(before, name), Format(after, name)));
    }

    private static string Format(JsonElement value, string name = "", int depth = 0)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Undefined: return "Нет данных";
            case JsonValueKind.Null: return "Не задано (null)";
            case JsonValueKind.True: return "Да";
            case JsonValueKind.False: return "Нет";
            case JsonValueKind.Number:
                if (name == "Kind" && value.TryGetInt32(out var kind))
                    return (JournalKind)kind switch
                    {
                        JournalKind.Incoming => "Входящие", JournalKind.Outgoing => "Исходящие",
                        JournalKind.Memo => Memo.Folder, JournalKind.Order => OrganizationOrder.Folder,
                        JournalKind.TripOrder => TripOrder.Folder, _ => value.GetRawText()
                    };
                if (name == "AmountKopecks" && value.TryGetInt64(out var amount)) return Memo.Amount(amount) + " руб.";
                return value.GetRawText() + (name == "Size" ? " байт" : "");
            case JsonValueKind.String:
                var text = value.GetString()!;
                if (name is "RegistrationDate" or "IncomingDate" or "TransferDate" or "From" or "To" &&
                    DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    return date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
                if (name is "CreatedAt" or "AddedAt" or "LastAttemptAt" or "MoveAttemptAt" &&
                    DateTimeOffset.TryParseExact(text, ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
                        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp))
                    return timestamp.ToString("dd.MM.yyyy HH:mm:ss.FFFFFFF zzz", CultureInfo.InvariantCulture);
                if (name == "MemoType" && Memo.Types.TryGetValue(text, out var type)) text = type;
                return text.Length == 0 ? "«» (пустая строка)" : "«" + text + "»";
            case JsonValueKind.Object:
                if (!value.EnumerateObject().Any()) return "{} (пустой объект)";
                return "{\n" + string.Join(",\n", value.EnumerateObject().Select(p =>
                    new string(' ', (depth + 1) * 2) + Label(p.Name) + ": " + Format(p.Value, p.Name, depth + 1))) + "\n" + new string(' ', depth * 2) + "}";
            case JsonValueKind.Array:
                if (value.GetArrayLength() == 0) return "[] (пустой список)";
                return "[\n" + string.Join(",\n", value.EnumerateArray().Select(item =>
                    new string(' ', (depth + 1) * 2) + Format(item, name, depth + 1))) + "\n" + new string(' ', depth * 2) + "]";
            default: return value.GetRawText();
        }
    }

    private static string Label(string name) => name switch
    {
        "Id" => "ID", "EmployeeId" => "ID сотрудника", "FullName" => "ФИО", "IsActive" => "Активен", "Label" => "Подпись",
        "Number" or "RegistrationNumber" => "Регистрационный номер", "Year" => "Год", "RegistrationDate" => "Дата регистрации",
        "DisplayNumber" => "Номер для отображения", "FolderName" => "Имя папки", "NomenclatureCode" => "Код номенклатуры",
        "IncomingDate" => "Дата входящего", "IncomingNumber" => "№ входящего", "Sender" => "Отправитель",
        "Recipient" => "Кому", "Executor" => "Исполнитель", "Title" => "Название / тема", "Content" => "Содержание",
        "Kind" => "Раздел", "DeleteNetworkCopies" => "Удалить сетевые копии",
        "IsOutgoing" => "Исходящий", "IsMemo" => "Записка", "IsOrder" => "Приказ организации", "IsTripOrder" => "Приказ о командировке",
        "MemoType" => "Тип записки", "AuthorId" => "ID автора", "DeveloperId" => "ID разработчика", "Developer" => "Разработчик",
        "TransferredToId" => "ID получателя", "TransferredTo" => "Кому передана", "PaymentRecipient" => "Получатели платежа",
        "AmountKopecks" => "Сумма", "IsArchived" => "Архив", "Version" => "Версия", "CreatedAt" => "Создан",
        "Employees" => "Передача сотрудникам", "TransferDate" => "Дата передачи", "Trips" => "Командировки",
        "From" => "С", "To" => "По", "City" => "Город", "Organization" => "Организация",
        "Attachments" => "Вложения", "FileId" => "ID файла", "FileName" => "Имя файла", "Size" => "Размер", "AddedAt" => "Добавлен",
        "CopyStatus" => "Состояние копии", "CopyName" => "Имя копии", "CopyError" => "Ошибка копирования",
        "SharedCopy" => "Общая копия", "Folder" => "Папка", "FolderReady" => "Папка готова", "Copied" => "Скопировано файлов",
        "Total" => "Всего файлов", "LastError" => "Последняя ошибка", "LastAttemptAt" => "Последняя попытка",
        "RegistrationMismatch" => "Регистрация не соответствует папке", "NeedsRetry" => "Требуется повтор",
        "NeedsAttention" => "Требуется внимание", "CanRetry" => "Можно повторить копирование", "Deletions" => "Удаление сетевых копий",
        "MoveTargetFolder" => "Целевая папка переноса", "MovePending" => "Перенос ожидает завершения",
        "MoveError" => "Ошибка переноса", "MoveAttemptAt" => "Попытка переноса", "KeepExistingFolder" => "Сохранить прежнюю папку",
        "Reason" => "Причина", "Source" => "Исходная папка", "Target" => "Целевая папка", "DirectoryId" => "ID папки",
        "Recovered" => "Перенос завершён после сбоя",
        _ => name
    };
}
