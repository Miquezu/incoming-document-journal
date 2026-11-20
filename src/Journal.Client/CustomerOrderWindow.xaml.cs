using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Journal.Contracts;
using Journal.Data;

namespace Journal.Client;

public partial class CustomerOrderWindow : Window
{
    private readonly LocalJournal journal;
    private bool working;
    private bool choosing;
    private bool appliedOutgoing;
    private string appliedSearch = "";
    private int page = 1;
    public CustomerOrderInfo? Order { get; private set; }

    public CustomerOrderWindow(LocalJournal journal, CustomerOrderInfo? order)
    {
        this.journal = journal;
        InitializeComponent();
        if (order is not null) Apply(order);
        else Status.Text = "Сохраните проект, чтобы привязать зарегистрированные документы.";
    }

    private void Apply(CustomerOrderInfo order)
    {
        Order = order;
        OrderTitle.Text = order.Title; Customer.Text = order.Customer;
        OrderNumber.Text = order.Number; Description.Text = order.Description;
    }

    private CustomerOrderWrite Draft => new(OrderTitle.Text, Customer.Text, OrderNumber.Text, Description.Text);
    private bool IsDirty => Draft != (Order is { } order ? new CustomerOrderWrite(order.Title, order.Customer, order.Number, order.Description) : new("", "", "", ""));
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (working) e.Cancel = true;
        else if (IsDirty && MessageBox.Show(this, "Закрыть без сохранения правок реквизитов проекта? Уже добавленные и удалённые связи не изменятся.",
                     "Карточка проекта", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            e.Cancel = true;
    }
    private void OnClose(object sender, RoutedEventArgs e) => Close();
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Order is not null) await Work(ShowLinked);
        else OrderTitle.Focus();
    }
    private async void OnSave(object sender, RoutedEventArgs e) => await Work(async () =>
    {
        var isNew = Order is null;
        Apply(await journal.SaveCustomerOrder(Order?.Id, Order?.Version ?? 0, Draft));
        if (isNew) await ShowLinked();
    });

    private async Task ShowLinked()
    {
        if (Order is not { } order) return;
        var rows = await journal.CustomerOrderDocuments(order.Id);
        choosing = false;
        DocumentsPanel.Visibility = LinkedActions.Visibility = Visibility.Visible;
        CandidateActions.Visibility = Visibility.Collapsed;
        MailGrid.ItemsSource = rows;
        Status.Text = $"Привязано документов: {rows.Count}. Привязка и отвязка не изменяют документы и вложения.";
    }

    internal async Task ShowCandidates(bool outgoing, string text, int number)
    {
        if (Order is not { } order || number < 1) return;
        if (choosing)
        {
            MailGrid.ItemsSource = null;
            PreviousCandidatePage.IsEnabled = NextCandidatePage.IsEnabled = false;
            Status.Text = "Список кандидатов не загружен. Выберите раздел или повторите поиск.";
        }
        var (result, pages) = await CustomerOrderPaging.Load(number, n => journal.CustomerOrderCandidates(order.Id, outgoing, text, n));
        choosing = true; appliedOutgoing = outgoing; appliedSearch = text; page = result.PageNumber;
        LinkedActions.Visibility = Visibility.Collapsed;
        CandidateActions.Visibility = Visibility.Visible;
        MailGrid.ItemsSource = result.Items;
        PreviousCandidatePage.IsEnabled = page > 1;
        NextCandidatePage.IsEnabled = page < pages;
        Status.Text = $"Доступно документов: {result.Total} · Страница {page} из {pages}. Уже привязанные скрыты.";
    }

    private Task SearchCandidates() => Work(() => ShowCandidates(CandidateSection.SelectedIndex == 1, CandidateSearch.Text, 1));
    private async void OnChoose(object sender, RoutedEventArgs e)
    {
        await SearchCandidates();
        if (choosing) CandidateSearch.Focus();
    }
    private async void OnSearchCandidates(object sender, RoutedEventArgs e) => await SearchCandidates();
    private async void OnCandidateSectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (choosing) await SearchCandidates();
    }
    private async void OnCandidateSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SearchCandidates();
    }
    private async void OnPreviousCandidates(object sender, RoutedEventArgs e) => await Work(() => ShowCandidates(appliedOutgoing, appliedSearch, page - 1));
    private async void OnNextCandidates(object sender, RoutedEventArgs e) => await Work(() => ShowCandidates(appliedOutgoing, appliedSearch, page + 1));
    private async void OnShowLinked(object sender, RoutedEventArgs e) => await Work(ShowLinked);

    private void OnMailSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        OpenAction.IsEnabled = UnlinkAction.IsEnabled = LinkAction.IsEnabled = MailGrid.SelectedItem is CustomerOrderDocumentRow;

    private async void OnMailDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(MailGrid, source) is DataGridRow { Item: CustomerOrderDocumentRow row })
            await OpenOrLink(row);
    }
    private async void OnMailKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || MailGrid.SelectedItem is not CustomerOrderDocumentRow row) return;
        e.Handled = true;
        await OpenOrLink(row);
    }
    private async void OnOpen(object sender, RoutedEventArgs e)
    {
        if (MailGrid.SelectedItem is CustomerOrderDocumentRow row) await OpenOrLink(row);
    }
    private async void OnLink(object sender, RoutedEventArgs e)
    {
        if (MailGrid.SelectedItem is CustomerOrderDocumentRow row) await OpenOrLink(row);
    }
    private Task OpenOrLink(CustomerOrderDocumentRow row) => Work(async () =>
    {
        if (Order is not { } order) return;
        if (choosing)
        {
            await journal.LinkCustomerOrderDocument(order.Id, row.Id);
            await ShowLinked();
            MailGrid.SelectedItem = ((IEnumerable<CustomerOrderDocumentRow>)MailGrid.ItemsSource).FirstOrDefault(d => d.Id == row.Id);
        }
        else
        {
            var document = await journal.GetDocument(row.Id);
            var editor = new DocumentEditorViewModel(journal, document, await journal.Employees(), viewOnly: true);
            new DocumentEditorWindow(editor) { Owner = this }.ShowDialog();
        }
    });

    private async void OnUnlink(object sender, RoutedEventArgs e) => await Work(async () =>
    {
        if (Order is not { } order || MailGrid.SelectedItem is not CustomerOrderDocumentRow row) return;
        if (MessageBox.Show(this, $"Отвязать документ № {row.DisplayNumber} за {row.Year} год? Документ и его файлы останутся в журнале.",
                "Отвязать документ", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await journal.UnlinkCustomerOrderDocument(order.Id, row.Id);
        await ShowLinked();
    });

    private async Task Work(Func<Task> action)
    {
        if (working) return;
        working = true; Workspace.IsEnabled = false;
        try { await Ui.Run(action); }
        finally { working = false; Workspace.IsEnabled = true; }
    }
}
