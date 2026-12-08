using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace Journal.Client;

public partial class PdfSuggestionsWindow : Window
{
    private readonly PdfImportResult result;
    private readonly bool canSelect;
    private TextBox? selectionTarget;
    private Button? selectionButton;
    private Point? dragStart;
    private bool compact;
    internal PdfSuggestions? Selection { get; private set; }

    internal PdfSuggestionsWindow(PdfImportResult result, DocumentEditorViewModel editor)
    {
        this.result = result;
        InitializeComponent();
        Source.Text = result.Source; Notice.Text = result.Notice;
        ApplyNotice.Text = editor.Current is null
            ? "При применении PDF добавится во вложения новой карточки; при отмене — нет. Карточка не сохраняется."
            : "PDF не прикрепляется: добавляйте вложения на вкладке «Файлы». Карточка не сохраняется.";
        SenderValue.Text = result.Suggestions.Sender ?? "";
        TitleValue.Text = result.Suggestions.Title ?? "";
        DateValue.Text = result.Suggestions.IncomingDate?.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) ?? "";
        NumberValue.Text = result.Suggestions.IncomingNumber ?? "";
        if (editor.IsOutgoing)
        {
            // Incoming heuristics find the letterhead sender, not the recipient of our outgoing letter.
            SenderValue.Text = DateValue.Text = NumberValue.Text = "";
            PartyLabel.Content = "Кому";
            SubjectLabel.Content = "Тема";
            SelectSender.ToolTip = "Выделить адресата на PDF";
            System.Windows.Automation.AutomationProperties.SetName(SenderValue, "Предложенный адресат");
            System.Windows.Automation.AutomationProperties.SetName(SelectSender, "Выделить адресата на PDF");
            IncomingFields.Visibility = Visibility.Collapsed;
            Notice.Text += " Исходящие: адресата выберите вручную на странице; дата, номер, код и ФИО исполнителя из OCR не назначаются.";
        }
        PageImage.Source = result.PageImage;
        canSelect = result.CanSelectText && result.PageImage is not null && result.Lines.Count > 0;
        SelectSender.IsEnabled = SelectTitle.IsEnabled = SelectDate.IsEnabled = SelectNumber.IsEnabled = canSelect;
        Zoom.IsEnabled = result.PageImage is not null;
        PageSurface.Visibility = result.PageImage is null ? Visibility.Collapsed : Visibility.Visible;
        PreviewNotice.Text = result.PreviewNotice.Length > 0 ? result.PreviewNotice : canSelect ? ""
            : "Выделение недоступно. Введите или исправьте поля вручную.";
    }

    private void OnChooseField(object sender, RoutedEventArgs e)
    {
        ClearSelection();
        selectionButton = (Button)sender;
        var (target, label) = sender == SelectSender ? (SenderValue, (string)PartyLabel.Content)
            : sender == SelectTitle ? (TitleValue, "Тема") : sender == SelectDate ? (DateValue, "Дата входящего") : (NumberValue, "№ входящего отправителя");
        selectionTarget = target;
        AutomationProperties.SetItemStatus(selectionButton, "Активное поле выделения");
        SelectionLayer.Cursor = Cursors.Cross;
        SetStatus($"Выделение для поля «{label}». Обведите строки целиком. Esc отменяет выделение.");
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && selectionTarget is not null)
        {
            var button = selectionButton;
            ClearSelection();
            button?.Focus();
            SetStatus("Выделение отменено. Значения полей не изменились.");
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    private void ClearSelection()
    {
        CancelDrag();
        if (selectionButton is not null) AutomationProperties.SetItemStatus(selectionButton, "");
        selectionButton = null;
        selectionTarget = null;
        SelectionLayer.Cursor = Cursors.Arrow;
    }

    private void OnPageDown(object sender, MouseButtonEventArgs e)
    {
        if (!canSelect || selectionTarget is null)
        {
            SetStatus("Сначала нажмите кнопку выделения нужного поля. Ручной ввод доступен без мыши.");
            return;
        }
        var point = e.GetPosition(SelectionLayer);
        if (!new Rect(SelectionLayer.RenderSize).Contains(point)) return;
        dragStart = point;
        SelectionLayer.CaptureMouse();
        DrawFrame(point);
        e.Handled = true;
    }

    private void OnPageMove(object sender, MouseEventArgs e)
    {
        if (dragStart.HasValue) DrawFrame(e.GetPosition(SelectionLayer));
    }

    private void OnPageUp(object sender, MouseButtonEventArgs e)
    {
        if (dragStart is not { } start) return;
        var area = PdfTextSelection.Normalize(start, e.GetPosition(SelectionLayer), SelectionLayer.RenderSize);
        CancelDrag();
        SelectRegion(area);
        e.Handled = true;
    }

    internal void SelectRegion(Rect area)
    {
        if (!canSelect || selectionTarget is null) return;
        var target = selectionTarget;
        ClearSelection();
        var text = PdfTextSelection.Read(result.Lines, area);
        if (text.Length == 0)
        {
            SetStatus("В выделении нет целых однозначных строк. Прежний текст сохранён. Обведите строки полностью, без соседних колонок, или введите текст вручную.");
            return;
        }
        if (target == DateValue || target == NumberValue)
        {
            var matches = Regex.Matches(text, target == DateValue ? @"(?<!\d)\d{2}\.\d{2}\.\d{4}(?!\d)" : @"№\s*([0-9А-Яа-яЁёA-Za-z][0-9А-Яа-яЁёA-Za-z/\-]*)");
            if (matches.Count == 1) text = target == DateValue ? matches[0].Value : matches[0].Groups[1].Value;
            else if (target == DateValue || matches.Count > 1 || !Regex.IsMatch(text, @"^[0-9А-Яа-яЁёA-Za-z][0-9А-Яа-яЁёA-Za-z/\-]*$"))
            {
                SetStatus("Не удалось однозначно определить значение. Прежний текст сохранён; выделите нужную строку или введите значение вручную.");
                return;
            }
        }
        if (text.Length > target.MaxLength)
        {
            SetStatus($"В выделении больше {target.MaxLength} символов. Прежний текст сохранён. Выберите меньшую область или введите текст вручную.");
            return;
        }
        target.Text = text;
        target.BringIntoView();
        target.Focus();
        SetStatus("Поле заполнено. Проверьте и отредактируйте текст перед применением.");
    }

    private void OnDateChanged(object sender, TextChangedEventArgs e)
    {
        var box = (TextBox)sender;
        var digits = new string(box.Text.Where(char.IsAsciiDigit).Take(8).ToArray());
        var before = box.Text.Take(box.CaretIndex).Count(char.IsAsciiDigit);
        var formatted = digits.Length > 4 ? digits.Insert(4, ".").Insert(2, ".") : digits.Length > 2 ? digits.Insert(2, ".") : digits;
        if (box.Text == formatted) return;
        box.Text = formatted;
        box.CaretIndex = Math.Min(formatted.Length, before + (before > 2 ? 1 : 0) + (before > 4 ? 1 : 0));
    }

    private void DrawFrame(Point end)
    {
        if (dragStart is not { } start) return;
        var area = new Rect(start, new Point(Math.Clamp(end.X, 0, SelectionLayer.ActualWidth), Math.Clamp(end.Y, 0, SelectionLayer.ActualHeight)));
        Canvas.SetLeft(SelectionFrame, area.Left); Canvas.SetTop(SelectionFrame, area.Top);
        SelectionFrame.Width = area.Width; SelectionFrame.Height = area.Height; SelectionFrame.Visibility = Visibility.Visible;
    }

    private void CancelDrag()
    {
        dragStart = null;
        SelectionFrame.Visibility = Visibility.Collapsed;
        if (SelectionLayer.IsMouseCaptured) SelectionLayer.ReleaseMouseCapture();
    }

    private void OnPageCaptureLost(object sender, MouseEventArgs e) => CancelDrag();
    private void OnZoomChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => SizePage();
    private void OnPreviewSizeChanged(object sender, SizeChangedEventArgs e) => SizePage();

    private void OnLayoutSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (FieldsScroll is null || (e.NewSize.Width < 700) == compact) return;
        compact = e.NewSize.Width < 700;
        PdfLayout.MinHeight = compact ? 560 : 500;
        PdfLayout.ColumnDefinitions[1].Width = new GridLength(compact ? 0 : 14);
        PdfLayout.ColumnDefinitions[2].MinWidth = compact ? 0 : 280;
        PdfLayout.ColumnDefinitions[2].Width = new GridLength(compact ? 0 : 360);
        PdfLayout.RowDefinitions[0].Height = new GridLength(compact ? 2 : 1, GridUnitType.Star);
        PdfLayout.RowDefinitions[0].MinHeight = compact ? 160 : 0;
        PdfLayout.RowDefinitions[1].Height = new GridLength(compact ? 14 : 0);
        PdfLayout.RowDefinitions[2].Height = compact ? new GridLength(3, GridUnitType.Star) : new GridLength(0);
        PdfLayout.RowDefinitions[2].MinHeight = compact ? 140 : 0;
        Grid.SetColumn(FieldsScroll, compact ? 0 : 2); Grid.SetRow(FieldsScroll, compact ? 2 : 0);
        Grid.SetColumnSpan(PreviewPanel, compact ? 3 : 1); Grid.SetColumnSpan(FieldsScroll, compact ? 3 : 1);
        Grid.SetColumn(PdfSplitter, compact ? 0 : 1); Grid.SetRow(PdfSplitter, compact ? 1 : 0);
        PdfSplitter.Width = compact ? double.NaN : 14; PdfSplitter.Height = compact ? 14 : double.NaN;
        PdfSplitter.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        PdfSplitter.VerticalAlignment = compact ? VerticalAlignment.Center : VerticalAlignment.Stretch;
        PdfSplitter.ResizeDirection = compact ? GridResizeDirection.Rows : GridResizeDirection.Columns;
    }

    private void SizePage()
    {
        if (PageSurface is null || PreviewScroll is null || PageImage?.Source is not BitmapSource image) return;
        CancelDrag();
        // The overlay and image have identical bounds: GetPosition handles scrolling/DPI, with no internal letterbox.
        PageSurface.Width = Math.Max(100, PreviewScroll.ActualWidth - SystemParameters.VerticalScrollBarWidth - 4) * Zoom.Value;
        PageSurface.Height = PageSurface.Width * image.PixelHeight / image.PixelWidth;
    }

    private void SetStatus(string text)
    {
        SelectionStatus.Text = text;
        Ui.Announce(SelectionStatus);
    }

    private void OnApply(object sender, RoutedEventArgs e)
    {
        DateOnly? date = null;
        if (!string.IsNullOrWhiteSpace(DateValue.Text))
        {
            if (!DateOnly.TryParseExact(DateValue.Text.Trim(), "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                MessageBox.Show(this, "Проверьте дату входящего: дд.мм.гггг.", "Проверка даты", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            date = parsed;
        }
        Selection = new(NonEmpty(SenderValue.Text), NonEmpty(TitleValue.Text), date, NonEmpty(NumberValue.Text));
        DialogResult = true;
    }

    private static string? NonEmpty(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
