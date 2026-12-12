using System.ComponentModel;
using System.IO;
using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Journal.Contracts;
using Journal.Data;
using Journal.Update;
using Microsoft.Win32;

namespace Journal.Client;

public partial class MainWindow : Window
{
    private readonly MainViewModel vm;
    private bool sectionsReady;
    private string appliedCustomerOrderSearch = "";
    private int customerOrderPage = 1;
    internal const double QuickPreviewMinimumWidth = 1000;
    private int previewRequest;
    private double previewWidth = 336;
    private string? networkRetryWarning;

    public MainWindow(LocalJournal journal)
    {
        vm = new MainViewModel(journal); InitializeComponent(); DataContext = vm; sectionsReady = true;
        UpdateSectionColumns();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.Kind)) UpdateSectionColumns();
            if (e.PropertyName is nameof(vm.AppliedFilter) or nameof(vm.IsBusy)) UpdateSorting();
            if (e.PropertyName == nameof(vm.SelectedDocument) && QuickPreview.IsVisible) _ = LoadQuickPreview();
            if (e.PropertyName == nameof(vm.AppliedSearchSummary)) UpdateConditions();
        };
        UpdateBackupReminder();
        Loaded += async (_, _) =>
        {
            await vm.Initialize();
            await RecoverDraft(startup: true);
        };
        Closing += (_, e) => { if (vm.IsBusy) e.Cancel = true; };
    }

    private void OnSectionTabsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || TripOrdersTab is null) return;
        var shortHeader = (DataTemplate)Tabs.FindResource("ShortSectionHeader");
        var padding = e.NewSize.Width >= 1000 ? 12 : e.NewSize.Width >= 700 ? 8 : 3;
        foreach (var tab in new[] { JournalTab, OutgoingTab, MemoTab, OrdersTab, TripOrdersTab, CustomerOrdersTab })
        {
            tab.Padding = new Thickness(padding, 8, padding, 8);
            if (tab == CustomerOrdersTab) continue;
            var compactWidth = tab == JournalTab || tab == OutgoingTab ? 640 : 800;
            if (e.NewSize.Width < compactWidth) tab.HeaderTemplate = shortHeader;
            else tab.ClearValue(HeaderedContentControl.HeaderTemplateProperty);
        }
    }

    private void OnToolbarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        var (search, actions) = sender == DocumentActions
            ? (JournalSearchActions, JournalRecordActions) : (ProjectSearchActions, ProjectRecordActions);
        if (search is null || actions is null) return;
        var compact = e.NewSize.Width < 640;
        Grid.SetColumnSpan(search, compact ? 2 : 1);
        Grid.SetRow(actions, compact ? 1 : 0);
        Grid.SetColumn(actions, compact ? 0 : 1);
        Grid.SetColumnSpan(actions, compact ? 2 : 1);
    }

    private void UpdateSectionColumns()
    {
        IncomingDateColumn.Visibility = IncomingNumberColumn.Visibility = SenderColumn.Visibility = vm.IsIncoming ? Visibility.Visible : Visibility.Collapsed;
        RecipientColumn.Visibility = ExecutorColumn.Visibility = vm.IsOutgoing ? Visibility.Visible : Visibility.Collapsed;
        MemoTypeColumn.Visibility = AuthorColumn.Visibility = TransferredToColumn.Visibility = PaymentRecipientColumn.Visibility = AmountColumn.Visibility = vm.IsMemo ? Visibility.Visible : Visibility.Collapsed;
        DeveloperColumn.Visibility = vm.IsOrder ? Visibility.Visible : Visibility.Collapsed;
        TripEmployeeColumn.Visibility = TripFromColumn.Visibility = TripToColumn.Visibility = TripCityColumn.Visibility = TripOrganizationColumn.Visibility = vm.IsTripOrder ? Visibility.Visible : Visibility.Collapsed;
        EmployeesColumn.Visibility = vm.IsMail ? Visibility.Visible : Visibility.Collapsed;
        RegistrationDateColumn.Header = vm.IsTripOrder ? "Дата приказа" : "Регистрация";
        TitleColumn.Header = vm.TitleLabel;
        UpdateSorting();
    }

    private void UpdateSorting()
    {
        var sorts = vm.Sorts;
        foreach (var column in DocumentsGrid.Columns)
        {
            var supported = column.Visibility == Visibility.Visible && sorts.ContainsKey(column.SortMemberPath);
            column.CanUserSort = supported && vm.IsIdle;
            column.SortDirection = supported && vm.AppliedFilter is { } f && f.Sort == column.SortMemberPath
                ? f.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending : null;
        }
    }

    private async void OnDocumentsSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true; // Never sort only the loaded page through the collection view.
        if (e.Column.CanUserSort) await vm.SortBy(e.Column.SortMemberPath);
    }

    private async void OnJournalTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!sectionsReady || e.Source != Tabs || Tabs.SelectedItem is not TabItem tab) return;
        if (tab == CustomerOrdersTab) { await RefreshCustomerOrders(); return; }
        if (tab != JournalTab && tab != OutgoingTab && tab != MemoTab && tab != OrdersTab && tab != TripOrdersTab) return;
        // Reuse the existing journal workspace/actions; only the selected section and columns differ.
        JournalTab.Content = null; OutgoingTab.Content = null; MemoTab.Content = null; OrdersTab.Content = null; TripOrdersTab.Content = null; tab.Content = JournalWorkspace;
        if (tab == TripOrdersTab) await vm.TripOrdersCommand.ExecuteAsync(null);
        else if (tab == OrdersTab) await vm.OrdersCommand.ExecuteAsync(null);
        else if (tab == MemoTab) await vm.MemosCommand.ExecuteAsync(null);
        else if (tab == OutgoingTab) await vm.OutgoingCommand.ExecuteAsync(null);
        else await vm.IncomingCommand.ExecuteAsync(null);
    }

    private async Task OpenDocument(Guid? id, bool createBasedOn = false)
    {
        if (vm.IsBusy) return;
        await vm.Work(async () =>
        {
            var document = id.HasValue ? await vm.Journal.GetDocument(id.Value) : null;
            var staff = await vm.Journal.Employees();
            var editor = new DocumentEditorViewModel(vm.Journal, document, staff, vm.Kind, createBasedOn);
            await editor.RegistrationSuggestionTask;
            var window = new DocumentEditorWindow(editor) { Owner = this };
            if (editor.IsNew) window.TrackDraft();
            window.ShowDialog();
        });
        await vm.RefreshCommand.ExecuteAsync(null);
    }

    private async void OnRecoverDraft(object sender, RoutedEventArgs e) => await RecoverDraft(startup: false);

    private async Task RecoverDraft(bool startup)
    {
        var opened = false;
        await vm.Work(async () =>
        {
            var (slot, state) = await Task.Run(() => DraftRecovery.OpenLatest(vm.Journal.DatabasePath));
            using (slot)
            {
                if (slot is null || state is null)
                {
                    if (!startup) MessageBox.Show(this, "Нет черновиков, доступных для восстановления.", "Черновики");
                    return;
                }
                var prompt = state.SaveInterrupted
                    ? $"Сохранение могло завершиться. Сначала сверьте журнал (номер: {state.Number}, дата: {state.RegistrationDate:dd.MM.yyyy}).\n\n«Да» — посмотреть поля без регистрации. «Нет» — убрать снимок после подтверждения. «Отмена» — оставить на потом."
                    : "Найден локальный черновик новой карточки. «Да» — восстановить поля, «Нет» — убрать снимок после подтверждения, «Отмена» — оставить на потом.";
                var choice = MessageBox.Show(this, prompt, "Восстановление черновика", MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question, MessageBoxResult.Cancel);
                if (choice == MessageBoxResult.No && MessageBox.Show(this, "Удалить локальный снимок черновика? Карточки в журнале не изменятся.",
                    "Удалить черновик", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                    slot.Clear();
                if (choice != MessageBoxResult.Yes) return;

                var sources = state.Paths.Where(path => !string.IsNullOrWhiteSpace(path)).Take(128).ToArray();
                var listed = await Task.Run(() => string.Join("\n", sources.Select(path => $"{path} — {DraftSourceStatus(path)}")));
                var editor = new DocumentEditorViewModel(vm.Journal, null, await vm.Journal.Employees(),
                    state.Kind, viewOnly: state.SaveInterrupted);
                editor.RestoreDraft(state);
                var window = new DocumentEditorWindow(editor) { Owner = this };
                var summary = listed.Length == 0 ? null : "Проверьте исходники и добавьте нужные файлы заново.\n" + listed +
                    (state.Paths.Length > sources.Length ? "\nЧасть путей не показана." : "");
                if (state.SaveInterrupted) window.ShowRecoveredSources(summary);
                else window.TrackDraft(slot, summary);
                window.ShowDialog();
                opened = !state.SaveInterrupted && editor.Current is not null;
            }
        });
        if (opened) await vm.RefreshCommand.ExecuteAsync(null);
    }

    private static string DraftSourceStatus(string path)
    {
        try { return File.Exists(LocalJournal.LocalPath(path, Environment.CurrentDirectory)) ? "найден" : "не найден"; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
        { return "не проверен"; }
    }
    private async void OnNewDocument(object sender, RoutedEventArgs e)
    {
        if (CustomerOrdersTab.IsSelected) await OpenCustomerOrder(null);
        else await OpenDocument(null);
    }
    private async void OnCreateBasedOn(object sender, RoutedEventArgs e) { if (vm.SelectedDocument is { } row) await OpenDocument(row.Id, createBasedOn: true); }
    private async void OnOpenDocument(object sender, RoutedEventArgs e)
    {
        if (CustomerOrdersTab.IsSelected)
        {
            if (CustomerOrdersGrid.SelectedItem is CustomerOrderInfo order) await OpenCustomerOrder(order);
        }
        else if (vm.SelectedDocument is { } row) await OpenDocument(row.Id);
    }
    private void CanCreateDocument(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = vm.IsIdle;
    private void CanOpenDocument(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = vm.IsIdle &&
        (CustomerOrdersTab?.IsSelected == true ? CustomerOrdersGrid.SelectedItem is CustomerOrderInfo : vm.SelectedDocument is not null);
    private void CanRefresh(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = vm.IsIdle;
    private async void OnRefresh(object sender, ExecutedRoutedEventArgs e)
    {
        if (CustomerOrdersTab.IsSelected) await RefreshCustomerOrders();
        else await vm.RefreshCommand.ExecuteAsync(null);
    }
    private void OnFocusSearch(object sender, ExecutedRoutedEventArgs e)
    {
        if (vm.IsBusy) return;
        if (CustomerOrdersTab.IsSelected)
        {
            CustomerOrderSearch.Focus(); CustomerOrderSearch.SelectAll();
            return;
        }
        Tabs.SelectedItem = vm.IsTripOrder ? TripOrdersTab : vm.IsOrder ? OrdersTab : vm.IsMemo ? MemoTab : vm.IsOutgoing ? OutgoingTab : JournalTab;
        Tabs.UpdateLayout(); SearchBox.Focus(); SearchBox.SelectAll();
    }
    private void OnFilters(object sender, RoutedEventArgs e)
    {
        if (vm.IsIdle) new SearchFiltersWindow(vm) { Owner = this }.ShowDialog();
    }

    private void OnEmptyAction(object sender, RoutedEventArgs e)
    {
        if (vm.AppliedConditions.Count == 0) OnNewDocument(sender, e);
        else OnFilters(sender, e);
    }

    private void OnConditionSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) UpdateConditions();
    }

    private void UpdateConditions()
    {
        var conditions = vm.AppliedConditions;
        var shown = Math.Clamp((int)((ConditionBar.ActualWidth - 288) / 208), 0, Math.Min(3, conditions.Count));
        ConditionChips.ItemsSource = conditions.Take(shown);
        AppliedFiltersStatus.Visibility = shown == 0 ? Visibility.Visible : Visibility.Hidden;
        var menu = MoreConditions.ContextMenu;
        menu.Items.Clear();
        foreach (var condition in conditions.Skip(shown))
        {
            var item = new MenuItem { Header = new TextBlock { Text = condition.Label, MaxWidth = 320, TextTrimming = TextTrimming.CharacterEllipsis },
                ToolTip = condition.Label, DataContext = condition };
            System.Windows.Automation.AutomationProperties.SetName(item, $"Снять условие: {condition.Label}");
            item.Click += OnRemoveCondition;
            menu.Items.Add(item);
        }
        MoreConditions.Content = shown == 0 ? $"Снять · {conditions.Count}" : $"Ещё {conditions.Count - shown}";
        MoreConditions.Visibility = shown < conditions.Count ? Visibility.Visible : Visibility.Collapsed;
        EmptyAction.Content = conditions.Count == 0 ? "Создать документ" : "Изменить условия";
        EmptyAction.Tag = conditions.Count == 0 ? "Plus" : "FilterVariant";
    }

    private async void OnRemoveCondition(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MainViewModel.Condition condition }) await vm.RemoveCondition(condition.Key);
    }

    private void OnRowMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.CursorLeft == -1 && e.CursorTop == -1)
        {
            e.Handled = !vm.IsIdle || vm.SelectedDocument is null;
            return;
        }
        if (!vm.IsIdle || e.OriginalSource is not Visual source ||
            FindParent<DataGridCell>(source) is not { DataContext: DocumentRow row } cell)
        {
            e.Handled = true;
            return;
        }
        DocumentsGrid.SelectedItem = row;
        DocumentsGrid.CurrentCell = new DataGridCellInfo(row, cell.Column);
        cell.Focus();
    }

    private void OnCopyNumber(object sender, RoutedEventArgs e) => CopyText(vm.SelectedDocument?.DisplayNumber);

    private void OnCopyCell(object sender, RoutedEventArgs e)
    {
        if (vm.SelectedDocument is not { } row || DocumentsGrid.CurrentCell.Column is not { } column) return;
        CopyText(column == ArchiveColumn ? row.IsArchived ? "В архиве" : "Текущий"
            : column.OnCopyingCellClipboardContent(row)?.ToString());
    }

    private static void CopyText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            MessageBox.Show("Ячейка пуста. Буфер обмена не изменён.", "Журнал");
            return;
        }
        try { Clipboard.SetText(value); }
        catch (System.Runtime.InteropServices.ExternalException) { MessageBox.Show("Буфер обмена занят. Повторите копирование.", "Журнал"); }
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && QuickPreview.IsVisible) OnCloseQuickPreview(sender, e);
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && DocumentsGrid.IsKeyboardFocusWithin) OnCopyCell(sender, e);
        else return;
        e.Handled = true;
    }
    private async void OnDocumentDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindParent<DataGridRow>(source) is not null && vm.SelectedDocument is { } row) await OpenDocument(row.Id);
    }

    private async void OnQuickPreview(object sender, RoutedEventArgs e)
    {
        if (!vm.IsIdle || vm.SelectedDocument is not { } row) return;
        if (DocumentListPane.ActualWidth < QuickPreviewMinimumWidth) { await OpenDocument(row.Id); return; }
        if (!QuickPreview.IsVisible)
        {
            PreviewColumn.MinWidth = 292;
            PreviewColumn.Width = new GridLength(previewWidth);
            QuickPreview.Visibility = Visibility.Visible;
            if (SystemParameters.ClientAreaAnimation)
                QuickPreview.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)) { FillBehavior = FillBehavior.Stop });
        }
        FocusRow();
        await LoadQuickPreview();
    }

    private void OnCloseQuickPreview(object sender, RoutedEventArgs e)
    {
        HideQuickPreview();
        FocusRow();
    }

    private void FocusRow()
    {
        if (vm.SelectedDocument is not { } row) { DocumentsGrid.Focus(); return; }
        var column = DocumentsGrid.CurrentColumn is { Visibility: Visibility.Visible } current ? current : DocumentsGrid.Columns[0];
        DocumentsGrid.CurrentCell = new DataGridCellInfo(row, column);
        DocumentsGrid.ScrollIntoView(row, column);
        DocumentsGrid.UpdateLayout();
        if (column.GetCellContent(row) is { } content && FindParent<DataGridCell>(content) is { } cell) cell.Focus();
        else DocumentsGrid.Focus();
    }

    private void OnDocumentListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || QuickPreview is null) return;
        var wide = e.NewSize.Width >= QuickPreviewMinimumWidth;
        PreviewAction.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        if (!wide && QuickPreview.Visibility == Visibility.Visible)
        {
            var restore = QuickPreview.IsKeyboardFocusWithin;
            HideQuickPreview();
            if (restore) FocusRow();
        }
        PreviewColumn.MaxWidth = Math.Max(292, e.NewSize.Width - 652);
    }

    private void HideQuickPreview()
    {
        previewRequest++;
        previewWidth = Math.Max(292, PreviewColumn.ActualWidth);
        PreviewColumn.MinWidth = 0;
        PreviewColumn.Width = new GridLength(0);
        QuickPreview.Visibility = Visibility.Collapsed;
        QuickPreviewBody.DataContext = null;
    }

    private async Task LoadQuickPreview()
    {
        var request = ++previewRequest;
        PreviewScroll.ScrollToHome();
        QuickPreviewBody.DataContext = null;
        if (vm.SelectedDocument is not { } row) { QuickPreviewStatus.Text = "Выберите документ в таблице."; return; }
        QuickPreviewStatus.Text = "Читаем карточку…";
        try
        {
            var detail = await vm.Journal.GetDocument(row.Id);
            if (request != previewRequest || vm.SelectedDocument?.Id != row.Id) return;
            string EmployeeName(Guid? id) => vm.Staff.FirstOrDefault(e => e.Id == id)?.FullName ?? "";
            QuickPreviewBody.DataContext = new
            {
                Identity = $"№ {detail.DisplayNumber} · {detail.RegistrationDate:dd.MM.yyyy} · {(detail.IsArchived ? "В архиве" : "Текущий")}",
                Heading = !string.IsNullOrWhiteSpace(detail.Title) ? detail.Title
                    : detail.IsMemo ? Memo.TypeName(detail.MemoType) : "Без названия",
                CopyStatus = $"Общая копия: {row.SharedCopyStatus}",
                Details = string.Join("\n", new[]
                {
                    Labeled("Отправитель", detail.Sender), Labeled("Кому", detail.Recipient), Labeled("Исполнитель", detail.Executor),
                    Labeled("№ входящего", detail.IncomingNumber), Labeled("Дата входящего", detail.IncomingDate?.ToString("dd.MM.yyyy") ?? ""),
                    Labeled("Автор", EmployeeName(detail.AuthorId)),
                    Labeled("Кому передана", detail.TransferredToId.HasValue ? EmployeeName(detail.TransferredToId) : detail.TransferredTo),
                    Labeled("Получатели платежа", detail.PaymentRecipient), Labeled("Сумма, руб.", Memo.Amount(detail.AmountKopecks)),
                    Labeled("Разработчик", detail.DeveloperId.HasValue ? EmployeeName(detail.DeveloperId) : detail.Developer),
                     Labeled("Командируемые", string.Join(", ", detail.Trips
                         .Select(t => t.EmployeeId.HasValue ? EmployeeName(t.EmployeeId) : t.FullName).Where(n => n.Length > 0))),
                    Labeled("Сотрудники", string.Join(", ", detail.Employees.Select(e => EmployeeName(e.EmployeeId)).Where(n => n.Length > 0))),
                    row.IsTripOrder ? "Действия относятся ко всему приказу." : ""
                }.Where(v => v.Length > 0)),
                detail.Content,
                FilesHeading = detail.Attachments.Count == 0 ? "Нет вложений" : $"Вложения: {detail.Attachments.Count}",
                Files = detail.Attachments.Select(a => a.FileName).ToArray()
            };
            QuickPreviewStatus.Text = "";
        }
        catch (Exception)
        {
            if (request == previewRequest) QuickPreviewStatus.Text = "Не удалось прочитать карточку. Откройте её из журнала.";
        }
    }

    private static string Labeled(string label, string value) =>
        string.IsNullOrWhiteSpace(value) ? "" : $"{label}: {value}";
    private static T? FindParent<T>(DependencyObject item) where T : DependencyObject
    {
        for (var current = item; current is not null; current = VisualTreeHelper.GetParent(current)) if (current is T match) return match;
        return null;
    }

    private async void OnCustomerOrderSearch(object sender, RoutedEventArgs e) => await SearchCustomerOrders();
    private async void OnCustomerOrderSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SearchCustomerOrders();
    }
    private Task SearchCustomerOrders() => RefreshCustomerOrders(1, CustomerOrderSearch.Text);
    private async void OnRefreshCustomerOrders(object sender, RoutedEventArgs e) => await RefreshCustomerOrders();
    private async void OnPreviousCustomerOrderPage(object sender, RoutedEventArgs e) => await RefreshCustomerOrders(customerOrderPage - 1);
    private async void OnNextCustomerOrderPage(object sender, RoutedEventArgs e) => await RefreshCustomerOrders(customerOrderPage + 1);
    private void OnCustomerOrderSelectionChanged(object sender, SelectionChangedEventArgs e) => CommandManager.InvalidateRequerySuggested();
    private async void OnCustomerOrderDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindParent<DataGridRow>(source) is { Item: CustomerOrderInfo order })
            await OpenCustomerOrder(order);
    }
    private Task OpenCustomerOrder(CustomerOrderInfo? order) => vm.Work(async () =>
    {
        var card = new CustomerOrderWindow(vm.Journal, order) { Owner = this };
        card.ShowDialog();
        await LoadCustomerOrders(customerOrderPage, appliedCustomerOrderSearch, card.Order?.Id);
    });
    private Task RefreshCustomerOrders(int? page = null, string? text = null) => vm.Work(() =>
        LoadCustomerOrders(page ?? customerOrderPage, text ?? appliedCustomerOrderSearch, (CustomerOrdersGrid.SelectedItem as CustomerOrderInfo)?.Id));
    private async Task LoadCustomerOrders(int page, string text, Guid? selected)
    {
        var (result, pages) = await CustomerOrderPaging.Load(page, n => vm.Journal.SearchCustomerOrders(text, n));
        customerOrderPage = result.PageNumber; appliedCustomerOrderSearch = text;
        CustomerOrdersGrid.ItemsSource = result.Items;
        CustomerOrdersGrid.SelectedItem = result.Items.FirstOrDefault(o => o.Id == selected);
        CommandManager.InvalidateRequerySuggested();
        PreviousCustomerOrderPage.IsEnabled = customerOrderPage > 1;
        NextCustomerOrderPage.IsEnabled = customerOrderPage < pages;
        CustomerOrderStatus.Text = $"Найдено: {result.Total}";
        CustomerOrderPageStatus.Text = $"Страница {customerOrderPage} из {pages}";
        EmptyProjects.Text = result.Total != 0 ? "" : string.IsNullOrWhiteSpace(text)
            ? "Проектов пока нет. Нажмите «Создать проект»."
            : "Проекты не найдены. Измените запрос и нажмите «Найти».";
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
        await vm.Work(async () => new RegisteredMailSettingsWindow(vm.Journal, await vm.Journal.RegisteredMailParent()) { Owner = this }.ShowDialog());
    }

    private async void OnNetworkQueue(object sender, RoutedEventArgs e) => await vm.Work(() =>
    {
        new NetworkQueueWindow(vm.Journal, () => networkRetryWarning, warning => networkRetryWarning = warning)
            { Owner = this }.ShowDialog();
        return Task.CompletedTask;
    });

    private async void OnBackup(object sender, RoutedEventArgs e)
    {
        await vm.Work(() => { new BackupWindow(vm.Journal) { Owner = this }.ShowDialog(); return Task.CompletedTask; });
        UpdateBackupReminder();
    }

    private async void OnCheckUpdate(object sender, RoutedEventArgs e)
    {
        if (vm.IsBusy || Application.Current is not App app) return;
        string? restartStage = null;
        await vm.Work(async () =>
        {
            var install = InstalledJournal.Find();
            if (install is null || !install.IsThisClient(Environment.ProcessPath) || !JournalUpdater.HasHost)
                throw new IOException("Обновление доступно только для журнала, установленного через установщик с поддержкой обновлений.");
            var publicKey = UpdatePackage.PublicKey()
                ?? throw new IOException("Эта сборка не подключена к подписанным обновлениям.");
            await Task.Run(install.RequirePrivateInstall);
            var current = install.Version;
            var schema = await Task.Run(LocalJournal.UpdateSchema);
            var update = await JournalUpdater.Check(publicKey);
            if (update is null || update.Package.Version <= current)
            {
                MessageBox.Show(this, "Подписанного обновления для этой версии пока нет.", "Обновление журнала");
                return;
            }
            if (!update.Package.AppliesTo(current, schema))
                throw new IOException("Новая версия использует другую схему базы. Установите её вручную после проверки резервной копии.");
            if (MessageBox.Show(this, $"Доступна версия {update.Package.Version}. Журнал скачает обновление, создаст проверенную резервную копию и перезапустится.\n\nПродолжить?",
                "Обновление журнала", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;

            InstalledJournal.RequireOtherClientsClosed(Environment.ProcessId);
            var stage = await JournalUpdater.Download(update);
            await vm.Journal.CreateUpdateBackup(JournalUpdater.BackupDestination(current));
            UpdateBackupReminder();
            await JournalUpdater.PrepareRestart(install, stage, current, schema);
            restartStage = stage;
        });
        if (restartStage is null) return;
        app.UpdateStage = restartStage;
        Close();
        if (IsVisible) app.UpdateStage = null;
    }

    private void UpdateBackupReminder()
    {
        var now = DateTimeOffset.UtcNow;
        BackupReminder.Visibility = vm.Journal.LastVerifiedBackupUtc is { } date && date <= now && date > now.AddDays(-7)
            ? Visibility.Collapsed : Visibility.Visible;
    }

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
            var document = CreatePrintDocument(rows, vm.AppliedFilter, vm.WindowTitle, new Size(dialog.PrintableAreaWidth, dialog.PrintableAreaHeight));
            dialog.PrintDocument(((IDocumentPaginatorSource)document).DocumentPaginator, vm.WindowTitle);
        });
    }

    internal static FlowDocument CreatePrintDocument(IReadOnlyList<DocumentRow> rows, DocumentFilter filter, string title, Size pageSize)
    {
        var document = new FlowDocument { FontFamily = new FontFamily("Segoe UI"), FontSize = 10, PagePadding = new Thickness(20),
            PageWidth = pageSize.Width, PageHeight = pageSize.Height, ColumnWidth = pageSize.Width };
        document.Blocks.Add(new Paragraph(new Bold(new Run($"{title} · {DateTime.Now:dd.MM.yyyy HH:mm} · записей: {rows.Count}"))));
        var table = new Table { CellSpacing = 0, Margin = new Thickness(0) };
        var weights = filter.IsTripOrder ? new[] { 65, 75, 150, 150, 75, 75, 110, 170, 45 }
            : filter.IsOrder ? new[] { 65, 75, 300, 170, 45 } : new[] { 65, 75, 110, 130, 300, 170, 45 };
        var contentWidth = pageSize.Width - document.PagePadding.Left - document.PagePadding.Right;
        var totalWeight = weights.Sum();
        // FlowDocument tables interpret Star as percentages capped at 100, not Grid-style weights.
        foreach (var weight in weights) table.Columns.Add(new TableColumn { Width = new GridLength(contentWidth * weight / totalWeight) });
        var group = new TableRowGroup(); table.RowGroups.Add(group);
        group.Rows.Add(PrintRow(filter.IsTripOrder
            ? ["№ / год", "Дата приказа", "Название", "Командируемый", "Поездка с", "Поездка по", "Город", "Организация", "Архив"]
            : filter.IsOrder
            ? ["№ / год", "Регистрация", "Тема приказа", "Разработчик", "Архив"]
            : filter.IsMemo
            ? ["№ / год", "Регистрация", "Тип / автор", "Кому передана", "Платёж / общая сумма", "Тема", "Архив"]
            : filter.IsOutgoing
            ? ["№ / год", "Дата", "ФИО исполнителя", "Кому", "Тема / содержание", "Сотрудники / передача", "Архив"]
            : ["№/год", "Регистрация", "Входящий", "Отправитель", "Название / содержание", "Сотрудники / передача", "Архив"], true));
        foreach (var row in rows) group.Rows.Add(PrintRow(PrintValues(row), false));
        document.Blocks.Add(table);
        return document;
    }

    internal static string[] PrintValues(DocumentRow row) => row.IsTripOrder
        ? [$"{row.DisplayNumber} / {row.Year}", row.RegistrationDate.ToString("dd.MM.yyyy"), row.Title, row.TripEmployee,
            row.TripFrom?.ToString("dd.MM.yyyy") ?? "", row.TripTo?.ToString("dd.MM.yyyy") ?? "", row.TripCity, row.TripOrganization, row.IsArchived ? "Да" : "Нет"]
        : row.IsOrder
        ? [$"{row.DisplayNumber} / {row.Year}", row.RegistrationDate.ToString("dd.MM.yyyy"), row.Title, row.Developer, row.IsArchived ? "Да" : "Нет"]
        : row.IsMemo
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
