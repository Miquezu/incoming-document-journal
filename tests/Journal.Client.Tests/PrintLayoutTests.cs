using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using Journal.Client;
using Journal.Contracts;

namespace Journal.Client.Tests;

public sealed class PrintLayoutTests
{
    [Theory]
    [InlineData("incoming")] [InlineData("outgoing")] [InlineData("memo")] [InlineData("order")] [InlineData("trip")]
    public Task Seven_rows_fit_one_page_with_every_column_inside_the_printable_area(string section) => OnSta(() =>
    {
        foreach (var size in new[] { new Size(1122, 794), new Size(1056, 816), new Size(794, 1122) })
        {
            var rows = Enumerable.Range(1, 7).Select(i => Sample(section, i)).ToArray();
            var document = MainWindow.CreatePrintDocument(rows, Filter(section), "Синтетический журнал", size);
            var table = Assert.IsType<Table>(document.Blocks.LastBlock);
            Assert.All(table.Columns, column => Assert.True(column.Width.IsAbsolute));
            Assert.Equal(size.Width - 40, table.Columns.Sum(column => column.Width.Value), 6);
            Assert.All(table.RowGroups[0].Rows, row => Assert.Equal(table.Columns.Count, row.Cells.Count));
            var paginator = ((IDocumentPaginatorSource)document).DocumentPaginator;
            paginator.ComputePageCount();
            Assert.Equal(1, paginator.PageCount);
            AssertPageBounds(paginator);
            Assert.Contains("Конец7", PageText(paginator));
            var expected = string.Concat(rows.SelectMany(MainWindow.PrintValues));
            Assert.Equal(Normalize(expected), Normalize(string.Concat(table.RowGroups[0].Rows.Skip(1)
                .SelectMany(row => row.Cells.Select(cell => new TextRange(cell.ContentStart, cell.ContentEnd).Text)))));
        }
    });

    [Theory]
    [InlineData("incoming")] [InlineData("outgoing")] [InlineData("memo")] [InlineData("order")] [InlineData("trip")]
    public Task Multiple_pages_keep_all_rows_in_order(string section) => OnSta(() =>
    {
        var rows = Enumerable.Range(1, 120).Select(i => Sample(section, i)).ToArray();
        var document = MainWindow.CreatePrintDocument(rows, Filter(section), "Синтетический журнал", new Size(1122, 794));
        var paginator = ((IDocumentPaginatorSource)document).DocumentPaginator;
        paginator.ComputePageCount();
        Assert.InRange(paginator.PageCount, 2, 15);
        AssertPageBounds(paginator);
        Assert.Equal(rows.Select(row => $"Конец{row.Number}"),
            System.Text.RegularExpressions.Regex.Matches(PageText(paginator), @"Конец\d+").Select(match => match.Value));
    });

    [Theory]
    [InlineData("incoming")] [InlineData("outgoing")] [InlineData("memo")] [InlineData("order")] [InlineData("trip")]
    public Task Long_cell_spans_pages_without_losing_text_or_the_following_row(string section) => OnSta(() =>
    {
        var mail = section is "incoming" or "outgoing";
        var words = mail ? Enumerable.Range(0, 800).Select(i => $"Фрагмент{i:D4}").ToArray()
            : Enumerable.Range(0, 64).Select(i => $"Я{i:D3}").ToArray();
        var token = new string('Ж', mail ? 500 : 100);
        var longText = "Начало\n" + string.Join(mail ? " " : "\n", words) + "\n" + token + "\nКонецТекста";
        var row = Sample(section, 1);
        row = mail ? row with { Content = longText } : section == "memo" ? row with { PaymentRecipient = longText } : row with { Title = longText };
        var document = MainWindow.CreatePrintDocument([row, Sample(section, 2)], Filter(section), "Синтетический журнал", new Size(1122, 794));
        var paginator = ((IDocumentPaginatorSource)document).DocumentPaginator;
        paginator.ComputePageCount();
        Assert.InRange(paginator.PageCount, 2, 30);
        AssertPageBounds(paginator);
        var text = Normalize(PageText(paginator));
        foreach (var word in words) Assert.Contains(word, text);
        Assert.Contains(token, text);
        Assert.Contains("КонецТекста", text);
        Assert.Contains("Конец2", text);
    });

    private static DocumentFilter Filter(string section) => new()
        { IsOutgoing = section == "outgoing", IsMemo = section == "memo", IsOrder = section == "order", IsTripOrder = section == "trip" };

    private static DocumentRow Sample(string section, int number) =>
        new(Guid.NewGuid(), number, 2031, new(2031, 2, 3), new(2031, 2, 1), "ВХ-42", "Отправитель", "Тема", "Содержание",
            $"Конец{number}", false, 1)
        {
            IsOutgoing = section == "outgoing", NomenclatureCode = section == "outgoing" ? "07" : "", Recipient = "Получатель", Executor = "Исполнитель",
            IsMemo = section == "memo", MemoType = "payment", Author = "Автор", TransferredTo = $"Конец{number}", PaymentRecipient = "Получатели", AmountKopecks = 12345,
            IsOrder = section == "order", Developer = $"Конец{number}",
            IsTripOrder = section == "trip", TripEmployee = "Сотрудник", TripFrom = new(2031, 2, 4), TripTo = new(2031, 2, 5), TripCity = "Город", TripOrganization = $"Конец{number}"
        };

    private static void AssertPageBounds(DocumentPaginator paginator)
    {
        for (var i = 0; i < paginator.PageCount; i++)
        {
            var page = paginator.GetPage(i);
            foreach (var visual in Descendants(page.Visual))
            foreach (var glyph in GlyphBounds(VisualTreeHelper.GetDrawing(visual)))
            {
                var bounds = visual.TransformToAncestor(page.Visual).TransformBounds(glyph);
                Assert.True(bounds.Left >= 19 && bounds.Top >= 19 && bounds.Right <= page.Size.Width - 19 && bounds.Bottom <= page.Size.Height - 19,
                    $"Page {i + 1}: {bounds}, size {page.Size}");
            }
        }
    }

    private static IEnumerable<Visual> Descendants(Visual visual)
    {
        yield return visual;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            foreach (var child in Descendants((Visual)VisualTreeHelper.GetChild(visual, i))) yield return child;
    }

    private static IEnumerable<Rect> GlyphBounds(Drawing? drawing) => drawing switch
    {
        GlyphRunDrawing glyph => [glyph.Bounds],
        DrawingGroup group => group.Children.SelectMany(GlyphBounds).Select(bounds => group.Transform?.TransformBounds(bounds) ?? bounds),
        _ => []
    };

    private static string PageText(DocumentPaginator paginator) =>
        string.Concat(Enumerable.Range(0, paginator.PageCount).Select(i => VisualText(paginator.GetPage(i).Visual)));

    private static string VisualText(Visual visual) => DrawingText(VisualTreeHelper.GetDrawing(visual)) +
        string.Concat(Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(visual)).Select(i => VisualText((Visual)VisualTreeHelper.GetChild(visual, i))));

    private static string DrawingText(Drawing? drawing) => drawing switch
    {
        GlyphRunDrawing glyph => new string(glyph.GlyphRun.Characters.ToArray()),
        DrawingGroup group => string.Concat(group.Children.Select(DrawingText)),
        _ => ""
    };

    private static string Normalize(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    private static Task OnSta(Action action)
    {
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); complete.SetResult(); }
            catch (Exception exception) { complete.SetException(exception); }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        return complete.Task;
    }
}
