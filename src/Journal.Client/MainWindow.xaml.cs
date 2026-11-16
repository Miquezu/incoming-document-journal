using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Journal.Contracts;
using Journal.Data;
using Microsoft.Win32;

namespace Journal.Client;

public partial class MainWindow : Window
{
    private readonly MainViewModel vm;
    private bool sectionsReady;
    public MainWindow(LocalJournal journal)
    {
        vm = new MainViewModel(journal); InitializeComponent(); DataContext = vm; sectionsReady = true;
        UpdateSectionColumns();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(vm.IsOutgoing) or nameof(vm.IsMemo)) UpdateSectionColumns(); };
        Loaded += async (_, _) => await vm.Initialize();
        Closing += (_, e) => { if (vm.IsBusy) e.Cancel = true; };
    }

    private void UpdateSectionColumns()
    {
        IncomingDateColumn.Visibility = IncomingNumberColumn.Visibility = SenderColumn.Visibility = vm.IsIncoming ? Visibility.Visible : Visibility.Collapsed;
        RecipientColumn.Visibility = ExecutorColumn.Visibility = vm.IsOutgoing ? Visibility.Visible : Visibility.Collapsed;
        MemoTypeColumn.Visibility = AuthorColumn.Visibility = TransferredToColumn.Visibility = PaymentRecipientColumn.Visibility = AmountColumn.Visibility = vm.IsMemo ? Visibility.Visible : Visibility.Collapsed;
        EmployeesColumn.Visibility = vm.IsMemo ? Visibility.Collapsed : Visibility.Visible;
        TitleColumn.Header = vm.TitleLabel;
    }

    private async void OnJournalTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!sectionsReady || e.Source != Tabs || Tabs.SelectedItem is not TabItem tab || (tab != JournalTab && tab != OutgoingTab && tab != MemoTab)) return;
        // Reuse the existing journal workspace/actions; only the selected section and columns differ.
        JournalTab.Content = null; OutgoingTab.Content = null; MemoTab.Content = null; tab.Content = JournalWorkspace;
        if (tab == MemoTab) await vm.MemosCommand.ExecuteAsync(null);
        else if (tab == OutgoingTab) await vm.OutgoingCommand.ExecuteAsync(null);
        else await vm.IncomingCommand.ExecuteAsync(null);
    }

    private async Task OpenDocument(Guid? id)
    {
        if (vm.IsBusy) return;
        await vm.Work(async () =>
        {
            var document = id.HasValue ? await vm.Journal.GetDocument(id.Value) : null;
            var staff = await vm.Journal.Employees();
            var editor = new DocumentEditorViewModel(vm.Journal, document, staff, vm.IsOutgoing, vm.IsMemo);
            await editor.RegistrationSuggestionTask;
            new DocumentEditorWindow(editor) { Owner = this }.ShowDialog();
        });
        await vm.RefreshCommand.ExecuteAsync(null);
    }
    private async void OnNewDocument(object sender, RoutedEventArgs e) => await OpenDocument(null);
    private async void OnOpenDocument(object sender, RoutedEventArgs e) { if (vm.SelectedDocument is { } row) await OpenDocument(row.Id); }
    private void CanCreateDocument(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = vm.IsIdle;
    private void CanOpenDocument(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = vm.IsIdle && vm.SelectedDocument is not null;
    private void OnFocusSearch(object sender, ExecutedRoutedEventArgs e)
    {
        if (vm.IsBusy) return;
        Tabs.SelectedItem = vm.IsMemo ? MemoTab : vm.IsOutgoing ? OutgoingTab : JournalTab;
        Tabs.UpdateLayout(); SearchBox.Focus(); SearchBox.SelectAll();
    }
    private void OnFilters(object sender, RoutedEventArgs e)
    {
        if (vm.IsIdle) new SearchFiltersWindow(vm) { Owner = this }.ShowDialog();
    }
    private async void OnDocumentDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindParent<DataGridRow>(source) is not null && vm.SelectedDocument is { } row) await OpenDocument(row.Id);
    }
    private static T? FindParent<T>(DependencyObject item) where T : DependencyObject
    {
        for (var current = item; current is not null; current = VisualTreeHelper.GetParent(current)) if (current is T match) return match;
        return null;
    }

    private async void OnDocumentHistory(object sender, RoutedEventArgs e)
    {
        if (vm.SelectedDocument is not { } row) return;
        await vm.ShowDocumentHistory(row.Id); Tabs.SelectedItem = HistoryTab;
    }
    private async void OnDirectories(object sender, RoutedEventArgs e) => await vm.Work(vm.LoadDirectories);
    private async void OnNewEmployee(object sender, RoutedEventArgs e) => await EditEmployee(null);
    private async void OnEditEmployee(object sender, RoutedEventArgs e) { if (vm.SelectedStaff is { } employee) await EditEmployee(employee); }
    private async Task EditEmployee(EmployeeInfo? employee)
    {
        if (vm.IsBusy) return;
        if (new EmployeeWindow(vm.Journal, employee) { Owner = this }.ShowDialog() == true) await vm.Work(vm.LoadDirectories);
    }

    private async void OnRegisteredMailSettings(object sender, RoutedEventArgs e)
    {
        await vm.Work(async () => new RegisteredMailSettingsWindow(vm.Journal, await vm.Journal.RegisteredMailRoot()) { Owner = this }.ShowDialog());
    }

    private async void OnBackup(object sender, RoutedEventArgs e) =>
        await vm.Work(() => { new BackupWindow(vm.Journal) { Owner = this }.ShowDialog(); return Task.CompletedTask; });

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (vm.AppliedFilter is null) return;
        var dialog = new SaveFileDialog { Filter = "Книга Excel|*.xlsx", FileName = $"{vm.SectionName}-{DateTime.Today:yyyy-MM-dd}.xlsx", DefaultExt = ".xlsx" };
        if (dialog.ShowDialog(this) != true) return;
        await vm.Work(() => vm.Journal.Export(vm.AppliedFilter, dialog.FileName));
    }

    private async void OnPrint(object sender, RoutedEventArgs e)
    {
        if (vm.AppliedFilter is null) return;
        await vm.Work(async () =>
        {
            var rows = await vm.Journal.Rows(vm.AppliedFilter);
            var dialog = new PrintDialog();
            dialog.PrintTicket.PageOrientation = PageOrientation.Landscape;
            if (dialog.ShowDialog() != true) return;
            var document = new FlowDocument { FontFamily = new FontFamily("Segoe UI"), FontSize = 10, PagePadding = new Thickness(20),
                PageWidth = dialog.PrintableAreaWidth, PageHeight = dialog.PrintableAreaHeight, ColumnWidth = dialog.PrintableAreaWidth };
            document.Blocks.Add(new Paragraph(new Bold(new Run($"{vm.WindowTitle} · {DateTime.Now:dd.MM.yyyy HH:mm} · записей: {rows.Count}"))));
            var table = new Table { CellSpacing = 0 };
            foreach (var width in new[] { 65, 75, 110, 130, 300, 170, 45 }) table.Columns.Add(new TableColumn { Width = new GridLength(width, GridUnitType.Star) });
            var group = new TableRowGroup(); table.RowGroups.Add(group);
            group.Rows.Add(PrintRow(vm.AppliedFilter.IsMemo
                ? ["№ / год", "Регистрация", "Тип / автор", "Кому передана", "Платёж / общая сумма", "Тема", "Архив"]
                : vm.AppliedFilter.IsOutgoing
                ? ["№ / год", "Дата", "ФИО исполнителя", "Кому", "Тема / содержание", "Сотрудники / передача", "Архив"]
                : ["№/год", "Регистрация", "Входящий", "Отправитель", "Название / содержание", "Сотрудники / передача", "Архив"], true));
            foreach (var row in rows)
                group.Rows.Add(PrintRow(PrintValues(row), false));
            document.Blocks.Add(table);
            dialog.PrintDocument(((IDocumentPaginatorSource)document).DocumentPaginator, vm.WindowTitle);
        });
    }

    internal static string[] PrintValues(DocumentRow row) => row.IsMemo
        ? [$"{row.DisplayNumber} / {row.Year}", row.RegistrationDate.ToString("dd.MM.yyyy"), row.MemoTypeName + "\n" + row.Author,
            row.TransferredTo, row.PaymentRecipient + (row.AmountKopecks.HasValue ? "\n" + row.AmountRubles + " руб." : ""), row.Title, row.IsArchived ? "Да" : "Нет"]
        : [$"{row.DisplayNumber} / {row.Year}", row.RegistrationDate.ToString("dd.MM.yyyy"),
            row.IsOutgoing ? row.Executor : $"{row.IncomingNumber}\n{row.IncomingDate:dd.MM.yyyy}", row.IsOutgoing ? row.Recipient : row.Sender,
            row.Title + "\n" + row.Content, row.Employees, row.IsArchived ? "Да" : "Нет"];

    private static TableRow PrintRow(string[] values, bool header)
    {
        var row = new TableRow();
        foreach (var value in values)
            row.Cells.Add(new TableCell(new Paragraph(new Run(value)) { Margin = new Thickness(0) })
            { BorderBrush = Brushes.Gray, BorderThickness = new Thickness(0.5), Padding = new Thickness(4), FontWeight = header ? FontWeights.Bold : FontWeights.Normal });
        return row;
    }
}
