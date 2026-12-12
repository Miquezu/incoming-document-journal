using Journal.Contracts;

internal static class Sections
{
    internal static JournalKind From(string name) => name switch
    {
        "incoming" => JournalKind.Incoming,
        "outgoing" => JournalKind.Outgoing,
        "memo" or "payment" or "report" => JournalKind.Memo,
        "order" => JournalKind.Order,
        "trip" => JournalKind.TripOrder,
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };
}
