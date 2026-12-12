using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Journal.Client;
using Journal.Contracts;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Writer;

namespace Journal.Client.Tests;

public class PdfImportTests
{
    [Fact]
    public void Cancelled_pdf_import_keeps_existing_files_and_confirmed_import_adds_once()
    {
        using var data = new ClientDatabase();
        var editor = new DocumentEditorViewModel(data.Journal, null, []);
        var existing = TypedPdf();
        var selected = TypedPdf();
        editor.StageFile(existing);
        editor.ApplyPdfImport(selected, null);
        Assert.Single(editor.Attachments);
        Assert.Equal("", editor.Sender);
        editor.ApplyPdfImport(selected, new("Отправитель", "Тема"));
        editor.ApplyPdfImport(selected, new("Отправитель", "Тема"));
        Assert.Equal(2, editor.Attachments.Count);
        Assert.Equal("Отправитель", editor.Sender);
        Assert.Equal("Тема", editor.Title);
        editor.ApplyPdfImport(existing, null);
        Assert.Equal(2, editor.Attachments.Count);
    }

    [Fact]
    public async Task New_card_stages_multiple_files_without_duplicates_and_saves_them()
    {
        using var data = new ClientDatabase();
        var editor = new DocumentEditorViewModel(data.Journal, null, []);
        var first = TypedPdf();
        var second = TypedPdf();
        Assert.True(editor.CanAddFiles);
        editor.StageFile(first);
        editor.StageFile(first);
        editor.StageFile(second);
        Assert.Equal(2, editor.Attachments.Count);
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.NotNull(editor.Current);
        Assert.False(editor.IsDirty);
        Assert.Equal(2, (await data.Journal.GetDocument(editor.Current.Id)).Attachments.Count);
        Assert.Equal(2, editor.Attachments.Count);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Attaching_one_pdf_fills_only_sender_and_title_from_the_first_page(bool scan)
    {
        using var data = new ClientDatabase();
        var editor = new DocumentEditorViewModel(data.Journal, null, []);
        var pdf = scan ? await RasterPdf() : TypedPdf();
        try
        {
            await editor.AddNewCardFiles([pdf]);

            var attachment = Assert.Single(editor.Attachments);
            Assert.Equal(Path.GetFileName(pdf), attachment.FileName);
            Assert.Contains("ПРИМЕР", editor.Sender, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(scan ? "О согласовании проекта договора" : "О согласовании проекта", editor.Title);
            Assert.Null(editor.IncomingDate);
            Assert.Empty(editor.IncomingNumber);
            Assert.Null(editor.Current);
            Assert.Throws<IOException>(() => File.OpenWrite(pdf).Dispose());

            if (scan) Assert.True(editor.RemoveStagedFile(attachment));
            else
            {
                editor.Title = "";
                await editor.AddNewCardFiles([pdf]);
                Assert.Empty(editor.Title);
                Assert.Equal(attachment, Assert.Single(editor.Attachments));
                editor.Title = "О согласовании проекта";
                await editor.SaveCommand.ExecuteAsync(null);
                var saved = Assert.Single(editor.Current!.Attachments);
                var downloaded = NewPath();
                await data.Journal.Download(editor.Current.Id, saved.Id, downloaded);
                Assert.Equal(await File.ReadAllBytesAsync(pdf), await File.ReadAllBytesAsync(downloaded));
            }
            using var writable = File.OpenWrite(pdf);
        }
        finally { editor.ReleaseRecognizedFiles(); }
    }

    [Fact]
    public async Task Attaching_pdfs_preserves_manual_fields_and_keeps_unrecognized_or_batched_files()
    {
        using var data = new ClientDatabase();
        var editor = new DocumentEditorViewModel(data.Journal, null, []) { Sender = "Вручную" };
        var first = TypedPdf();
        var second = TypedPdf();
        await editor.AddNewCardFiles([first, second]);
        Assert.Equal(2, editor.Attachments.Count);
        Assert.Empty(editor.Title);

        var broken = NewPath();
        await File.WriteAllTextAsync(broken, "Synthetic invalid PDF");
        await editor.AddNewCardFiles([broken]);
        Assert.Equal(3, editor.Attachments.Count);
        Assert.Empty(editor.Title);
        Assert.Contains("Не удалось распознать PDF", editor.AutoFillNotice);

        try
        {
            await editor.AddNewCardFiles([first]);
            Assert.Equal(3, editor.Attachments.Count);
            Assert.Equal("Вручную", editor.Sender);
            Assert.Equal("О согласовании проекта", editor.Title);
        }
        finally { editor.ReleaseRecognizedFiles(); }

        var outgoing = new DocumentEditorViewModel(data.Journal, null, [], JournalKind.Outgoing);
        await outgoing.AddNewCardFiles([first]);
        Assert.Single(outgoing.Attachments);
        Assert.Empty(outgoing.Recipient);
        Assert.Empty(outgoing.Title);
    }

    [Fact]
    public async Task A_differently_spelled_path_cannot_supply_metadata_for_a_staged_pdf()
    {
        using var data = new ClientDatabase();
        var editor = new DocumentEditorViewModel(data.Journal, null, []);
        var source = TypedPdf();
        editor.StageFile(source);
        var alias = Path.Combine(Path.GetDirectoryName(source)!, Path.GetFileName(source).ToUpperInvariant());
        try
        {
            await editor.AddNewCardFiles([alias]);
            Assert.Equal(Path.GetFileName(source), Assert.Single(editor.Attachments).FileName);
            Assert.Empty(editor.Sender);
            Assert.Empty(editor.Title);
            Assert.Empty(editor.AutoFillNotice);
        }
        finally { editor.ReleaseRecognizedFiles(); }
    }

    private static PdfTextLine Line(string text, double top, double left = .1, double confidence = 1) => new(text, left, top, .02, confidence, .3);

    internal const string FourLineSubjectText = "О состоянии работы по рассмотрению обращений граждан за первый квартал текущего года";
    internal static PdfTextLine[] FourLineSubject() =>
    [
        OcrStrip("О состоянии работы по", .1, .35, .30),
        OcrStrip("рассмотрению обращений", .098, .372, .34),
        OcrStrip("граждан за первый квартал", .096, .394, .35),
        OcrStrip("текущего года", .094, .416, .18)
    ];

    private static PdfTextLine OcrStrip(string text, double left, double top, double width, double skew = .06)
    {
        Point[] points = [new(left, top), new(left + width, top + width * skew),
            new(left + width, top + width * skew + .024), new(left, top + .024)];
        var bounds = new Rect(new Point(points.Min(p => p.X), points.Min(p => p.Y)), new Point(points.Max(p => p.X), points.Max(p => p.Y)));
        return new(text, bounds.Left, bounds.Top, bounds.Height, Width: bounds.Width) { Outline = points };
    }

    [Theory]
    [InlineData(600, 800)] [InlineData(300, 400)] [InlineData(1800, 2400)]
    public void Selection_normalizes_reverse_drag_at_any_display_scale_and_clips_to_the_page(double width, double height)
    {
        var size = new Size(width, height);
        var area = PdfTextSelection.Normalize(new(width * .8, height * .6), new(width * .1, height * .2), size);
        Assert.Equal(.1, area.Left, 8); Assert.Equal(.2, area.Top, 8);
        Assert.Equal(.7, area.Width, 8); Assert.Equal(.4, area.Height, 8);
        Assert.Equal(new Rect(0, 0, .5, .5), PdfTextSelection.Normalize(new(-20, -20), new(width / 2, height / 2), size));
        Assert.True(PdfTextSelection.Normalize(new(-30, -30), new(-10, -10), size).IsEmpty);
        Assert.True(PdfTextSelection.Normalize(new(width + 10, height + 10), new(width + 30, height + 30), size).IsEmpty);
        Assert.True(PdfTextSelection.Normalize(new(10, 10), new(10, 10), size).IsEmpty);
        Assert.True(PdfTextSelection.Normalize(new(double.NaN, 10), new(20, 20), size).IsEmpty);
        Assert.True(PdfTextSelection.Normalize(new(10, 10), new(20, 20), new Size()).IsEmpty);
    }

    [Fact]
    public void Selection_reads_whole_lines_top_to_bottom_without_pulling_in_a_touched_column_or_word()
    {
        PdfTextLine[] lines = [new("Третья", .1, .20, .02, Width: .3), new("Первая", .1, .10, .02, Width: .25),
            new("Чужая колонка", .65, .10, .02, Width: .25), new("Вторая", .12, .15, .02, Width: .35)];
        Assert.Equal("Первая Вторая Третья", PdfTextSelection.Read(lines, new(.08, .08, .64, .16)));
        Assert.Empty(PdfTextSelection.Read(lines, new(.15, .09, .06, .04)));
        Assert.Empty(PdfTextSelection.Read(lines, new(1.1, .1, .2, .2)));
        Assert.Empty(PdfTextSelection.Read(lines, Rect.Empty));
        Assert.Empty(PdfTextSelection.Read(lines, new(0, 0, 1, .3)));
    }

    [Theory]
    [InlineData(300, 400)] [InlineData(600, 800)] [InlineData(1800, 2400)]
    public void Selection_reads_skewed_multiline_subject_at_any_scale_and_drag_direction_without_the_neighbouring_column(double width, double height)
    {
        var subject = FourLineSubject();
        PdfTextLine[] lines = [subject[3], new("Соседний адресат", .65, .30, .025, Width: .25), subject[1], subject[0], subject[2]];
        var frame = new Rect(.08, .28, .64, .21); // Touches the addressee's column, but does not contain its whole line.
        foreach (var (start, end) in new[] { (frame.TopLeft, frame.BottomRight), (frame.BottomRight, frame.TopLeft),
                     (frame.TopRight, frame.BottomLeft), (frame.BottomLeft, frame.TopRight) })
        {
            var area = PdfTextSelection.Normalize(new(start.X * width, start.Y * height), new(end.X * width, end.Y * height), new(width, height));
            Assert.Equal(FourLineSubjectText, PdfTextSelection.Read(lines, area));
        }
        Assert.Empty(PdfTextSelection.Read(lines, new(.08, .28, .85, .21)));
        Assert.Empty(PdfTextSelection.Read(lines, new(.15, .35, .06, .03)));
        Assert.Empty(PdfTextSelection.Read(subject.Select(l => l with { Outline = null }), frame));
        Assert.Empty(PdfTextSelection.Read(subject.Select((l, i) => i == 3 ? l with { Outline = null } : l), frame));
        Assert.Equal(FourLineSubjectText, PdfTextSelection.Read(subject.Select(l => l with { Outline = l.Outline!.Reverse().ToArray() }), frame));
    }

    [Fact]
    public void Selection_keeps_rejecting_overlapping_ocr_rows_and_side_by_side_columns()
    {
        var row = OcrStrip("Первая строка", .1, .35, .3);
        var overlap = OcrStrip("Перекрывающаяся строка", .1, .36, .3);
        var column = OcrStrip("Соседняя колонка", .39, .3674, .3);
        Assert.Empty(PdfTextSelection.Read([row, overlap], new(0, 0, 1, 1)));
        Assert.Empty(PdfTextSelection.Read([row, column], new(0, 0, 1, 1)));
        Assert.Empty(PdfTextSelection.Read([row, OcrStrip("Другая колонка выше", .65, .30, .25)], new(0, 0, 1, 1)));
        var wide = OcrStrip("Длинная первая строка", .1, .35, .6, skew: .12);
        var next = OcrStrip("Следующая строка", .1, .38, .4, skew: .12);
        var duplicate = OcrStrip("Перекрывающийся блок", .4, .386, .2, skew: .12);
        Assert.Equal("Длинная первая строка Следующая строка", PdfTextSelection.Read([wide, next], new(0, 0, 1, 1)));
        // Top-sorting puts 'next' between the overlapping blocks: checking only adjacent boxes would miss the ambiguity.
        Assert.Empty(PdfTextSelection.Read([wide, next, duplicate], new(0, 0, 1, 1)));
    }

    [Fact]
    public void Selection_orders_skewed_rows_at_the_shared_column_not_by_the_highest_corner_of_a_long_line()
    {
        var upper = OcrStrip("Верхняя", .1, .35, .08, skew: -.12);
        var lower = OcrStrip("Нижняя длинная строка", .1, .375, .6, skew: -.12);
        Assert.True(lower.Top < upper.Top);
        Assert.Equal("Верхняя Нижняя длинная строка", PdfTextSelection.Read([lower, upper], new(0, 0, 1, 1)));
    }

    [Fact]
    public void Selection_rejects_invalid_ocr_quadrilaterals_even_when_the_rectangular_bounds_are_valid()
    {
        var valid = OcrStrip("Строка", .1, .35, .3);
        Assert.True(PdfTextSelection.HasBounds(valid));
        var points = valid.Outline!;
        Point[][] invalid = [[], points[..3], [.. points, points[0]],
            [points[0], points[2], points[1], points[3]],
            [points[0], points[1], points[2], points[2]],
            [points[0], points[1], points[2], new(.3, .372)],
            [points[0], points[1], points[2], new(double.NaN, .37)],
            [points[0], points[1], points[2], new(.1, double.PositiveInfinity)],
            [points[0], points[1], points[2], new(-.1, .37)]];
        foreach (var outline in invalid)
        {
            var line = valid with { Outline = outline };
            Assert.False(PdfTextSelection.HasBounds(line));
            Assert.Empty(PdfTextSelection.Read([line], new(0, 0, 1, 1)));
        }
        Assert.False(PdfTextSelection.HasBounds(valid with { Width = valid.Width / 2 }));
        var collinear = new PdfTextLine("Вырожденная рамка", 0, 0, 1, Width: 1)
            { Outline = [new(0, 0), new(.25, .25), new(.5, .5), new(1, 1)] };
        Assert.False(PdfTextSelection.HasBounds(collinear));
    }

    [Fact]
    public void Selection_refuses_overlapping_lines_columns_and_unknown_or_invalid_geometry()
    {
        Assert.Empty(PdfTextSelection.Read([new("Левая", .1, .1, .03, Width: .4), new("Правая", .4, .11, .03, Width: .4)], new(0, 0, 1, 1)));
        Assert.Empty(PdfTextSelection.Read([new("Верхняя", .1, .1, .03, Width: .4), new("Нижняя", .1, .11, .03, Width: .4)], new(0, 0, 1, 1)));
        var oldCall = new PdfTextLine("Без ширины", .1, .1, .02, .75);
        Assert.Equal(.75, oldCall.Confidence); Assert.Equal(0, oldCall.Width);
        Assert.Empty(PdfTextSelection.Read([oldCall, new("NaN", double.NaN, .1, .02, Width: .3),
            new("Вне страницы", -.1, .1, .02, Width: .3), new("Неверная ширина", .1, .1, .02, Width: -1)], new(0, 0, 1, 1)));
    }

    [Fact]
    public void Paired_bilingual_header_prefers_specific_right_name_and_joins_subject_lines()
    {
        var result = PdfSuggestionParser.Suggest([
            Line("МИНИСТЕРСТВО ЛЕСНОГО ХОЗЯЙСТВА", .04),
            Line("«ПРИМЕР ЛЯСГАС»", .12, .22), Line("<ПРИМЕР ЛЕСХОЗ>", .121, .67),
            Line("Руководителю", .28, .57), Line("О предоставлении информации о", .32, .14),
            Line("ценах на товары (работы, услуги)", .339, .14), Line("В соответствии с требованиями", .38, .18)], false);
        Assert.Equal("<ПРИМЕР ЛЕСХОЗ>", result.Sender);
        Assert.Equal("О предоставлении информации о ценах на товары (работы, услуги)", result.Title);
    }

    [Fact]
    public void Multiple_paired_names_are_not_guessed()
    {
        var result = PdfSuggestionParser.Suggest([
            Line("«ПЕРШЫ»", .1, .2), Line("«ПЕРВЫЙ»", .1, .7),
            Line("«ДРУГІ»", .13, .2), Line("«ВТОРОЙ»", .13, .7)], false);
        Assert.Null(result.Sender);
    }

    [Fact]
    public void Automatic_fill_skips_competing_candidates_but_not_independent_fields()
    {
        PdfTextLine[] lines = [Line("ООО «ПРИМЕР»", .06), Line("ОАО «ДРУГОЙ»", .1),
            Line("О согласовании", .35), Line("О предоставлении информации", .55)];
        Assert.Equal(new PdfSuggestions(), PdfSuggestionParser.Suggest(lines, false, autoFill: true));
        Assert.Equal("О согласовании", PdfSuggestionParser.Suggest(lines[..3], false, autoFill: true).Title);
        Assert.Equal("ООО «ПРИМЕР»", PdfSuggestionParser.Suggest([lines[0], lines[2], lines[3]], false, autoFill: true).Sender);
        Assert.Equal("ООО «ПРИМЕР»", PdfSuggestionParser.Suggest(lines, false).Sender);
    }

    [Fact]
    public void Automatic_fill_does_not_prefer_a_paired_heading_over_another_sender()
    {
        PdfTextLine[] headings = [Line("«ПЕРШЫ»", .1, .2), Line("«ПЕРВЫЙ»", .1, .65),
            Line("ООО «ДРУГОЙ»", .22)];
        Assert.Equal("«ПЕРВЫЙ»", PdfSuggestionParser.Suggest(headings[..2], false, autoFill: true).Sender);
        Assert.Null(PdfSuggestionParser.Suggest(headings, false, autoFill: true).Sender);
        Assert.Equal("«ПЕРВЫЙ»", PdfSuggestionParser.Suggest(headings, false).Sender);
        PdfTextLine[] twoPairs = [headings[0], headings[1], Line("«ДРУГІ»", .109, .25)];
        Assert.Null(PdfSuggestionParser.Suggest(twoPairs, false, autoFill: true).Sender);
        Assert.Equal("«ПЕРВЫЙ»", PdfSuggestionParser.Suggest(twoPairs, false).Sender);
    }

    [Fact]
    public void Automatic_fill_requires_a_complete_bilingual_agency_and_excludes_a_parent_agency()
    {
        PdfTextLine[] heading = [
            Line("МІНІСТЭРСТВА", .05, .18), Line("МИНИСТЕРСТВО", .051, .63),
            Line("АРХІТЭКТУРЫ І БУДАЎНІЦТВА", .07, .12), Line("АРХИТЕКТУРЫ И СТРОИТЕЛЬСТВА", .071, .57),
            Line("РЭСПУБЛІКІ БЕЛАРУСЬ", .09, .16), Line("РЕСПУБЛИКИ БЕЛАРУСЬ", .09, .60)
        ];
        Assert.Equal("МИНИСТЕРСТВО АРХИТЕКТУРЫ И СТРОИТЕЛЬСТВА РЕСПУБЛИКИ БЕЛАРУСЬ",
            PdfSuggestionParser.Suggest(heading, false, autoFill: true).Sender);
        Assert.Null(PdfSuggestionParser.Suggest(heading.Where(l => l.Left > .5), false, autoFill: true).Sender);
        Assert.Null(PdfSuggestionParser.Suggest(heading[..^1], false, autoFill: true).Sender);
        Assert.Null(PdfSuggestionParser.Suggest(heading.Where((_, i) => i != 2), false, autoFill: true).Sender);
        Assert.Equal("МИНИСТЕРСТВО АРХИТЕКТУРЫ И СТРОИТЕЛЬСТВА РЕСПУБЛИКИ БЕЛАРУСЬ",
            PdfSuggestionParser.Suggest([.. heading, Line("«ДИРЕКЦИЯ «ПРИМЕР»", .15, .65)], false, autoFill: true).Sender);

        PdfTextLine[] subordinate = [.. heading, Line("ДЗЯРЖАЎНАЯ ЎСТАНОВА", .12, .14),
            Line("ГОСУДАРСТВЕННОЕ УЧРЕЖДЕНИЕ", .12, .60), Line("«ПРЫКЛАД»", .15, .20), Line("«ПРИМЕР»", .15, .65)];
        Assert.Equal("«ПРИМЕР»", PdfSuggestionParser.Suggest(subordinate, false, autoFill: true).Sender);
    }

    [Fact]
    public void Automatic_sender_uses_matching_contacts_to_confirm_a_partial_bilingual_heading()
    {
        PdfTextLine[] rows = [
            Line("КІРАЎНІЦТВА СПРАВАМІ", .05, .16), Line("УПРАВЛЕНИЕ ДЕЛАМИ", .052, .65),
            Line("ПРЕЗИДЕНТА", .072, .70),
            Line("РЭСПУБЛІКІ БЕЛАРУСЬ", .088, .17), Line("РЕСПУБЛИКИ БЕЛАРУСЬ", .09, .64),
            Line("E-mail: office@example.org", .145, .22), Line("office@EXAMPLE.ORG", .146, .70)
        ];
        string? Sender(IEnumerable<PdfTextLine> input) => PdfSuggestionParser.Suggest(input, false, autoFill: true).Sender;
        Assert.Equal("УПРАВЛЕНИЕ ДЕЛАМИ ПРЕЗИДЕНТА РЕСПУБЛИКИ БЕЛАРУСЬ", Sender(rows));
        Assert.Null(Sender(rows[..^1]));
        Assert.Null(Sender([.. rows[..^1], rows[^1] with { Text = "other@example.org" }]));
        Assert.Null(Sender([.. rows[..^1], rows[^1] with { Confidence = .79 }]));
        Assert.Null(Sender([.. rows[..^2], rows[^2] with { Top = .130 }, rows[^1], Line("other@example.org", .146, .22)]));
        Assert.Null(Sender([.. rows, Line("office@example.org", .15, .65)]));
        Assert.Null(Sender([.. rows[..^1], rows[^1] with { Text = "office@example.org; other@example.org" }]));
        Assert.Null(Sender([.. rows[..^1], rows[^1] with { Top = .17 }]));
        Assert.Null(Sender(rows.Where(l => l.Left >= .5)));
        Assert.Null(Sender([.. rows, Line("ГОСУДАРСТВЕННОЕ УЧРЕЖДЕНИЕ", .107, .62)]));
        Assert.Null(Sender([.. rows, Line("«ДИРЕКЦИЯ «ПРИМЕР»", .13, .65)]));
        Assert.Null(Sender([.. rows, Line("ООО «ДРУГОЙ»", .22)]));
        Assert.Null(PdfSuggestionParser.Suggest(rows, false).Sender);
    }

    [Fact]
    public void Automatic_sender_reads_nested_name_only_in_a_corroborated_subordinate_block()
    {
        const string name = "«ДИРЕКЦИЯ КОМПЛЕКСА «ПРИМЕР»";
        PdfTextLine[] rows = [
            Line("КІРАЎНІЦТВА СПРАВАМІ ПРЭЗІДЭНТА", .055, .13),
            Line("УПРАВЛЕНИЕ ДЕЛАМИ ПРЕЗИДЕНТА", .06, .63),
            Line("РЭСПУБЛІКІ БЕЛАРУСЬ", .071, .18), Line("РЕСПУБЛИКИ БЕЛАРУСЬ", .073, .67),
            Line("ДЗЯРЖАЎНАЯ ЎСТАНОВА", .095, .125), Line("ГОСУДАРСТВЕННОЕ УЧРЕЖДЕНИЕ", .099, .60),
            Line("«ДЫРЭКЦЫЯ КОМПЛЕКСУ«ПРЫКЛАД»", .112, .14), Line(name, .115, .65) with { Width = .24 }
        ];
        string? Sender(IEnumerable<PdfTextLine> input) => PdfSuggestionParser.Suggest(input, false, autoFill: true).Sender;
        Assert.Equal(name, Sender(rows));
        Assert.Null(Sender(rows[4..])); // A nested name alone is not evidence that the block is a letterhead.
        Assert.Null(Sender(rows.Where((_, i) => i != 4)));
        Assert.Null(Sender([.. rows[..^1], rows[^1] with { Text = name[..^1] }]));
        Assert.Null(Sender([.. rows[..^1], rows[^1] with { Width = 0 }]));
        Assert.Null(Sender([.. rows, Line("Кому:", .087, .66)]));
        Assert.Null(Sender([.. rows, Line("Кому :", .108, .66)]));
        Assert.Null(Sender([.. rows, Line("УТВЕРЖДАЮ", .087, .66)]));
        Assert.Null(Sender([.. rows, rows[^1] with { Text = "«ДИРЕКЦИЯ КОМПЛЕКСА «ДРУГОЙ»", Top = .12 }]));
        Assert.Null(Sender([.. rows, Line("ООО «ДРУГОЙ»", .22)]));
        Assert.Null(PdfSuggestionParser.Suggest(rows, false).Sender);
    }

    [Fact]
    public void Automatic_fill_reads_a_centered_heading_but_leaves_approval_and_body_out()
    {
        PdfTextLine[] lines = [Line("УТВЕРЖДАЮ", .08, .62), Line("ОАО «ПРИМЕР»", .1, .59),
            Line("ТЕХНИЧЕСКОЕ ЗАДАНИЕ", .30, .35), Line("на закупку оборудования", .322, .32),
            Line("1. Наименование предмета закупки", .347, .2) with { Width = .60 }];
        var automatic = PdfSuggestionParser.Suggest(lines, false, autoFill: true);
        Assert.Equal("ТЕХНИЧЕСКОЕ ЗАДАНИЕ на закупку оборудования", automatic.Title);
        Assert.Null(automatic.Sender);
        Assert.Null(PdfSuggestionParser.Suggest(lines, false).Title);
        Assert.Null(PdfSuggestionParser.Suggest([lines[2] with { Left = .05 }], false, autoFill: true).Title);
        Assert.Null(PdfSuggestionParser.Suggest([.. lines, Line("О закупке", .42)], false, autoFill: true).Title);
    }

    [Fact]
    public void Automatic_subject_skips_an_unrelated_column_but_not_a_gap_or_body_start()
    {
        PdfTextLine[] lines = [Line("О согласовании", .30), Line("Начальнику отдела", .31, .60),
            Line("проекта договора", .32), Line("На основании решения комиссии", .34), Line("другие сведения", .40)];
        Assert.Equal("О согласовании проекта договора", PdfSuggestionParser.Suggest(lines, false, autoFill: true).Title);
        Assert.Equal("О согласовании", PdfSuggestionParser.Suggest([lines[0], lines[^1]], false, autoFill: true).Title);
    }

    [Fact]
    public void Automatic_subject_does_not_skip_an_uncertain_middle_line()
    {
        PdfTextLine[] lines = [Line("ООО «ПРИМЕР»", .10), Line("О согласовании", .436),
            Line("условий нового", .453, confidence: .79), Line("договора поставки", .469)];
        var automatic = PdfSuggestionParser.Suggest(lines, false, autoFill: true);
        Assert.Null(automatic.Title);
        Assert.True(automatic.TitleHasUnreadLine);
        Assert.Equal("ООО «ПРИМЕР»", automatic.Sender);
        Assert.False(PdfImport.NeedsFullPass(automatic, needSender: false, needTitle: true));
        Assert.False(PdfImport.NeedsFullPass(automatic, needSender: true, needTitle: true));
        Assert.True(PdfImport.NeedsFullPass(automatic with { Sender = null }, needSender: true, needTitle: true));
        Assert.True(PdfImport.NeedsFullPass(new PdfSuggestions(), needSender: false, needTitle: true));
        Assert.Equal("О согласовании договора поставки", PdfSuggestionParser.Suggest(lines, false).Title);
        Assert.Equal("О согласовании договора поставки", PdfSuggestionParser.Suggest(
            [lines[1], lines[2] with { Left = .55 }, lines[3]], false, autoFill: true).Title);
        Assert.Equal("О согласовании договора поставки", PdfSuggestionParser.Suggest(
            [lines[1], lines[2] with { Left = .066, Width = .022 }, lines[3]], false, autoFill: true).Title);
        Assert.Null(PdfSuggestionParser.Suggest([lines[1], lines[2] with { Left = .10, Width = .03 },
            lines[3] with { Left = .139 }], false, autoFill: true).Title);
        Assert.Equal("О согласовании условий нового договора поставки", PdfSuggestionParser.Suggest(
            [lines[1], lines[2] with { Confidence = .80 }, lines[3]], false, autoFill: true).Title);
    }

    [Fact]
    public void Automatic_subject_does_not_join_across_unrecognized_ink_on_the_visible_page()
    {
        using var page = new SKBitmap(800, 1200);
        using var canvas = new SKCanvas(page);
        using var ink = new SKPaint { Color = SKColors.Black };
        canvas.Clear(SKColors.White);
        PdfTextLine[] lines = [Line("О согласовании", .4357, .1367) with { Height = .025, Width = .257 },
            Line("договора поставки", .4700, .1381) with { Height = .023, Width = .2386 }];
        string? AutoTitle(PdfTextLine[] subject) => PdfSuggestionParser.Suggest(subject, false, autoFill: true,
            unreadBetween: (above, below) => PdfImport.HasInkBetween(page, above, below)).Title;
        canvas.DrawRect(480, 556, 200, 8, ink); // Unrelated column.
        canvas.DrawRect(112, 556, 192, 3, ink); // Isolated ruled line.
        Assert.Equal("О согласовании договора поставки", AutoTitle(lines));
        canvas.Clear(SKColors.White);
        for (var x = 112; x < 280; x += 16) canvas.DrawRect(x, 556, 10, 3, ink);
        Assert.Equal("О согласовании договора поставки", AutoTitle(lines));
        canvas.Clear(SKColors.White);
        for (var x = 112; x < 280; x += 16) canvas.DrawRect(x, 553, 6, 9, ink);
        Assert.Null(AutoTitle(lines));
        canvas.Clear(SKColors.White);
        for (var x = 110; x < 136; x += 8) canvas.DrawRect(x, 553, 6, 9, ink);
        Assert.Null(AutoTitle([lines[0], lines[1] with { Left = .175 }]));
        Assert.Null(AutoTitle([lines[0] with { Text = "О ТЭО", Width = .065 }, lines[1] with { Left = .175 }]));
    }

    [Fact]
    public void Automatic_subject_near_the_crop_edge_requires_the_full_page()
    {
        PdfTextLine[] lines = [Line("О согласовании", .64), Line("проекта договора", .67)];
        Assert.Null(PdfSuggestionParser.Suggest(lines[..1], false, autoFill: true, completeThrough: .668).Title);
        Assert.Equal("О согласовании проекта договора", PdfSuggestionParser.Suggest(lines, false, autoFill: true).Title);
        Assert.Equal("О согласовании", PdfSuggestionParser.Suggest([lines[0] with { Top = .40 }],
            false, autoFill: true, completeThrough: .668).Title);
    }

    [Fact]
    public void Automatic_subject_cannot_join_visible_lines_across_a_cut_off_middle_line()
    {
        const double cutoff = .668;
        PdfTextLine[] lines = [Line("О согласовании", .60), Line("условий", .620) with { Height = .018 },
            Line("проекта договора", .635) with { Height = .04 }, Line("для подрядчика", .650) with { Height = .015 }];
        var visible = lines.Where(l => l.Top + l.Height < cutoff);
        Assert.Equal(3, visible.Count());
        Assert.Null(PdfSuggestionParser.Suggest(visible, false, autoFill: true, completeThrough: cutoff).Title);
        const string full = "О согласовании условий проекта договора";
        Assert.Equal(full, PdfSuggestionParser.Suggest(lines, false, autoFill: true).Title);
        Assert.Equal(full, PdfSuggestionParser.Suggest(lines.Select(l => l with { Top = l.Top - .1 }),
            false, autoFill: true, completeThrough: cutoff).Title);
    }

    [Fact]
    public void Suggestions_use_header_and_aligned_subject_but_not_recipient_or_salutation()
    {
        var result = PdfSuggestionParser.Suggest([
            Line("Директору ООО «АДРЕСАТ»", .04, .6), Line("ООО «ПРИМЕР»", .06),
            Line("12.11.2026 № ИСХ-104/2", .25), Line("О согласовании", .35),
            Line("проекта договора", .375), Line("Уважаемый коллега!", .4)], true);
        Assert.Equal("ООО «ПРИМЕР»", result.Sender);
        Assert.Equal("О согласовании проекта договора", result.Title);
        Assert.Equal(new DateOnly(2026, 11, 12), result.IncomingDate);
        Assert.Equal("ИСХ-104/2", result.IncomingNumber);
    }

    [Theory]
    [InlineData("На № 104 от 12.11.2026")]
    [InlineData("31.02.2026 № 104")]
    [InlineData("12.11.26 № 104")]
    [InlineData("12.11.2026 № 104 и 105")]
    public void Ambiguous_invalid_or_reply_requisites_are_not_suggested(string text)
    {
        var result = PdfSuggestionParser.Suggest([Line(text, .2)], true);
        Assert.Null(result.IncomingDate); Assert.Null(result.IncomingNumber);
    }

    [Fact]
    public void Even_high_confidence_ocr_does_not_claim_dates_or_numbers_are_printed()
    {
        var lines = new[] { Line("12.11.2026 № 104", .2) };
        Assert.Null(PdfSuggestionParser.Suggest(lines, false).IncomingDate);
        Assert.Null(PdfSuggestionParser.Suggest(lines, false).IncomingNumber);
        Assert.Null(PdfSuggestionParser.Suggest([.. lines, Line("11.11.2026 № 105", .25)], true).IncomingNumber);
        var uncertain = PdfSuggestionParser.Suggest([Line("ООО «ПРИМЕР»", .1, confidence: .79), Line("О согласовании", .4, confidence: .6)], false);
        Assert.Null(uncertain.Sender); Assert.Null(uncertain.Title);
    }

    [Theory]
    [InlineData(.1, .2, 0, .02)] [InlineData(.1, .2, .3, 0)]
    [InlineData(.1, .2, -.3, .02)] [InlineData(.1, .2, .3, -.02)]
    [InlineData(-.1, .2, .3, .02)] [InlineData(.1, -.02, .3, .02)]
    [InlineData(1.1, .2, .3, .02)] [InlineData(.9, .2, .3, .02)]
    [InlineData(.1, .44, .3, .57)]
    [InlineData(double.NaN, .2, .3, .02)] [InlineData(.1, double.NaN, .3, .02)]
    [InlineData(.1, .2, double.NaN, .02)] [InlineData(.1, .2, .3, double.NaN)]
    [InlineData(double.NegativeInfinity, .2, .3, .02)] [InlineData(.1, double.NegativeInfinity, .3, .02)]
    [InlineData(.1, .2, double.PositiveInfinity, .02)] [InlineData(.1, .2, .3, double.PositiveInfinity)]
    public void Requisites_and_selection_reject_missing_nonfinite_or_outside_bounds(double left, double top, double width, double height)
    {
        var line = new PdfTextLine("12.11.2026 № 104", left, top, height, Width: width);
        Assert.False(PdfTextSelection.HasBounds(line));
        var result = PdfSuggestionParser.Suggest([line], true);
        Assert.Null(result.IncomingDate); Assert.Null(result.IncomingNumber);
        Assert.Empty(PdfTextSelection.Read([line], new(0, 0, 1, 1)));
    }

    [Fact]
    public void Visible_requisites_remain_valid_when_an_invisible_candidate_or_an_old_widthless_line_exists()
    {
        var visible = new PdfTextLine("12.11.2026 № 104", 0, 0, .02, Width: 1);
        var hidden = Line("11.11.2026 № 105", -.1);
        var widthless = new PdfTextLine("10.11.2026 № 106", .1, .2, .02);
        var result = PdfSuggestionParser.Suggest([visible, hidden, widthless], true);
        Assert.Equal(new DateOnly(2026, 11, 12), result.IncomingDate); Assert.Equal("104", result.IncomingNumber);
        Assert.Null(PdfSuggestionParser.Suggest([widthless], true).IncomingNumber);
        Assert.Null(PdfSuggestionParser.Suggest([visible], false).IncomingDate);
        Assert.Null(PdfSuggestionParser.Suggest([visible], false).IncomingNumber);
    }

    [Theory]
    [InlineData(50, 860)] [InlineData(50, 840)] [InlineData(620, 650)]
    [InlineData(550, 650)] [InlineData(-20, 650)] [InlineData(50, -10)]
    public async Task Text_pdf_does_not_suggest_requisites_from_a_line_outside_the_visible_page(double x, double y)
    {
        var result = await PdfImport.ReadFirstPageAsync(TypedPdf(headerOnly: true, requisiteX: x, requisiteY: y));
        Assert.StartsWith("Текстовый слой", result.Source);
        Assert.Contains("12.11.2026", result.Text);
        Assert.All(result.Lines, l => Assert.False(PdfTextSelection.HasBounds(l)));
        Assert.Null(result.Suggestions.IncomingDate); Assert.Null(result.Suggestions.IncomingNumber);
    }

    [Theory]
    [InlineData(90)] [InlineData(180)] [InlineData(270)]
    public async Task Unverified_text_pdf_rotation_does_not_claim_requisite_geometry_is_visible(int rotation)
    {
        var result = await PdfImport.ReadFirstPageAsync(TypedPdf(headerOnly: true, rotation: rotation));
        Assert.StartsWith("Текстовый слой", result.Source); Assert.NotNull(result.PageImage);
        Assert.Null(result.Suggestions.IncomingDate); Assert.Null(result.Suggestions.IncomingNumber);
        Assert.False(result.CanSelectText);
    }

    [Fact]
    public async Task Text_pdf_reads_first_page_only_and_proposes_typed_header()
    {
        var path = TypedPdf();
        var original = await File.ReadAllBytesAsync(path);
        var result = await PdfImport.ReadFirstPageAsync(path);
        Assert.StartsWith("Текстовый слой", result.Source);
        Assert.Contains("ООО «ПРИМЕР»", result.Text);
        Assert.DoesNotContain("SECOND PAGE", result.Text);
        Assert.Equal("ООО «ПРИМЕР»", result.Suggestions.Sender);
        Assert.Equal("О согласовании проекта", result.Suggestions.Title);
        Assert.Equal(new DateOnly(2026, 11, 12), result.Suggestions.IncomingDate);
        Assert.Equal("104/2", result.Suggestions.IncomingNumber);
        Assert.NotNull(result.PageImage); Assert.True(result.PageImage.IsFrozen); Assert.True(result.CanSelectText);
        Assert.All(result.Lines, l => Assert.True(PdfTextSelection.HasBounds(l)));
        var sender = Assert.Single(result.Lines, l => l.Text == result.Suggestions.Sender);
        Assert.Equal(result.Suggestions.Sender, PdfTextSelection.Read(result.Lines, new(sender.Left, sender.Top, sender.Width, sender.Height)));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        var shortText = await PdfImport.ReadFirstPageAsync(TypedPdf(headerOnly: true));
        Assert.StartsWith("Текстовый слой", shortText.Source);
        Assert.Equal("104/2", shortText.Suggestions.IncomingNumber);
    }

    [Fact]
    public async Task Local_ocr_reads_a_synthetic_russian_scan_without_suggesting_its_date_or_number()
    {
        var path = await RasterPdf();
        var original = await File.ReadAllBytesAsync(path);
        var renders = 0;
        var result = await PdfImport.ReadFirstPageAsync(path, bytes => { renders++; return PdfImport.RenderFirstPageAsync(bytes); });
        Assert.Contains("RapidOCR", result.Source);
        Assert.Contains("согласовании", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(result.Suggestions.Sender); Assert.NotNull(result.Suggestions.Title);
        Assert.Equal("О согласовании проекта договора", result.Suggestions.Title);
        Assert.Null(result.Suggestions.IncomingDate); Assert.Null(result.Suggestions.IncomingNumber);
        Assert.Equal(1, renders);
        Assert.NotNull(result.PageImage); Assert.True(result.PageImage.IsFrozen); Assert.True(result.CanSelectText);
        Assert.InRange(result.PageImage.PixelHeight, 1, 3000);
        Assert.All(result.Lines, l => Assert.True(PdfTextSelection.HasBounds(l)));
        var subject = Assert.Single(result.Lines, l => l.Text.Contains("согласовании", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(subject.Text.Trim(), PdfTextSelection.Read(result.Lines, new(subject.Left, subject.Top, subject.Width, subject.Height)));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(0)] [InlineData(5)]
    public async Task Local_ocr_selects_a_four_line_subject_beside_an_addressee(double subjectAngle)
    {
        var path = await RasterPdf(multilineSubject: true, subjectAngle: subjectAngle);
        var original = await File.ReadAllBytesAsync(path);
        var result = await PdfImport.ReadFirstPageAsync(path);
        Assert.Contains("RapidOCR", result.Source); Assert.True(result.CanSelectText);
        Assert.Null(result.Suggestions.IncomingDate); Assert.Null(result.Suggestions.IncomingNumber);
        // The frame comes from the drawn fixture, including the scan's slight skew, not OCR bounds.
        var selected = PdfTextSelection.Read(result.Lines, new(80d / 1200, 570d / 1700, 550d / 1200, 220d / 1700));
        Assert.Contains("О состоянии работы по", selected, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("рассмотрению обращений", selected, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("граждан за первый квартал", selected, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("текущего года", selected, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Директору", selected, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("АДРЕСАТ", selected, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(true, false)] [InlineData(false, true)] [InlineData(true, true)]
    public async Task Local_ocr_selects_the_rendered_scan_with_cropbox_or_rotation_independently_of_pdfpig(bool cropped, bool rotated)
    {
        var path = await RasterPdf(cropped, rotated);
        var original = await File.ReadAllBytesAsync(path);
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(original))
        {
            var page = pdf.GetPage(1);
            Assert.Empty(page.Letters);
            Assert.Equal(rotated ? 90 : 0, page.Rotation.Value);
            if (cropped) Assert.NotEqual(page.MediaBox.Bounds, page.CropBox.Bounds);
        }
        var renders = 0;
        var result = await PdfImport.ReadFirstPageAsync(path, bytes => { renders++; return PdfImport.RenderFirstPageAsync(bytes); });
        Assert.Contains("RapidOCR", result.Source); Assert.Equal(1, renders);
        Assert.NotNull(result.PageImage); Assert.True(result.PageImage.IsFrozen); Assert.True(result.CanSelectText);
        Assert.Empty(result.PreviewNotice);
        Assert.All(result.Lines, l => Assert.True(PdfTextSelection.HasBounds(l)));
        Assert.Null(result.Suggestions.IncomingDate); Assert.Null(result.Suggestions.IncomingNumber);

        // Coordinates come from the drawn fixture and its visible crop, not from the OCR output.
        var width = cropped ? 1120d : 1200; var height = cropped ? 1610d : 1700;
        var left = cropped ? 40d : 0; var top = cropped ? 50d : 0;
        Assert.InRange(Math.Abs((double)result.PageImage.PixelWidth / result.PageImage.PixelHeight - width / height), 0, .001);
        var area = new Rect((80 - left) / width, (580 - top) / height, 900 / width, 110 / height);
        var selected = PdfTextSelection.Read(result.Lines, area);
        Assert.Contains("согласовании", selected, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("проекта договора", selected, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ПРИМЕР", selected, StringComparison.OrdinalIgnoreCase);
        var gray = new FormatConvertedBitmap(result.PageImage, PixelFormats.Gray8, null, 0);
        var pixelArea = new Int32Rect((int)(area.X * gray.PixelWidth), (int)(area.Y * gray.PixelHeight),
            (int)(area.Width * gray.PixelWidth), (int)(area.Height * gray.PixelHeight));
        var pixels = new byte[pixelArea.Width * pixelArea.Height];
        gray.CopyPixels(pixelArea, pixels, pixelArea.Width, 0);
        Assert.Contains(pixels, p => p < 100);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task A_render_failure_keeps_text_suggestions_and_blocks_without_exposing_parser_errors()
    {
        var renders = 0;
        var result = await PdfImport.ReadFirstPageAsync(TypedPdf(), _ =>
        {
            renders++;
            throw new InvalidOperationException("PRIVATE SENTINEL");
        });
        Assert.Equal(1, renders);
        Assert.StartsWith("Текстовый слой", result.Source);
        Assert.Equal("ООО «ПРИМЕР»", result.Suggestions.Sender);
        Assert.Equal(new DateOnly(2026, 11, 12), result.Suggestions.IncomingDate);
        Assert.Equal("104/2", result.Suggestions.IncomingNumber);
        Assert.NotEmpty(result.Lines); Assert.Null(result.PageImage); Assert.False(result.CanSelectText);
        Assert.Contains("вручную", result.PreviewNotice); Assert.DoesNotContain("PRIVATE SENTINEL", result.ToString());
    }

    [Theory]
    [InlineData("/Rotate 90", "1 0 0 1 80 650")]
    [InlineData("/Rotate 180", "1 0 0 1 80 650")]
    [InlineData("/Rotate 270", "1 0 0 1 80 650")]
    [InlineData("/CropBox [40 60 560 740]", "1 0 0 1 80 650")]
    [InlineData("", "0.956304756 0.292371705 -0.292371705 0.956304756 80 650")]
    public async Task Unverified_page_or_text_transforms_keep_the_preview_but_disable_selection(string pageOptions, string matrix)
    {
        var result = await PdfImport.ReadFirstPageAsync(GeometryPdf(pageOptions, matrix));
        Assert.StartsWith("Текстовый слой", result.Source);
        Assert.NotNull(result.PageImage); Assert.NotEmpty(result.Lines);
        Assert.False(result.CanSelectText); Assert.Contains("отключено", result.PreviewNotice);
    }

    [Fact]
    public async Task Applying_confirmed_suggestions_preserves_filled_fields_registration_content_and_multiple_attachments()
    {
        using var data = new ClientDatabase();
        var current = await data.Journal.Save(null, new DocumentWrite { Sender = "Введённый отправитель", Title = "Введённая тема", IncomingDate = new(2020, 1, 2), IncomingNumber = "Ручной номер", Content = "Не менять" });
        var editor = new DocumentEditorViewModel(data.Journal, current, []);
        foreach (var path in new[] { TypedPdf(), TypedPdf() })
        {
            await data.Journal.Upload(editor.Current!.Id, editor.Current.Version, path);
            editor.Apply(await data.Journal.GetDocument(current.Id));
        }
        var ids = editor.Attachments.Select(a => a.Id).ToArray();
        var proposal = new PdfSuggestions("Подсказка", "Тема из PDF", new(2026, 11, 12), "104");
        editor.ApplyPdfSuggestions(proposal);
        Assert.Equal("Введённый отправитель", editor.Sender); Assert.Equal("Введённая тема", editor.Title);
        Assert.Equal(new DateTime(2020, 1, 2), editor.IncomingDate); Assert.Equal("Ручной номер", editor.IncomingNumber);
        Assert.False(editor.IsDirty);
        editor.ApplyPdfSuggestions(proposal, replaceFilled: true);
        Assert.Equal("Подсказка", editor.Sender); Assert.Equal("Тема из PDF", editor.Title); Assert.True(editor.IsDirty);
        Assert.Equal(current.RegistrationDate.ToDateTime(TimeOnly.MinValue), editor.RegistrationDate);
        Assert.Equal(current.Number, editor.Current!.Number); Assert.Equal("Не менять", editor.Content);
        Assert.Equal(ids, editor.Attachments.Select(a => a.Id)); Assert.Equal(2, (await data.Journal.GetDocument(current.Id)).Attachments.Count);
        editor.IsBusy = true;
        editor.ApplyPdfSuggestions(new("Нельзя менять"), replaceFilled: true);
        Assert.Equal("Подсказка", editor.Sender);
    }

    [Fact]
    public async Task Empty_fields_can_be_filled_and_bad_or_oversized_pdf_fails_without_leaking_content()
    {
        using var data = new ClientDatabase();
        var editor = new DocumentEditorViewModel(data.Journal, null, []);
        editor.ApplyPdfSuggestions(new("Подсказка", "Тема", new(2026, 11, 12), "104"));
        Assert.Equal("Подсказка", editor.Sender); Assert.True(editor.IsDirty); Assert.Empty(editor.Attachments);
        var path = NewPath();
        await File.WriteAllTextAsync(path, "PRIVATE SENTINEL - not a PDF");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PdfImport.ReadFirstPageAsync(path));
        Assert.Contains("чтение структуры PDF", error.Message);
        Assert.DoesNotContain("PRIVATE SENTINEL", error.ToString());
        var large = NewPath();
        using (var stream = File.Create(large)) stream.SetLength(PdfImport.MaxBytes + 1);
        await Assert.ThrowsAsync<ArgumentException>(() => PdfImport.ReadFirstPageAsync(large));
    }

    [Fact]
    public async Task Locked_pdf_reports_the_lock_and_can_be_retried_after_the_writer_closes()
    {
        var path = TypedPdf();
        using (var scanner = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PdfImport.ReadFirstPageAsync(path));
            Assert.Contains("PDF занят другой программой", error.Message);
        }

        Assert.Contains("О согласовании проекта", (await PdfImport.ReadFirstPageAsync(path)).Text);
    }

    [Fact]
    public async Task Scan_render_failure_reports_the_stage_and_code_without_exposing_content()
    {
        var path = await RasterPdf();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PdfImport.ReadFirstPageAsync(path,
            _ => throw new System.Runtime.InteropServices.COMException("PRIVATE SENTINEL", unchecked((int)0x80004005))));
        Assert.Contains("отрисовка первой страницы (0x80004005)", error.Message);
        Assert.DoesNotContain("PRIVATE SENTINEL", error.ToString());
    }

    [Fact]
    public async Task Outgoing_shared_pdf_has_the_original_bytes_and_opens_after_copy()
    {
        using var data = new ClientDatabase();
        var journal = data.Journal;
        var parent = Path.Combine(Path.GetDirectoryName(journal.DatabasePath)!, "Общие копии");
        Directory.CreateDirectory(parent);
        await journal.SetRegisteredMailRoot(parent);
        var document = await journal.Save(null, new() { Kind = JournalKind.Outgoing, NomenclatureCode = "01", RegistrationDate = new(2026, 11, 29) });
        var source = TypedPdf();
        Assert.Null(await journal.Upload(document.Id, document.Version, source));
        document = await journal.GetDocument(document.Id);
        Assert.Null(await journal.ConfirmSharedCopy(document.Id, document.Version, await journal.RegisteredMailRoot(JournalKind.Outgoing)));

        document = await journal.GetDocument(document.Id);
        Assert.Equal(1, document.SharedCopy!.Copied);
        var copy = Path.Combine(document.SharedCopy.Folder, Path.GetFileName(source));
        Assert.Equal(await File.ReadAllBytesAsync(source), await File.ReadAllBytesAsync(copy));
        Assert.Contains("О согласовании проекта", (await PdfImport.ReadFirstPageAsync(copy)).Text);
    }

    [Fact]
    public async Task Automatic_fill_uses_the_visible_page_instead_of_text_covered_by_a_rectangle()
    {
        var path = TypedPdf(coverSender: true);
        var preview = await PdfImport.ReadFirstPageAsync(path);
        Assert.Contains("ПРИМЕР", preview.Text);

        using var data = new ClientDatabase();
        var editor = new DocumentEditorViewModel(data.Journal, null, []);
        try
        {
            await editor.AddNewCardFiles([path]);
            Assert.Empty(editor.Sender);
            Assert.Equal("О согласовании проекта", editor.Title);
            Assert.Single(editor.Attachments);
        }
        finally { editor.ReleaseRecognizedFiles(); }
        using var writable = File.OpenWrite(path);
    }

    [Fact]
    public async Task Automatic_recognition_times_out_without_starting_a_second_worker()
    {
        var release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var path = TypedPdf();
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() =>
                PdfImport.ReadAutomaticAsync(path, TimeSpan.FromSeconds(1), _ => release.Task));
            var busy = await Assert.ThrowsAsync<InvalidOperationException>(() => PdfImport.ReadFirstPageAsync(path));
            Assert.Contains("ещё не завершилось", busy.Message);
        }
        finally { release.SetResult([]); }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            try { Assert.NotNull(await PdfImport.ReadFirstPageAsync(path).WaitAsync(deadline.Token)); break; }
            catch (InvalidOperationException ex) when (ex.Message.Contains("ещё не завершилось", StringComparison.Ordinal))
            { await Task.Delay(20, deadline.Token); }
        }
        using var writable = File.OpenWrite(path);
    }

    private static string TypedPdf(bool headerOnly = false, double requisiteX = 50, double requisiteY = 650, int rotation = 0, bool coverSender = false)
    {
        using var builder = new PdfDocumentBuilder();
        var font = builder.AddTrueTypeFont(File.ReadAllBytes(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf")));
        var page = builder.AddPage(PageSize.A4);
        page.SetRotation(new PageRotationDegrees(rotation));
        page.AddText("12.11.2026 № 104/2", 12, new PdfPoint(requisiteX, requisiteY), font);
        if (!headerOnly)
        {
            page.AddText("ООО «ПРИМЕР»", 16, new PdfPoint(50, 780), font);
            if (coverSender) page.DrawRectangle(new PdfPoint(44, 775), 210, 32, 1, fill: true);
            page.AddText("О согласовании проекта", 12, new PdfPoint(50, 570), font);
            page.AddText("Просим рассмотреть направленные материалы.", 12, new PdfPoint(50, 500), font);
        }
        builder.AddPage(PageSize.A4).AddText("SECOND PAGE MUST NOT BE READ", 12, new PdfPoint(50, 750), font);
        var path = NewPath(); File.WriteAllBytes(path, builder.Build()); return path;
    }

    private static string GeometryPdf(string pageOptions, string matrix)
    {
        var content = $"BT /F1 14 Tf {matrix} Tm (SYNTHETIC HEADER) Tj ET";
        string[] objects = ["<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 800] {pageOptions} /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>", $"<< /Length {content.Length} >>\nstream\n{content}\nendstream"];
        return WritePdf(objects.Select(Encoding.ASCII.GetBytes).ToArray());
    }

    private static string WritePdf(params byte[][] objects)
    {
        using var pdf = new MemoryStream();
        void Write(string text) => pdf.Write(Encoding.ASCII.GetBytes(text));
        Write("%PDF-1.4\n");
        var offsets = new List<long>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Position);
            Write($"{i + 1} 0 obj\n"); pdf.Write(objects[i]); Write("\nendobj\n");
        }
        var xref = pdf.Position;
        Write($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) Write(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        Write($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        var path = NewPath(); File.WriteAllBytes(path, pdf.ToArray()); return path;
    }

    private static Task<string> RasterPdf(bool cropped = false, bool rotated = false, bool multilineSubject = false, double subjectAngle = 0)
    {
        var complete = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var visual = new DrawingVisual();
                using (var context = visual.RenderOpen())
                {
                    context.DrawRectangle(Brushes.White, null, new Rect(0, 0, 1200, 1700));
                    var texts = multilineSubject
                        ? new[] { ("ООО «ПРИМЕР»", 90), ("12.11.2026 № 104/2", 360), ("Просим рассмотреть направленные материалы.", 920) }
                        : new[] { ("ООО «ПРИМЕР»", 90), ("12.11.2026 № 104/2", 360), ("О согласовании", 600), ("проекта договора", 638), ("Просим рассмотреть направленные материалы.", 760) };
                    foreach (var (text, y) in texts)
                        context.DrawText(new FormattedText(text, CultureInfo.GetCultureInfo("ru-RU"), FlowDirection.LeftToRight,
                            new Typeface("Arial"), 32, Brushes.Black, 1), new Point(100, y));
                    if (multilineSubject)
                    {
                        foreach (var (text, y) in new[] { ("Директору", 480), ("ООО «АДРЕСАТ»", 518) })
                            context.DrawText(new FormattedText(text, CultureInfo.GetCultureInfo("ru-RU"), FlowDirection.LeftToRight,
                                new Typeface("Arial"), 32, Brushes.Black, 1), new Point(720, y));
                        context.PushTransform(new RotateTransform(subjectAngle, 100, 600));
                        var subject = new[] { "О состоянии работы по", "рассмотрению обращений", "граждан за первый квартал", "текущего года" };
                        for (var i = 0; i < subject.Length; i++)
                            context.DrawText(new FormattedText(subject[i], CultureInfo.GetCultureInfo("ru-RU"), FlowDirection.LeftToRight,
                                new Typeface("Arial"), 32, Brushes.Black, 1), new Point(100, 600 + i * 38));
                        context.Pop();
                    }
                }
                var bitmap = new RenderTargetBitmap(1200, 1700, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
                // Pre-rotate the scan so /Rotate 90 renders upright; do not depend on OCR's orientation classifier.
                BitmapSource raster = rotated ? new TransformedBitmap(bitmap, new RotateTransform(270)) : bitmap;
                var encoder = new JpegBitmapEncoder { QualityLevel = 95 }; encoder.Frames.Add(BitmapFrame.Create(raster));
                using var image = new MemoryStream(); encoder.Save(image);
                if (cropped || rotated)
                {
                    var width = raster.PixelWidth; var height = raster.PixelHeight;
                    var crop = cropped ? rotated ? "/CropBox [50 40 1660 1160]" : "/CropBox [40 40 1160 1650]" : "";
                    var rotation = rotated ? "/Rotate 90" : "";
                    var content = $"q {width} 0 0 {height} 0 0 cm /Im0 Do Q";
                    var imageObject = Encoding.ASCII.GetBytes($"<< /Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {image.Length} >>\nstream\n")
                        .Concat(image.ToArray()).Concat(Encoding.ASCII.GetBytes("\nendstream")).ToArray();
                    var transformedPath = WritePdf(Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
                        Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
                        Encoding.ASCII.GetBytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width} {height}] {crop} {rotation} /Resources << /XObject << /Im0 4 0 R >> >> /Contents 5 0 R >>"),
                        imageObject, Encoding.ASCII.GetBytes($"<< /Length {content.Length} >>\nstream\n{content}\nendstream"));
                    complete.SetResult(transformedPath); return;
                }
                using var builder = new PdfDocumentBuilder();
                var page = builder.AddPage(PageSize.A4); page.AddJpeg(image.ToArray(), page.PageSize);
                var path = NewPath(); File.WriteAllBytes(path, builder.Build()); complete.SetResult(path);
            }
            catch (Exception ex) { complete.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); return complete.Task;
    }

    private static string NewPath()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Journal.sln"))) root = root.Parent;
        var directory = Path.Combine(root!.FullName, ".local", "test-runs", "ocr_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory); return Path.Combine(directory, "synthetic.pdf");
    }
}
