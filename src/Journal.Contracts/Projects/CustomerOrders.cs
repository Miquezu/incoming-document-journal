namespace Journal.Contracts;

public sealed record ProjectNetworkCopyInfo(string? Folder, int Pending, string? Error);

public sealed record CustomerOrderWrite(string Title, string Customer, string Number, string Description)
{
    public const int TitleLimit = 500, CustomerLimit = 500, NumberLimit = 100, DescriptionLimit = 4000;
}

public sealed record CustomerOrderInfo(Guid Id, int Version, string Title, string Customer, string Number, string Description);

public enum ProjectAttachmentState { Local = 0, Prepared = 1, Published = 2, DeletePending = 3, Detached = 4 }

public sealed record CustomerOrderAttachmentInfo(Guid Id, string FileName, long Size, string? CopyFolder,
    ProjectAttachmentState State, string? CopyError, string CopyName, Guid Revision)
{
    public DateOnly? FileDate { get; init; }

    public string CopyStatus => CopyError ?? (State switch
    {
        ProjectAttachmentState.Detached => "Внешняя копия не подключена после восстановления",
        ProjectAttachmentState.DeletePending => "Удаление не завершено",
        ProjectAttachmentState.Published => "Копия подтверждена",
        ProjectAttachmentState.Prepared => "Копирование не завершено",
        _ => "Только локально"
    });
}

public sealed record CustomerOrderDocumentRow(Guid Id, bool IsOutgoing, long Number, int Year, string NomenclatureCode,
    DateOnly RegistrationDate, string Party, string Title, bool IsArchived)
{
    public string Section => IsOutgoing ? "Исходящий" : "Входящий";
    public string DisplayNumber => Registration.Display(NomenclatureCode, Number);
}
