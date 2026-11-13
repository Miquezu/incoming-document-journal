using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;

namespace Journal.Client;

internal sealed record PdfTextLine(string Text, double Left, double Top, double Height, double Confidence = 1, double Width = 0);
internal sealed record PdfSuggestions(string? Sender = null, string? Title = null, DateOnly? IncomingDate = null, string? IncomingNumber = null);
internal sealed record PdfImportResult(string Text, string Source, PdfSuggestions Suggestions, string Notice)
{
    internal BitmapSource? PageImage { get; init; }
    internal IReadOnlyList<PdfTextLine> Lines { get; init; } = [];
    internal bool CanSelectText { get; init; }
    internal string PreviewNotice { get; init; } = "";
}

internal static class PdfTextSelection
{
    internal static Rect Normalize(Point start, Point end, Size surface)
    {
        if (surface.Width <= 0 || surface.Height <= 0 || !double.IsFinite(surface.Width + surface.Height) ||
            !double.IsFinite(start.X + start.Y + end.X + end.Y)) return Rect.Empty;
        var area = Rect.Intersect(new Rect(start, end), new Rect(surface));
        return area.IsEmpty || area.Width <= 0 || area.Height <= 0 ? Rect.Empty
            : new Rect(area.X / surface.Width, area.Y / surface.Height, area.Width / surface.Width, area.Height / surface.Height);
    }

    internal static bool HasBounds(PdfTextLine line) =>
        double.IsFinite(line.Left + line.Top + line.Width + line.Height) && line.Left >= 0 && line.Top >= 0 &&
        line.Width > 0 && line.Height > 0 && line.Left + line.Width <= 1 && line.Top + line.Height <= 1;

    internal static string Read(IEnumerable<PdfTextLine> input, Rect area)
    {
        if (area.IsEmpty || area.Width <= 0 || area.Height <= 0 || !double.IsFinite(area.X + area.Y + area.Width + area.Height)) return "";
        // Only whole lines: touching another column or a single word must not import its entire line.
        var lines = input.Where(l => HasBounds(l) && !string.IsNullOrWhiteSpace(l.Text) &&
                area.Contains(new Rect(l.Left, l.Top, l.Width, l.Height)))
            .OrderBy(l => l.Top).ThenBy(l => l.Left).ToArray();
        if (lines.Length == 0 || lines.Max(l => l.Left) >= lines.Min(l => l.Left + l.Width)) return "";
        for (var i = 1; i < lines.Length; i++)
            if (lines[i - 1].Top + lines[i - 1].Height - lines[i].Top > Math.Min(lines[i - 1].Height, lines[i].Height) * .5)
                return "";
        return string.Join(" ", lines.Select(l => l.Text.Trim()));
    }
}

internal static partial class PdfSuggestionParser
{
    internal static PdfSuggestions Suggest(IEnumerable<PdfTextLine> input, bool allowTextRequisites)
    {
        var lines = input.Select(l => l with { Text = Spaces().Replace(l.Text, " ").Trim() })
            .Where(l => l.Text.Length is > 2 and <= 500 && l.Confidence >= .80)
            .OrderBy(l => l.Top).ThenBy(l => l.Left).Take(300).ToArray();
        var quotedHeader = lines.Where(l => l.Top < .2 && l.Left >= .5 && QuotedName().IsMatch(l.Text) && !Addressee().IsMatch(l.Text))
            .Where(right => lines.Any(left => left.Left < .5 && Math.Abs(left.Top - right.Top) < .012 && QuotedName().IsMatch(left.Text)))
            .ToArray();
        // shortcut: paired quoted headings are treated as bilingual names; other layouts require manual verification.
        var sender = quotedHeader.Length == 1 ? quotedHeader[0] : quotedHeader.Length > 1 ? null
            : lines.FirstOrDefault(l => l.Top < .35 && l.Left < .5 && Organisation().IsMatch(l.Text) && !Addressee().IsMatch(l.Text));
        var title = lines.FirstOrDefault(l => l.Top < .65 && l.Left < .5 && Subject().IsMatch(l.Text));
        var titleText = title?.Text;
        if (title is not null)
        {
            // shortcut: at most two aligned continuation lines; arbitrary layouts require manual correction in the preview.
            var previous = title;
            foreach (var line in lines.Where(l => l.Top > title.Top).Take(2))
            {
                if (Math.Abs(line.Left - title.Left) > .04 || line.Top - previous.Top > Math.Max(.025, previous.Height * 1.8) ||
                    Salutation().IsMatch(line.Text) || line.Text.Contains('№') || titleText!.Length + line.Text.Length >= 500) break;
                titleText += " " + line.Text;
                previous = line;
            }
        }

        DateOnly? date = null;
        string? number = null;
        if (allowTextRequisites)
        {
            var candidates = lines.Where(l => PdfTextSelection.HasBounds(l) && l.Top < .45 && !Reply().IsMatch(l.Text))
                .Select(l => Requisites().Match(l.Text)).Where(m => m.Success).ToArray();
            if (candidates.Length == 1 && DateOnly.TryParseExact(candidates[0].Groups[1].Value, "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                date = parsed;
                number = candidates[0].Groups[2].Value;
            }
        }
        return new(sender?.Text, titleText, date, number);
    }

    [GeneratedRegex(@"\s+", RegexOptions.NonBacktracking)] private static partial Regex Spaces();
    [GeneratedRegex(@"^[«<""\u201c][А-Яа-яЁёІіЎўA-Za-z][^«»<>""\u201c\u201d]{2,100}[»>""\u201d]$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex QuotedName();
    [GeneratedRegex(@"\b(?:ООО|ОАО|ЗАО|ПАО|УП|ГУ|ГБУ|МИНИСТЕРСТВО|КОМИТЕТ|УПРАВЛЕНИЕ|АДМИНИСТРАЦИЯ|ОБЩЕСТВО|ПРЕДПРИЯТИЕ|ПАЛАТА|ОРГАНИЗАЦИЯ)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex Organisation();
    [GeneratedRegex(@"(?:Директору|Руководителю|Председателю|Начальнику|Уважаем|Кому:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex Addressee();
    [GeneratedRegex(@"^(?:О|Об|Касательно)\s+[А-Яа-яЁё]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex Subject();
    [GeneratedRegex(@"^(?:Уважаем|Добрый|Здравствуйте|Сообщаем|Направляем|Просим|В соответствии)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex Salutation();
    [GeneratedRegex(@"(?:на\s+(?:ваш|№)|вх\.|входящ|ответ|от\s+\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex Reply();
    [GeneratedRegex(@"^(?:Исх\.?:?\s*)?(\d{2}\.\d{2}\.\d{4})\s*(?:г\.?\s*)?№\s*([0-9А-Яа-яA-Za-z][0-9А-Яа-яA-Za-z/\-]{0,99})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex Requisites();
}
