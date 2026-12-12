using System.Text.Json.Serialization;

namespace Journal.Contracts;

public enum JournalKind { Incoming, Outgoing, Memo, Order, TripOrder }

public sealed record AuditActor(Guid Id, string Login, string FullName);
public sealed record NetworkQueueFile(string Name, string? Error);
public sealed record NetworkQueueRow(Guid Id, bool IsProject, string Name, string? Error, bool CanRetry, NetworkQueueFile[] Files)
{
    public string Scope => IsProject ? "Проект" : "Документ";
    public string Status => !CanRetry ? "Требуется действие" : Error is not null || Files.Any(f => f.Error is not null) ? "Ошибка копирования" : "Ожидает копирования";
    public string Details => string.Join("\n", new[] { Error }.Concat(
        Files.Select(f => f.Error is null ? f.Name : $"{f.Name} — {f.Error}")).Where(s => !string.IsNullOrEmpty(s)));
}
public sealed record EmployeeInfo(Guid Id, string FullName, bool IsActive)
{
    public string Label => FullName + (IsActive ? "" : " (отключён)");
}
public sealed record EmployeeWrite(string FullName, bool IsActive);
public sealed record Assignment(Guid EmployeeId, DateOnly? TransferDate);
public sealed record BusinessTrip(Guid? EmployeeId = null, string FullName = "", DateOnly? From = null, DateOnly? To = null, string City = "", string Organization = "");
public sealed record AttachmentInfo(Guid Id, string FileName, long Size, DateTimeOffset AddedAt)
{
    public string CopyStatus { get; init; } = "Только локально";
    public string? CopyName { get; init; }
    public string? CopyError { get; init; }
}
public sealed record SharedCopyInfo(string Folder, bool FolderReady, int Copied, int Total, string? LastError, DateTimeOffset? LastAttemptAt)
{
    public bool RegistrationMismatch { get; init; }
    public string? MoveTargetFolder { get; init; }
    public bool MovePending { get; init; }
    public string? MoveError { get; init; }
    public DateTimeOffset? MoveAttemptAt { get; init; }
    public int Deletions { get; init; }
    public bool NeedsAttention => RegistrationMismatch || MovePending || !FolderReady || Copied != Total || LastError is not null;
    public bool CanRetry => !RegistrationMismatch && !MovePending && (Total == 0 || Deletions < Total);
}

public sealed record RegistrationCorrection(DateOnly RegistrationDate, int Year, long Number, string Reason, int Version, bool KeepExistingFolder = false)
{
    public string? NomenclatureCode { get; init; }
}
public sealed record SharedFolderMove(int Version, string SourceFolder, string TargetFolder);

public static class Registration
{
    public static IReadOnlyList<string> Codes { get; } = Array.AsReadOnly(new[] { "01", "02", "03", "04", "05", "06", "07" });
    public static string Display(string code, long number, bool tripOrder = false) => tripOrder
        ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-л" : string.IsNullOrEmpty(code)
        ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : code + "/" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public static string Folder(string code, long number, bool tripOrder = false) => Display(code, number, tripOrder).Replace('/', '-');
}

public static class Memo
{
    public const string Folder = "Служебные и докладные записки";
    public static IReadOnlyDictionary<string, string> Types { get; } = new Dictionary<string, string>
        { ["payment"] = "Служебная на оплату", ["report"] = "Докладная" };
    public static string TypeName(string type) => Types.GetValueOrDefault(type, "");
    public static string Amount(long? kopecks) => kopecks.HasValue
        ? (kopecks.Value / 100m).ToString("0.00", System.Globalization.CultureInfo.GetCultureInfo("ru-RU")) : "";
    public static long ParseAmount(string text)
    {
        text = text.Trim().Replace(',', '.');
        if (!System.Text.RegularExpressions.Regex.IsMatch(text, @"^[0-9]+(\.[0-9]{1,2})?$") ||
            !decimal.TryParse(text, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var rubles) ||
            rubles <= 0 || rubles > long.MaxValue / 100m)
            throw new ArgumentException("Укажите положительную сумму в рублях, не более двух знаков после запятой (до 92233720368547758,07).");
        return decimal.ToInt64(rubles * 100m);
    }
}

public static class OrganizationOrder
{
    public const string Folder = "Приказы организации";
}

public static class TripOrder
{
    public const string Folder = "Приказы о командировках";
    public const string DefaultTitle = "О командировании";
    public static string PersonName(string name) => string.Join(" ", name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    public static string PersonKey(string name) => PersonName(name).ToUpperInvariant();
}

public sealed class DocumentWrite
{
    public JournalKind Kind { get; set; }
    [JsonIgnore] public bool IsTripOrder => Kind == JournalKind.TripOrder;
    public List<BusinessTrip> Trips { get; set; } = [];
    [JsonIgnore] public bool IsOrder => Kind == JournalKind.Order;
    public Guid? DeveloperId { get; set; }
    public string? Developer { get; set; } = "";
    [JsonIgnore] public bool IsMemo => Kind == JournalKind.Memo;
    public string MemoType { get; set; } = "";
    public Guid? AuthorId { get; set; }
    public Guid? TransferredToId { get; set; }
    public string? TransferredTo { get; set; } = "";
    public string? PaymentRecipient { get; set; } = "";
    public long? AmountKopecks { get; set; }
    [JsonIgnore] public bool IsOutgoing => Kind == JournalKind.Outgoing;
    public string NomenclatureCode { get; set; } = "";
    public string? Recipient { get; set; } = "";
    public string? Executor { get; set; } = "";
    public DateOnly RegistrationDate { get; set; } = DateOnly.FromDateTime(DateTime.Today);
    public long? RegistrationNumber { get; set; }
    public DateOnly? IncomingDate { get; set; }
    public string? IncomingNumber { get; set; } = "";
    public string? Sender { get; set; } = "";
    public string? Title { get; set; } = "";
    public string? Content { get; set; } = "";
    public List<Assignment> Employees { get; set; } = [];
    public int Version { get; set; }
}

public sealed class DocumentDetail
{
    public Guid Id { get; set; }
    public JournalKind Kind { get; set; }
    [JsonIgnore] public bool IsTripOrder => Kind == JournalKind.TripOrder;
    public List<BusinessTrip> Trips { get; set; } = [];
    [JsonIgnore] public bool IsOrder => Kind == JournalKind.Order;
    public Guid? DeveloperId { get; set; }
    public string Developer { get; set; } = "";
    [JsonIgnore] public bool IsMemo => Kind == JournalKind.Memo;
    public string MemoType { get; set; } = "";
    public Guid? AuthorId { get; set; }
    public Guid? TransferredToId { get; set; }
    public string TransferredTo { get; set; } = "";
    public string PaymentRecipient { get; set; } = "";
    public long? AmountKopecks { get; set; }
    [JsonIgnore] public bool IsOutgoing => Kind == JournalKind.Outgoing;
    public string NomenclatureCode { get; set; } = "";
    public string Recipient { get; set; } = "";
    public string Executor { get; set; } = "";
    public string DisplayNumber => Registration.Display(NomenclatureCode, Number, IsTripOrder);
    public string FolderName => Registration.Folder(NomenclatureCode, Number, IsTripOrder);
    public long Number { get; set; }
    public int Year { get; set; }
    public DateOnly RegistrationDate { get; set; }
    public DateOnly? IncomingDate { get; set; }
    public string IncomingNumber { get; set; } = "";
    public string Sender { get; set; } = "";
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public bool IsArchived { get; set; }
    public int Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public List<Assignment> Employees { get; set; } = [];
    public List<AttachmentInfo> Attachments { get; set; } = [];
    public SharedCopyInfo? SharedCopy { get; set; }
}

public sealed record DocumentRow(Guid Id, long Number, int Year, DateOnly RegistrationDate,
    DateOnly? IncomingDate, string IncomingNumber, string Sender, string Title, string Content,
    string Employees, bool IsArchived, int Version)
{
    public JournalKind Kind { get; init; }
    [JsonIgnore] public bool IsTripOrder => Kind == JournalKind.TripOrder;
    public string TripEmployee { get; init; } = "";
    public DateOnly? TripFrom { get; init; }
    public DateOnly? TripTo { get; init; }
    public string TripCity { get; init; } = "";
    public string TripOrganization { get; init; } = "";
    [JsonIgnore] public bool IsOrder => Kind == JournalKind.Order;
    public string Developer { get; init; } = "";
    [JsonIgnore] public bool IsMemo => Kind == JournalKind.Memo;
    public string MemoType { get; init; } = "";
    public string MemoTypeName => Memo.TypeName(MemoType);
    public string Author { get; init; } = "";
    public string TransferredTo { get; init; } = "";
    public string PaymentRecipient { get; init; } = "";
    public long? AmountKopecks { get; init; }
    public string AmountRubles => Memo.Amount(AmountKopecks);
    public string EmployeeNames { get; init; } = "";
    [JsonIgnore] public bool IsOutgoing => Kind == JournalKind.Outgoing;
    public string NomenclatureCode { get; init; } = "";
    public string Recipient { get; init; } = "";
    public string Executor { get; init; } = "";
    public string DisplayNumber => Registration.Display(NomenclatureCode, Number, IsTripOrder);
    public string SharedCopyState { get; init; } = "unconfirmed";
    public int AttachmentCount { get; init; }
    public string SharedCopyStatus => SharedCopyState switch
        { "completed" => "Завершена", "attention" => "Требует внимания", _ => "Не подтверждена" };
}
public sealed record Page<T>(List<T> Items, long Total, int PageNumber, int PageSize);

public sealed class DocumentFilter
{
    [JsonRequired] public JournalKind Kind { get; set; }
    [JsonIgnore] public bool IsTripOrder => Kind == JournalKind.TripOrder;
    public string? TripEmployee { get; set; }
    public DateOnly? TripFrom { get; set; }
    public DateOnly? TripTo { get; set; }
    public string? TripCity { get; set; }
    public string? TripOrganization { get; set; }
    [JsonIgnore] public bool IsOrder => Kind == JournalKind.Order;
    public string? Developer { get; set; }
    [JsonIgnore] public bool IsMemo => Kind == JournalKind.Memo;
    public string? MemoType { get; set; }
    public Guid? AuthorId { get; set; }
    public string? TransferredTo { get; set; }
    public string? PaymentRecipient { get; set; }
    public long? AmountKopecks { get; set; }
    [JsonIgnore] public bool IsOutgoing => Kind == JournalKind.Outgoing;
    public string? NomenclatureCode { get; set; }
    public string? Recipient { get; set; }
    public string? Executor { get; set; }
    public string? Text { get; set; }
    public int? Year { get; set; }
    public long? Number { get; set; }
    public DateOnly? DateFrom { get; set; }
    public DateOnly? DateTo { get; set; }
    public DateOnly? IncomingFrom { get; set; }
    public DateOnly? IncomingTo { get; set; }
    public string? IncomingNumber { get; set; }
    public string? Sender { get; set; }
    public string? Title { get; set; }
    public string? Content { get; set; }
    public Guid? EmployeeId { get; set; }
    public DateOnly? TransferFrom { get; set; }
    public DateOnly? TransferTo { get; set; }
    public string Archive { get; set; } = "active";
    public string SharedCopy { get; set; } = "all";
    public string Sort { get; set; } = "number";
    public bool Descending { get; set; } = true;
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
    public DocumentFilter Copy() => (DocumentFilter)MemberwiseClone();
}

public sealed class AuditFilter
{
    public Guid? DocumentId { get; set; }
    public string? Text { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}
public sealed record AuditRow(long Id, Guid? DocumentId, int? Year, long? Number,
    DateTimeOffset At, string Actor, string Action, string Data)
{
    public JournalKind Kind { get; init; }
    [JsonIgnore] public bool IsTripOrder => Kind == JournalKind.TripOrder;
    [JsonIgnore] public bool IsOrder => Kind == JournalKind.Order;
    [JsonIgnore] public bool IsMemo => Kind == JournalKind.Memo;
    [JsonIgnore] public bool IsOutgoing => Kind == JournalKind.Outgoing;
    public string NomenclatureCode { get; init; } = "";
    public string DisplayNumber => Number.HasValue ? Registration.Display(NomenclatureCode, Number.Value, IsTripOrder) : "";
    public string Section => IsTripOrder ? TripOrder.Folder : IsOrder ? OrganizationOrder.Folder : IsMemo ? Memo.Folder : IsOutgoing ? "Исходящие" : "Входящие / общее";
}
