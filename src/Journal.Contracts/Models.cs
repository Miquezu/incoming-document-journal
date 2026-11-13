namespace Journal.Contracts;

public sealed record AuditActor(Guid Id, string Login, string FullName);
public sealed record EmployeeInfo(Guid Id, string FullName, bool IsActive);
public sealed record EmployeeWrite(string FullName, bool IsActive);
public sealed record Assignment(Guid EmployeeId, DateOnly? TransferDate);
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
    public bool NeedsRetry => RegistrationMismatch || MovePending || !FolderReady || Copied != Total || LastError is not null;
}

public sealed record RegistrationCorrection(DateOnly RegistrationDate, int Year, long Number, string Reason, int Version, bool KeepExistingFolder = false);
public sealed record SharedFolderMove(int Version, string SourceFolder, string TargetFolder);

public sealed class DocumentWrite
{
    public DateOnly RegistrationDate { get; set; } = DateOnly.FromDateTime(DateTime.Today);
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
    public string EmployeeNames { get; init; } = "";
}
public sealed record Page<T>(List<T> Items, long Total, int PageNumber, int PageSize);

public sealed class DocumentFilter
{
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
    public string Sort { get; set; } = "number";
    public bool Descending { get; set; } = true;
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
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
    DateTimeOffset At, string Actor, string Action, string Data);
