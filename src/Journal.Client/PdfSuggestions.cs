using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;

namespace Journal.Client;

internal sealed record PdfTextLine(string Text, double Left, double Top, double Height, double Confidence = 1, double Width = 0)
{
    internal Point[]? Outline { get; init; }
}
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
        line.Width > 0 && line.Height > 0 && line.Left + line.Width <= 1 && line.Top + line.Height <= 1 &&
        (line.Outline is null || HasOutline(line));

    private static bool HasOutline(PdfTextLine line)
    {
        var points = line.Outline!;
        if (points.Length != 4 || points.Any(p => !double.IsFinite(p.X + p.Y))) return false;
        var bounds = new Rect(new Point(points.Min(p => p.X), points.Min(p => p.Y)), new Point(points.Max(p => p.X), points.Max(p => p.Y)));
        if (bounds != new Rect(line.Left, line.Top, line.Width, line.Height)) return false;
        var turns = Enumerable.Range(0, 4).Select(i => Vector.CrossProduct(points[(i + 1) % 4] - points[i], points[(i + 2) % 4] - points[(i + 1) % 4])).ToArray();
        return turns.All(t => t > 0) || turns.All(t => t < 0);
    }

    internal static string Read(IEnumerable<PdfTextLine> input, Rect area)
    {
        if (area.IsEmpty || area.Width <= 0 || area.Height <= 0 || !double.IsFinite(area.X + area.Y + area.Width + area.Height)) return "";
        // Only whole lines: touching another column or a single word must not import its entire line.
        var lines = input.Where(l => HasBounds(l) && !string.IsNullOrWhiteSpace(l.Text) &&
                area.Contains(new Rect(l.Left, l.Top, l.Width, l.Height)))
            .OrderBy(l => l.Top).ThenBy(l => l.Left).ToArray();
        if (lines.Length == 0) return "";
        var left = lines.Max(l => l.Left); var right = lines.Min(l => l.Left + l.Width);
        if (left >= right) return "";
        for (var i = 0; i < lines.Length; i++)
            for (var j = i + 1; j < lines.Length && lines[j].Top < lines[i].Top + lines[i].Height; j++)
                if (lines[i].Top + lines[i].Height - lines[j].Top > Math.Min(lines[i].Height, lines[j].Height) * .5 &&
                    !SeparateOcrRows(lines[i], lines[j])) return "";
        return string.Join(" ", lines.OrderBy(l => RowPosition(l, (left + right) / 2)).Select(l => l.Text.Trim()));
    }

    private static Vector TextDirection(Point[] points) => Enumerable.Range(0, 4)
        .Select(i => points[(i + 1) % 4] - points[i]).MaxBy(v => Math.Abs(v.X));

    private static double RowPosition(PdfTextLine line, double x)
    {
        if (line.Outline is not { } points) return line.Top;
        var direction = TextDirection(points);
        return Math.Abs(direction.X) <= Math.Abs(direction.Y) ? line.Top
            : points.Average(p => p.Y + (x - p.X) * direction.Y / direction.X);
    }

    private static bool SeparateOcrRows(PdfTextLine first, PdfTextLine second)
    {
        if (first.Outline is not { } a || second.Outline is not { } b) return false;
        // A skewed OCR strip has a tall bounding box: apply the same overlap limit in both text directions.
        foreach (var points in new[] { a, b })
        {
            var direction = TextDirection(points);
            if (Math.Abs(direction.X) <= Math.Abs(direction.Y)) return false;
            var matrix = new System.Windows.Media.Matrix(direction.X, -direction.Y, direction.Y, direction.X, 0, 0);
            Rect Project(Point[] outline)
            {
                var bounds = Rect.Empty;
                foreach (var point in outline) bounds.Union(matrix.Transform(point));
                return bounds;
            }
            var left = Project(a); var right = Project(b);
            if (Math.Max(left.Left, right.Left) >= Math.Min(left.Right, right.Right) ||
                Math.Min(left.Bottom, right.Bottom) - Math.Max(left.Top, right.Top) > Math.Min(left.Height, right.Height) * .5) return false;
        }
        return true;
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
