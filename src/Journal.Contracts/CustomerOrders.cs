namespace Journal.Contracts;

public sealed record CustomerOrderWrite(string Title, string Customer, string Number, string Description)
{
    public const int TitleLimit = 500, CustomerLimit = 500, NumberLimit = 100, DescriptionLimit = 4000;
}

public sealed record CustomerOrderInfo(Guid Id, int Version, string Title, string Customer, string Number, string Description);

public sealed record CustomerOrderDocumentRow(Guid Id, bool IsOutgoing, long Number, int Year, string NomenclatureCode,
    DateOnly RegistrationDate, string Party, string Title, bool IsArchived)
{
    public string Section => IsOutgoing ? "Исходящий" : "Входящий";
    public string DisplayNumber => Registration.Display(NomenclatureCode, Number);
}
