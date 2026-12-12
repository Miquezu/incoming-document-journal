using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;

namespace Journal.Client;

internal sealed record PdfTextLine(string Text, double Left, double Top, double Height, double Confidence = 1, double Width = 0)
{
    internal Point[]? Outline { get; init; }
}
internal sealed record PdfSuggestions(string? Sender = null, string? Title = null, DateOnly? IncomingDate = null, string? IncomingNumber = null)
{
    internal bool TitleHasUnreadLine { get; init; }
}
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
        var blocks = input.Where(l => HasBounds(l) && !string.IsNullOrWhiteSpace(l.Text)).ToArray();
        var lines = blocks.Where(l => area.Contains(new Rect(l.Left, l.Top, l.Width, l.Height)))
            .OrderBy(l => l.Left).ThenBy(l => l.Top).ToArray();
        if (lines.Length == 0) return "";
        var rows = new List<List<PdfTextLine>>();
        foreach (var line in lines)
        {
            var matches = rows.Where(row => row.Any(part => JoinFragments(part, line, blocks))).ToArray();
            if (matches.Length > 1) return "";
            if (matches.Length == 0) rows.Add([line]);
            else
            {
                if (!matches[0].All(part => SameRow(part, line, out _))) return "";
                matches[0].Add(line);
            }
        }
        if (blocks.Except(lines).Any(part => lines.Any(line => JoinFragments(line, part, blocks) ||
            Math.Max(line.Left, part.Left) < Math.Min(line.Left + line.Width, part.Left + part.Width) && OverlappingRows(line, part)))) return "";
        var left = rows.Max(row => row.Min(l => l.Left)); var right = rows.Min(row => row.Max(l => l.Left + l.Width));
        if (left >= right) return "";
        for (var i = 0; i < rows.Count; i++)
            for (var j = i + 1; j < rows.Count; j++)
                foreach (var first in rows[i])
                    foreach (var second in rows[j])
                        if (OverlappingRows(first, second)) return "";
        return string.Join(" ", rows.OrderBy(row => row.Average(l => RowPosition(l, (left + right) / 2)))
            .SelectMany(row => row.OrderBy(l => l.Left)).Select(l => l.Text.Trim()));
    }

    private static Vector TextDirection(Point[] points) => Enumerable.Range(0, 4)
        .Select(i => points[(i + 1) % 4] - points[i]).MaxBy(v => Math.Abs(v.X));

    private static Rect Project(PdfTextLine line, Vector direction)
    {
        var matrix = new System.Windows.Media.Matrix(direction.X, -direction.Y, direction.Y, direction.X, 0, 0);
        if (line.Outline is not { } points) return Rect.Transform(new Rect(line.Left, line.Top, line.Width, line.Height), matrix);
        var bounds = Rect.Empty;
        foreach (var point in points) bounds.Union(matrix.Transform(point));
        return bounds;
    }

    private static bool SameRow(PdfTextLine first, PdfTextLine second, out bool adjacent)
    {
        adjacent = true;
        foreach (var line in new[] { first, second })
        {
            var direction = line.Outline is { } points ? TextDirection(points) : new Vector(1, 0);
            if (Math.Abs(direction.X) <= Math.Abs(direction.Y)) return false;
            var a = Project(first, direction); var b = Project(second, direction);
            var height = Math.Min(a.Height, b.Height);
            var gap = Math.Max(a.Left, b.Left) - Math.Min(a.Right, b.Right);
            if (gap < 0 || Math.Max(a.Height, b.Height) > height * 2 ||
                Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top) <= height * .5) return false;
            adjacent &= gap <= height * .5;
        }
        return true;
    }

    private static bool JoinFragments(PdfTextLine first, PdfTextLine second, PdfTextLine[] blocks)
    {
        if (!SameRow(first, second, out var adjacent)) return false;
        if (adjacent) return true;
        // shortcut: wide word gaps need a nearby spanning row; ambiguous standalone layouts stay manual.
        var direction = first.Outline is { } points ? TextDirection(points) : new Vector(1, 0);
        var a = Project(first, direction); var b = Project(second, direction);
        var left = Math.Min(a.Left + a.Width / 2, b.Left + b.Width / 2);
        var right = Math.Max(a.Left + a.Width / 2, b.Left + b.Width / 2);
        return blocks.Any(line =>
        {
            var support = Project(line, direction);
            return support.Left <= left && support.Right >= right &&
                Math.Abs(support.Top + support.Height / 2 - a.Top - a.Height / 2) <= Math.Min(a.Height, b.Height) * 2 &&
                !OverlappingRows(first, line) && !OverlappingRows(second, line);
        });
    }

    private static bool OverlappingRows(PdfTextLine first, PdfTextLine second) =>
        Math.Min(first.Top + first.Height, second.Top + second.Height) - Math.Max(first.Top, second.Top) > Math.Min(first.Height, second.Height) * .5 &&
        !SeparateOcrRows(first, second);

    private static double RowPosition(PdfTextLine line, double x)
    {
        if (line.Outline is not { } points) return line.Top + line.Height / 2;
        var direction = TextDirection(points);
        return Math.Abs(direction.X) <= Math.Abs(direction.Y) ? line.Top
            : points.Average(p => p.Y + (x - p.X) * direction.Y / direction.X);
    }

    private static bool SeparateOcrRows(PdfTextLine first, PdfTextLine second)
    {
        if (first.Outline is not { } a || second.Outline is not { } b) return false;
        // Check skewed row spacing in both text directions; column overlap is checked on whole row spans.
        foreach (var points in new[] { a, b })
        {
            var direction = TextDirection(points);
            if (Math.Abs(direction.X) <= Math.Abs(direction.Y)) return false;
            var left = Project(first, direction); var right = Project(second, direction);
            if (Math.Min(left.Bottom, right.Bottom) - Math.Max(left.Top, right.Top) > Math.Min(left.Height, right.Height) * .5) return false;
        }
        return true;
    }
}

internal static partial class PdfSuggestionParser
{
    internal static PdfSuggestions Suggest(IEnumerable<PdfTextLine> input, bool allowTextRequisites, bool autoFill = false,
        double completeThrough = 1, Func<PdfTextLine, PdfTextLine, bool>? unreadBetween = null)
    {
        PdfTextLine? Pick(IEnumerable<PdfTextLine> candidates) => !autoFill ? candidates.FirstOrDefault()
            : candidates.Take(2).ToArray() is [var only] ? only : null;

        var blocks = autoFill ? input.Where(PdfTextSelection.HasBounds).ToArray() : input;
        var lines = blocks.Select(l => l with { Text = Spaces().Replace(l.Text, " ").Trim() })
            .Where(l => l.Text.Length is > 2 and <= 500 && l.Confidence >= .80)
            .OrderBy(l => l.Top).ThenBy(l => l.Left).Take(300).ToArray();
        var quotedHeader = lines.Where(l => l.Top < .2 && l.Left >= .5 && QuotedName().IsMatch(l.Text) && !Addressee().IsMatch(l.Text))
            .Select(right => (Right: right, Pairs: lines.Count(left => left.Left < .5 && Math.Abs(left.Top - right.Top) < .012 && QuotedName().IsMatch(left.Text))))
            .Where(header => header.Pairs > 0)
            .ToArray();
        // shortcut: paired quoted headings are treated as bilingual names; other layouts require manual verification.
        var organisations = lines.Where(l => l.Top < .35 && l.Left < .5 && Organisation().IsMatch(l.Text) && !Addressee().IsMatch(l.Text));
        if (autoFill) organisations = organisations.Where(l => Organisation().Match(l.Text).Index == 0);
        var sender = quotedHeader.Length > 1 || (autoFill && quotedHeader.Any(header => header.Pairs > 1)) ? null
            : autoFill ? Pick(quotedHeader.Select(header => header.Right).Concat(organisations).Concat(AgencyHeadings(lines)))
            : quotedHeader.FirstOrDefault().Right ?? organisations.FirstOrDefault();
        var title = Pick(lines.Where(l => l.Top < .65 && l.Left < .5 && (Subject().IsMatch(l.Text) ||
            autoFill && l.Top < .5 && (DocumentHeading().IsMatch(l.Text) && IsCentered(l) || Invitation().IsMatch(l.Text)))));
        var titleText = title?.Text;
        var titleHasUnreadLine = false;
        if (title is not null)
        {
            // shortcut: at most two aligned continuation lines; arbitrary layouts require manual correction in the preview.
            const double maxContinuationHeight = .05;
            static double MaxGap(PdfTextLine line) => Math.Max(.025, line.Height * 1.8);
            var previous = title;
            var joined = 0;
            var following = lines.Where(l => l.Top > title.Top);
            if (autoFill)
                following = following.Where(l => DocumentHeading().IsMatch(title.Text) ? IsCentered(l) : Math.Abs(l.Left - title.Left) <= .04);
            foreach (var line in following.Take(2))
            {
                if ((!autoFill && Math.Abs(line.Left - title.Left) > .04) || line.Top - previous.Top > MaxGap(previous) ||
                    Salutation().IsMatch(line.Text) || line.Text.Contains('№') || titleText!.Length + line.Text.Length >= 500 ||
                    (autoFill && (line.Height > maxContinuationHeight || BodyStart().IsMatch(line.Text) ||
                        DocumentHeading().IsMatch(title.Text) && !HeadingDetail().IsMatch(line.Text)))) break;
                // An earlier, taller continuation might have been cut off even though this one is visible.
                if (completeThrough < 1 && line.Top + maxContinuationHeight >= completeThrough)
                {
                    titleText = null;
                    break;
                }
                if (autoFill && Subject().IsMatch(title.Text) &&
                    (blocks.Any(weak => weak.Confidence < .80 && weak.Text.Trim().Length > 2 &&
                        Math.Abs(weak.Left - title.Left) <= .04 &&
                        Math.Min(weak.Left + weak.Width, Math.Min(previous.Left + previous.Width, line.Left + line.Width)) -
                            Math.Max(weak.Left, Math.Min(previous.Left, line.Left)) >= weak.Width / 2 &&
                        weak.Top + weak.Height / 2 > previous.Top + previous.Height * .75 &&
                        weak.Top + weak.Height / 2 < line.Top + line.Height * .25) ||
                    unreadBetween?.Invoke(previous, line) == true))
                {
                    titleHasUnreadLine = true;
                    titleText = null;
                    break;
                }
                titleText += " " + line.Text;
                previous = line;
                joined++;
            }
            // Do not offer a title if its next eligible line could fall outside the crop.
            if (completeThrough < 1 && joined < 2 &&
                previous.Top + MaxGap(previous) + maxContinuationHeight >= completeThrough)
                titleText = null;
        }

        DateOnly? date = null;
        string? number = null;
        if (allowTextRequisites && !autoFill)
        {
            var candidates = lines.Where(l => PdfTextSelection.HasBounds(l) && l.Top < .45 && !Reply().IsMatch(l.Text))
                .Select(l => Requisites().Match(l.Text)).Where(m => m.Success).ToArray();
            if (candidates.Length == 1 && DateOnly.TryParseExact(candidates[0].Groups[1].Value, "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                date = parsed;
                number = candidates[0].Groups[2].Value;
            }
        }
        return new(sender?.Text, titleText, date, number) { TitleHasUnreadLine = titleHasUnreadLine };
    }

    private static bool IsCentered(PdfTextLine line) => Math.Abs(line.Left + line.Width / 2 - .5) < .10;

    private static IEnumerable<PdfTextLine> AgencyHeadings(PdfTextLine[] lines)
    {
        // shortcut: recognize only these corroborated bilingual letterheads; an isolated right-column name may be the addressee.
        const string administration = "УПРАВЛЕНИЕ ДЕЛАМИ";
        const string president = "ПРЕЗИДЕНТА";
        const string country = "РЕСПУБЛИКИ БЕЛАРУСЬ";
        foreach (var first in lines.Where(l => l.Top < .14 && l.Left >= .5 &&
            l.Text is "МИНИСТЕРСТВО" or administration or administration + " " + president))
        {
            var ministry = first.Text == "МИНИСТЕРСТВО";
            var combined = first.Text == administration + " " + president;
            var middle = ministry ? "АРХИТЕКТУРЫ И СТРОИТЕЛЬСТВА" : president;
            static bool BelarusianPresident(string text) => text.StartsWith("ПРЭЗ", StringComparison.Ordinal) && text.EndsWith("НТА", StringComparison.Ordinal);
            static bool BelarusianCountry(string text) => text.StartsWith("РЭСПУБЛ", StringComparison.Ordinal) && text.EndsWith(" БЕЛАРУСЬ", StringComparison.Ordinal);
            bool Paired(PdfTextLine right, Func<string, bool> matches) => lines.Any(l => l.Left < .5 &&
                l.Left + l.Width <= .53 && Math.Abs(l.Top - right.Top) < .018 && matches(l.Text));
            if (!Paired(first, text => ministry
                    ? text.EndsWith("СТЭРСТВА", StringComparison.Ordinal) && text.StartsWith('М')
                    : text.StartsWith('К') && text.Contains("ЎН", StringComparison.Ordinal) &&
                        text.Contains(" СПРАВАМ", StringComparison.Ordinal) &&
                        (!combined || BelarusianPresident(text[(text.LastIndexOf(' ') + 1)..])))) continue;
            var right = lines.Where(l => l.Left >= .5 && l.Top > first.Top && l.Top < first.Top + .075).Take(2).ToArray();
            if (combined)
            {
                if (right is [var last, ..] && last.Text == country && Paired(last, BelarusianCountry))
                    foreach (var name in SubordinateNames(lines, last)) yield return name;
                continue;
            }
            if (right is not [var second, var third] || second.Text != middle || third.Text != country ||
                !Paired(third, BelarusianCountry)) continue;
            var middlePaired = Paired(second, text => ministry
                ? text.StartsWith("АРХ", StringComparison.Ordinal) && text.Contains(" БУДА", StringComparison.Ordinal)
                : BelarusianPresident(text));
            // A subordinate institution below the agency is the actual sender, not the agency.
            var below = lines.Where(l => l.Top > third.Top && l.Top < .23).ToArray();
            if (below.Any(l => QuotedName().IsMatch(l.Text) || SubordinateHeading().IsMatch(l.Text) ||
                !middlePaired && NestedQuotedName().IsMatch(l.Text)))
            {
                if (middlePaired)
                    foreach (var name in SubordinateNames(lines, third)) yield return name;
                continue;
            }
            if (!middlePaired)
            {
                if (ministry) continue;
                // Only one aligned contact per column can stand in for the missing Belarusian middle row.
                var emails = below.Where(l => l.Top < third.Top + .09 && (l.Left >= .5 || l.Left + l.Width <= .53))
                    .SelectMany(l => EmailAddress().Matches(l.Text).Select(match => (Line: l, match.Value)))
                    .Take(3).ToArray();
                if (emails is not [var a, var b] || (a.Line.Left < .5) == (b.Line.Left < .5) ||
                    Math.Abs(a.Line.Top - b.Line.Top) >= .018 ||
                    !a.Value.Equals(b.Value, StringComparison.OrdinalIgnoreCase)) continue;
            }
            yield return first with { Text = $"{first.Text} {second.Text} {third.Text}" };
        }
    }

    private static IEnumerable<PdfTextLine> SubordinateNames(PdfTextLine[] lines, PdfTextLine country)
    {
        // shortcut: only a two-column state institution block directly under a known parent can corroborate nested quotes.
        var band = lines.Where(l => l.Top > country.Top && l.Top < Math.Min(.20, country.Top + .075)).ToArray();
        foreach (var right in band.Where(l => l.Left >= .5 && l.Text == "ГОСУДАРСТВЕННОЕ УЧРЕЖДЕНИЕ"))
        foreach (var left in band.Where(l => l.Left < .5 && l.Left + l.Width <= .53 && l.Text == "ДЗЯРЖАЎНАЯ ЎСТАНОВА" &&
            Math.Abs(l.Top - right.Top) < .018))
        foreach (var name in band.Where(l => l.Left >= .5 && Follows(l, right) && NestedQuotedName().IsMatch(l.Text)))
        {
            if (lines.Any(l => l.Left >= .5 && l.Top <= name.Top && (Addressee().IsMatch(l.Text) || RecipientOrApprovalLabel().IsMatch(l.Text))))
                continue;
            foreach (var translation in band.Where(l => l.Left < .5 && l.Left + l.Width <= .53 && Follows(l, left) &&
                Math.Abs(l.Top - name.Top) < .012 && NestedQuotedName().IsMatch(l.Text)))
                yield return name;
        }

        static bool Follows(PdfTextLine name, PdfTextLine designation) =>
            name.Top > designation.Top && name.Top - designation.Top <= .032 &&
            Math.Abs(name.Left + name.Width / 2 - designation.Left - designation.Width / 2) <= .045;
    }

    [GeneratedRegex(@"\s+", RegexOptions.NonBacktracking)] private static partial Regex Spaces();
    [GeneratedRegex(@"^[«<""\u201c][А-Яа-яЁёІіЎўA-Za-z][^«»<>""\u201c\u201d]{2,100}[»>""\u201d]$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex QuotedName();
    [GeneratedRegex(@"^«\p{L}[^«»<>""“”]{1,60}«\p{L}[^«»<>""“”]{1,60}»»?$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex NestedQuotedName();
    [GeneratedRegex(@"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex EmailAddress();
    [GeneratedRegex(@"\b(?:ООО|ОАО|ЗАО|ПАО|УП|ГУ|ГБУ|МИНИСТЕРСТВО|КОМИТЕТ|УПРАВЛЕНИЕ|АДМИНИСТРАЦИЯ|ОБЩЕСТВО|ПРЕДПРИЯТИЕ|ПАЛАТА|ОРГАНИЗАЦИЯ)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex Organisation();
    [GeneratedRegex(@"(?:Директору|Руководителю|Председателю|Начальнику|Уважаем|Кому:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex Addressee();
    [GeneratedRegex(@"^(?:УТВЕРЖДАЮ\b|Кому\s*:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex RecipientOrApprovalLabel();
    [GeneratedRegex(@"^(?:О|Об|Касательно)\s+[А-Яа-яЁё]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex Subject();
    [GeneratedRegex(@"^(?:ТЕХНИЧЕСКОЕ ЗАДАНИЕ|ПОВЕСТКА(?: ДНЯ)?|ПЛАН МЕРОПРИЯТИЙ)$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex DocumentHeading();
    [GeneratedRegex(@"^Приглашение к участию\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex Invitation();
    [GeneratedRegex(@"^(?:на закупку|семинара|по)\s", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)] private static partial Regex HeadingDetail();
    [GeneratedRegex(@"^(?:\d+[.)]\s|На основании\b|Приглашаем\b|Руководителям?\b|Директору\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex BodyStart();
    [GeneratedRegex(@"^(?:ГОСУДАРСТВЕННОЕ|РЕСПУБЛИКАНСКОЕ|ДЗЯРЖАЎНАЯ)\s", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex SubordinateHeading();
    [GeneratedRegex(@"^(?:Уважаем|Добрый|Здравствуйте|Сообщаем|Направляем|Просим|В соответствии)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex Salutation();
    [GeneratedRegex(@"(?:на\s+(?:ваш|№)|вх\.|входящ|ответ|от\s+\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex Reply();
    [GeneratedRegex(@"^(?:Исх\.?:?\s*)?(\d{2}\.\d{2}\.\d{4})\s*(?:г\.?\s*)?№\s*([0-9А-Яа-яA-Za-z][0-9А-Яа-яA-Za-z/\-]{0,99})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)] private static partial Regex Requisites();
}
