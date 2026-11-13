using System.Windows;
using Journal.Client;

namespace Journal.Client.Tests;

public sealed class PdfTextSelectionTests
{
    private const string FragmentedText = "О порядке обмена данными Синтетическая вторая строка Ещё одна строка Конец примера";
    private static readonly Rect Frame = new(.15, .36, .46, .22);

    private static PdfTextLine Strip(string text, double left, double top, double width, double height = .02, double skew = 0)
    {
        Point[] points = [new(left, top), new(left + width, top + width * skew),
            new(left + width, top + width * skew + height), new(left, top + height)];
        var bounds = new Rect(new Point(points.Min(p => p.X), points.Min(p => p.Y)), new Point(points.Max(p => p.X), points.Max(p => p.Y)));
        return new(text, bounds.Left, bounds.Top, bounds.Height, Width: bounds.Width) { Outline = points };
    }

    private static PdfTextLine[] FragmentedSubject(double skew = 0) =>
    [
        Strip("О", .18, .422, .022, .018, skew),
        Strip("порядке", .233, .421 + .053 * skew, .116, .019, skew),
        Strip("обмена", .38, .421 + .20 * skew, .09, .02, skew),
        Strip("данными", .503, .42 + .323 * skew, .044, .018, skew),
        Strip("Синтетическая вторая строка", .176, .438 - .004 * skew, .374, .021, skew),
        Strip("Ещё одна строка", .174, .454 - .006 * skew, .374, .022, skew),
        Strip("Конец примера", .172, .470 - .008 * skew, .14, .021, skew)
    ];

    [Theory]
    [InlineData(0)] [InlineData(.04)] [InlineData(.12)] [InlineData(-.12)]
    public void Selection_groups_four_fragments_before_three_whole_rows_and_orders_them_left_to_right(double skew)
    {
        var subject = FragmentedSubject(skew);
        PdfTextLine[] lines = [subject[2], subject[5], subject[0], Strip("Соседняя колонка", .59, .405, .25),
            subject[6], subject[3], subject[1], subject[4]];
        Assert.All(lines, l => Assert.True(PdfTextSelection.HasBounds(l)));
        Assert.Equal(FragmentedText, PdfTextSelection.Read(lines, Frame));
        Assert.Equal(FragmentedText, PdfTextSelection.Read(lines.Reverse().Select(l => l with { Outline = l.Outline!.Reverse().ToArray() }), Frame));
        if (skew == 0) Assert.Equal(FragmentedText, PdfTextSelection.Read(lines.Select(l => l with { Outline = null }), Frame));
        Assert.Empty(PdfTextSelection.Read(lines, new(.15, .36, .73, .22)));
    }

    [Fact]
    public void Selection_does_not_return_only_the_contained_words_of_a_fragmented_row()
    {
        var lines = FragmentedSubject();
        Assert.Empty(PdfTextSelection.Read(lines, new(.17, .40, .04, .05)));
        Assert.Empty(PdfTextSelection.Read(lines, new(.16, .39, .22, .15)));
        Assert.Empty(PdfTextSelection.Read(lines, new(.22, .39, .35, .15)));
        Assert.Equal("О порядке обмена данными", PdfTextSelection.Read(lines, new(.16, .40, .40, .042)));
    }

    [Fact]
    public void Selection_does_not_join_widely_spaced_blocks_without_a_spanning_continuation()
    {
        var fragments = FragmentedSubject()[..4];
        Assert.Empty(PdfTextSelection.Read(fragments, Frame));
        Assert.Equal("О", PdfTextSelection.Read([fragments[0]], Frame));
    }

    [Theory]
    [InlineData(0)] [InlineData(.12)] [InlineData(-.12)]
    public void Selection_reads_a_standalone_date_and_number_with_close_fragments(double skew)
    {
        PdfTextLine[] lines = [Strip("А-42/7", .34, .24 + .16 * skew, .084, skew: skew),
            Strip("07.08.2031", .18, .24, .132, skew: skew), Strip("№", .32, .2407 + .14 * skew, .012, skew: skew)];
        Assert.Equal("07.08.2031 № А-42/7", PdfTextSelection.Read(lines, new(.15, .20, .30, .12)));
        if (skew == 0)
            Assert.Equal("07.08.2031 № А-42/7", PdfTextSelection.Read(lines.Select(l => l with { Outline = null }), new(.15, .20, .30, .12)));
        Assert.Empty(PdfTextSelection.Read(lines, new(lines[1].Left, lines[1].Top, lines[1].Width, lines[1].Height)));
    }

    [Fact]
    public void Selection_accepts_a_whole_single_word_but_not_a_slice_of_it()
    {
        var word = Strip("Пример", .24, .28, .10);
        Assert.Equal("Пример", PdfTextSelection.Read([word], new(word.Left, word.Top, word.Width, word.Height)));
        Assert.Empty(PdfTextSelection.Read([word], new(.25, .28, .03, .02)));
    }

    [Fact]
    public void Selection_keeps_narrow_neighbouring_columns_separate_even_when_their_rows_align()
    {
        PdfTextLine[] lines = [Strip("Левая верхняя", .17, .26, .22), Strip("Правая верхняя", .41, .26, .22),
            Strip("Левая нижняя", .17, .29, .22), Strip("Правая нижняя", .41, .29, .22)];
        Assert.Empty(PdfTextSelection.Read(lines[..2], new(0, 0, 1, 1)));
        Assert.Empty(PdfTextSelection.Read(lines, new(0, 0, 1, 1)));
        Assert.Equal("Левая верхняя Левая нижняя", PdfTextSelection.Read(lines, new(.15, .24, .27, .09)));
    }

    [Fact]
    public void Selection_does_not_group_mismatched_heights_or_a_chain_of_drifting_fragments()
    {
        Assert.Empty(PdfTextSelection.Read([Strip("Высокий блок", .18, .2, .05, .1), Strip("Слово", .236, .24, .05)], new(0, 0, 1, 1)));
        Assert.Empty(PdfTextSelection.Read([Strip("Первый", .18, .2, .05), Strip("Второй", .236, .209, .05),
            Strip("Третий", .292, .218, .05)], new(0, 0, 1, 1)));
    }

    [Fact]
    public void Selection_rejects_overlapping_fragments_and_invalid_outlines()
    {
        var lines = FragmentedSubject(.04);
        var overlap = Strip("Лишний блок", .32, .426, .10);
        Assert.Empty(PdfTextSelection.Read([.. lines, overlap], Frame));
        var invalid = lines[0] with { Outline = [lines[0].Outline![0], lines[0].Outline![2], lines[0].Outline![1], lines[0].Outline![3]] };
        Assert.False(PdfTextSelection.HasBounds(invalid));
        Assert.Empty(PdfTextSelection.Read([invalid], Frame));
        var word = Strip("Строка", .2, .2, .2);
        Assert.Empty(PdfTextSelection.Read([word, Strip("Частично попавший дубль", .3, .201, .2)], new(.18, .18, .24, .05)));
    }
}
