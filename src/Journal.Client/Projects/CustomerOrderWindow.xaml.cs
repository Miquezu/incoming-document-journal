using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Journal.Contracts;
using Journal.Data;
using Microsoft.Win32;

namespace Journal.Client;

public partial class CustomerOrderWindow : Window
{
    private readonly LocalJournal journal;
    private bool working;
    private bool deleted;
    private bool choosing;
    private bool appliedOutgoing;
    private string appliedSearch = "";
    private string materialSearch = "";
    private string? documentLoadError;
    private string? attachmentLoadError;
    private string? networkCopyStatus;
    private IReadOnlyList<CustomerOrderDocumentRow> documents = [];
    private IReadOnlyList<CustomerOrderAttachmentInfo> attachments = [];
    private readonly List<MaterialRow> materials = [];
    private readonly ListCollectionView materialView;
    private int page = 1;
    public CustomerOrderInfo? Order { get; private set; }

    internal sealed record MaterialRow(CustomerOrderDocumentRow? Document, CustomerOrderAttachmentInfo? File)
    {
        public (bool File, Guid Id) Key => File is { } file ? (true, file.Id) : (false, Document!.Id);
        public string Title => File?.FileName ?? Document!.Title;
        public string Kind => Document?.Section ?? "Файл";
        public DateOnly? Date => Document?.RegistrationDate ?? File?.FileDate;
        public string Details => Document is { } doc
            ? $"№ {doc.DisplayNumber} · {doc.Party}{(doc.IsArchived ? " · Архив" : "")}"
            : $"{File!.Size:N0} байт · Ручная копия: {File.CopyStatus}";
        public string SearchText => Document is { } document ? $"{Title} {document.Party} {document.DisplayNumber}" : Title;
    }

    public CustomerOrderWindow(LocalJournal journal, CustomerOrderInfo? order)
    {
        this.journal = journal;
        InitializeComponent();
        materialView = new ListCollectionView(materials);
        materialView.SortDescriptions.Add(new SortDescription(nameof(MaterialRow.Title), ListSortDirection.Ascending));
        materialView.Filter = item => item is MaterialRow row &&
            (MaterialKind.SelectedIndex != 1 || row.Document is not null) &&
            (MaterialKind.SelectedIndex != 2 || row.File is not null) &&
            row.SearchText.ToLowerInvariant().Contains(materialSearch, StringComparison.Ordinal);
        MaterialGrid.ItemsSource = materialView;
        MaterialTitleColumn.SortDirection = ListSortDirection.Ascending;
        if (order is not null)
        {
            Apply(order);
            ProjectRequisites.IsExpanded = false;
        }
        else Status.Text = "Сохраните проект, чтобы добавлять файлы и привязывать зарегистрированные документы.";
    }

    private void Apply(CustomerOrderInfo order)
    {
        Order = order;
        ProjectHeading.Text = order.Title;
        OrderTitle.Text = order.Title; Customer.Text = order.Customer;
        OrderNumber.Text = order.Number; Description.Text = order.Description;
    }

    private CustomerOrderWrite Draft => new(OrderTitle.Text, Customer.Text, OrderNumber.Text, Description.Text);
    private bool IsDirty => Draft != (Order is { } order ? new CustomerOrderWrite(order.Title, order.Customer, order.Number, order.Description) : new("", "", "", ""));
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (working) e.Cancel = true;
        else if (!deleted && IsDirty && MessageBox.Show(this, "Закрыть без сохранения правок реквизитов проекта? Изменения связей и файлов уже сохранены.",
                     "Карточка проекта", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            e.Cancel = true;
    }
    private void OnClose(object sender, RoutedEventArgs e) => Close();
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Order is not null) await Work(ShowProject);
        else OrderTitle.Focus();
    }
    private async void OnSave(object sender, RoutedEventArgs e) => await Work(async () =>
    {
        var isNew = Order is null;
        Apply(await journal.SaveCustomerOrder(Order?.Id, Order?.Version ?? 0, Draft));
        if (isNew)
        {
            ProjectRequisites.IsExpanded = false;
            await ShowProject();
        }
    });

    private async void OnDeleteProject(object sender, RoutedEventArgs e)
    {
        await Work(async () =>
        {
            if (Order is not { } order) return;
            var confirm = await journal.PrepareCustomerOrderDeletion(order.Id, order.Version);
            if (Ui.ConfirmDeletion(this,
                $"Окончательно удалить проект «{order.Title}» и его локальные файлы?\nСвязанные документы останутся в журналах. Ручные локальные копии вне журнала сохранятся.") is not { } deleteNetwork) return;
            await confirm(deleteNetwork);
            deleted = true;
            Order = null;
        });
        if (deleted) Close();
    }

    private async Task ShowProject()
    {
        ProjectMaterials.Visibility = Visibility.Visible;
        Status.Text = "";
        MaterialStatus.Text = "Загрузка материалов проекта…";
        await Task.WhenAll(LoadLinked(), ShowAttachments(), LoadNetworkStatus());
    }

    private async Task LoadLinked(Guid? selection = null)
    {
        if (Order is not { } order) return;
        try
        {
            documents = await journal.CustomerOrderDocuments(order.Id);
            documentLoadError = null;
        }
        catch (Exception ex)
        {
            documents = [];
            documentLoadError = $"Не удалось загрузить документы проекта. {ex.Message}";
        }
        RefreshMaterials(selection is { } id ? (false, id) : null);
    }

    private async Task ShowMaterials(Guid? selection = null)
    {
        choosing = false;
        CandidatePanel.Visibility = Visibility.Collapsed;
        MaterialsPanel.Visibility = Visibility.Visible;
        Status.Text = "";
        await Task.WhenAll(LoadLinked(selection), LoadNetworkStatus());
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
        MaterialsPanel.Visibility = Visibility.Collapsed;
        CandidatePanel.Visibility = Visibility.Visible;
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
    private async void OnShowMaterials(object sender, RoutedEventArgs e)
    {
        if (!choosing || working) return;
        await Work(() => ShowMaterials());
        if (!choosing) RestoreMaterialsFocus();
    }
    private async void OnReloadDocuments(object sender, RoutedEventArgs e) => await Work(() => LoadLinked());
    private void OnCandidateSelection(object sender, SelectionChangedEventArgs e) =>
        LinkAction.IsEnabled = MailGrid.SelectedItem is CustomerOrderDocumentRow;

    private async void OnCandidateDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(MailGrid, source) is DataGridRow { Item: CustomerOrderDocumentRow row })
            await Link(row);
    }
    private async void OnCandidateKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || MailGrid.SelectedItem is not CustomerOrderDocumentRow row) return;
        e.Handled = true;
        await Link(row);
    }
    private async void OnOpen(object sender, RoutedEventArgs e)
    {
        if (MaterialGrid.SelectedItem is MaterialRow material) await OpenMaterial(material);
    }
    private async void OnLink(object sender, RoutedEventArgs e)
    {
        if (MailGrid.SelectedItem is CustomerOrderDocumentRow row) await Link(row);
    }
    private async Task Link(CustomerOrderDocumentRow row)
    {
        if (working || !choosing || Order is not { } order) return;
        await Work(async () =>
        {
            await journal.LinkCustomerOrderDocument(order.Id, row.Id);
            await ShowMaterials(row.Id);
        });
        if (!choosing) RestoreMaterialsFocus(row.Id);
    }

    private void RestoreMaterialsFocus(Guid? linked = null)
    {
        if (!IsActive || Keyboard.FocusedElement is FrameworkElement { IsVisible: true, IsEnabled: true } focused &&
            !ReferenceEquals(focused, this)) return;
        if (linked is { } id && MaterialGrid.SelectedItem is MaterialRow { Document.Id: var selected } row && id == selected)
        {
            MaterialGrid.ScrollIntoView(row);
            MaterialGrid.UpdateLayout();
            if (MaterialGrid.ItemContainerGenerator.ContainerFromItem(row) is DataGridRow container && container.Focus()) return;
            if (MaterialGrid.Focus()) return;
        }
        ChooseDocumentAction.Focus();
    }

    private void OnMaterialSearchSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        var compact = e.NewSize.Width < 500;
        Grid.SetRow(MaterialKind, compact ? 1 : 0);
        Grid.SetColumn(MaterialKind, compact ? 0 : 2);
        MaterialKind.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
    }

    private Task OpenDocument(CustomerOrderDocumentRow row) => Work(async () =>
    {
        var document = await journal.GetDocument(row.Id);
        var editor = new DocumentEditorViewModel(journal, document, await journal.Employees(), viewOnly: true);
        new DocumentEditorWindow(editor) { Owner = this }.ShowDialog();
    });

    private async void OnMaterialDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Ui.ClickedRow<MaterialRow>(MaterialGrid, e) is { } material) await OpenMaterial(material);
    }
    private async void OnMaterialKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || MaterialGrid.SelectedItem is not MaterialRow material) return;
        e.Handled = true;
        await OpenMaterial(material);
    }

    private Task OpenMaterial(MaterialRow material) => material switch
    {
        { Document: { } row } => OpenDocument(row),
        { File: { } file } when Order is { } order =>
            Work(() => Ui.OpenLocalCopy(this, file.FileName, path => journal.DownloadProjectAttachment(order.Id, file.Id, path))),
        _ => Task.CompletedTask
    };

    private async void OnOpenFileLocation(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: MaterialRow { File: { } file } } || Order is not { } order) return;
        await Work(() => Ui.OpenFileLocation(file.FileName, (reveal, ct) => journal.RevealProjectNetworkFile(order.Id, file.Id, reveal, ct),
            path => journal.DownloadProjectAttachment(order.Id, file.Id, path)));
    }

    private async void OnUnlink(object sender, RoutedEventArgs e) => await Work(async () =>
    {
        if (Order is not { } order || MaterialGrid.SelectedItem is not MaterialRow { Document: { } row }) return;
        if (MessageBox.Show(this, $"Отвязать документ № {row.DisplayNumber} за {row.Year} год? Документ и его файлы останутся в журнале.",
                "Отвязать документ", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await journal.UnlinkCustomerOrderDocument(order.Id, row.Id);
        await Task.WhenAll(LoadLinked(), LoadNetworkStatus());
    });

    private async Task ShowAttachments(Guid? selection = null)
    {
        if (Order is not { } order) return;
        try
        {
            attachments = await journal.ProjectAttachments(order.Id);
            attachmentLoadError = null;
        }
        catch (Exception ex)
        {
            attachmentLoadError = $"Не удалось загрузить файлы проекта. {ex.Message}";
            attachments = [];
        }
        RefreshMaterials(selection is { } id ? (true, id) : null);
    }

    private async void OnReloadAttachments(object sender, RoutedEventArgs e) => await Work(() => ShowAttachments());

    private void RefreshMaterials((bool File, Guid Id)? selection)
    {
        selection ??= (MaterialGrid.SelectedItem as MaterialRow)?.Key;
        materials.Clear();
        materials.AddRange(documents.Select(d => new MaterialRow(d, null)));
        materials.AddRange(attachments.Select(f => new MaterialRow(null, f)));
        materialView.Refresh();
        MaterialGrid.SelectedItem = selection is { } key ? materialView.Cast<MaterialRow>().FirstOrDefault(row => row.Key == key) : null;
        UpdateMaterialActions();
    }

    private void OnMaterialKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (materialView is not null) FilterMaterials();
    }
    private void OnSearchMaterials(object sender, RoutedEventArgs e) => ApplyMaterialSearch();
    private void OnResetMaterials(object sender, RoutedEventArgs e)
    {
        MaterialSearch.Clear();
        materialSearch = "";
        if (MaterialKind.SelectedIndex != 0) MaterialKind.SelectedIndex = 0;
        else FilterMaterials();
    }
    private void OnMaterialSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ApplyMaterialSearch();
    }
    private void ApplyMaterialSearch()
    {
        materialSearch = MaterialSearch.Text.Trim().ToLowerInvariant();
        FilterMaterials();
    }
    private void FilterMaterials()
    {
        materialView.Refresh();
        UpdateMaterialActions();
    }

    private CustomerOrderAttachmentInfo? SelectedFile => (MaterialGrid.SelectedItem as MaterialRow)?.File;
    private void OnMaterialSelection(object sender, SelectionChangedEventArgs e) => UpdateMaterialActions();
    private void UpdateMaterialActions()
    {
        var file = SelectedFile;
        var document = (MaterialGrid.SelectedItem as MaterialRow)?.Document;
        OpenAction.Content = file is not null ? "Открыть файл" : "Открыть документ";
        OpenAction.Visibility = file is not null || document is not null ? Visibility.Visible : Visibility.Collapsed;
        MoreMaterialActions.IsEnabled = file is not null || document is not null;
        MaterialActionSeparator.Visibility = file is not null ? Visibility.Visible : Visibility.Collapsed;
        UnlinkAction.Visibility = document is not null ? Visibility.Visible : Visibility.Collapsed;
        DateAttachment.Visibility = DownloadAttachment.Visibility = CopyAttachment.Visibility = DeleteAttachment.Visibility =
            file is not null ? Visibility.Visible : Visibility.Collapsed;
        AddAttachment.IsEnabled = attachmentLoadError is null;
        ReloadAttachments.Visibility = attachmentLoadError is null ? Visibility.Collapsed : Visibility.Visible;
        ReloadDocuments.Visibility = documentLoadError is null ? Visibility.Collapsed : Visibility.Visible;
        CopyAttachment.IsEnabled = file?.State is ProjectAttachmentState.Local or ProjectAttachmentState.Prepared or ProjectAttachmentState.Published;
        DeleteAttachment.IsEnabled = file?.State is ProjectAttachmentState.Local or ProjectAttachmentState.Published or ProjectAttachmentState.DeletePending;
        MaterialsHeading.Text = $"Материалы проекта · {MaterialGrid.Items.Count} из {materials.Count}";
        var summary = !MaterialGrid.Items.IsEmpty ? "Файлы и связи сохраняются сразу, отдельно от реквизитов проекта."
            : materials.Count > 0 ? "Материалы не найдены. Сбросьте поиск и вид материалов."
            : documentLoadError is null && attachmentLoadError is null ? "Добавьте файл или привяжите документ из журнала." : null;
        var details = file?.CopyFolder is { } folder ? $"Папка ручной копии: {folder}\nИмя копии: {file.CopyName}" : null;
        var notice = file?.State == ProjectAttachmentState.Prepared ? "Удаление недоступно до подтверждения публикации." : null;
        MaterialStatus.Text = string.Join("\n", new[] { documentLoadError, attachmentLoadError, notice, networkCopyStatus, details, summary }.OfType<string>());
    }

    private async Task LoadNetworkStatus()
    {
        if (Order is not { } order) return;
        try
        {
            var copy = await journal.ProjectNetworkStatus(order.Id);
            RetryNetworkCopies.Visibility = copy.Pending > 0 ? Visibility.Visible : Visibility.Collapsed;
            networkCopyStatus = (copy.Pending > 0 ? $"Ожидают копирования: {copy.Pending}. {copy.Error}\n" : "") +
                (copy.Folder is { } folder ? $"Сетевые копии: {folder}" : "");
            if (string.IsNullOrEmpty(networkCopyStatus)) networkCopyStatus = null;
        }
        catch (Exception ex)
        {
            networkCopyStatus = "Не удалось проверить сетевые копии. " + ex.Message;
            RetryNetworkCopies.Visibility = Visibility.Visible;
        }
        UpdateMaterialActions();
    }

    private async void OnRetryNetworkCopies(object sender, RoutedEventArgs e) => await Work(async () =>
    {
        if (Order is not { } order) return;
        await journal.RetryProjectNetworkCopy(order.Id);
        await LoadNetworkStatus();
    });

    private async void OnAddAttachment(object sender, RoutedEventArgs e) => await Work(async () =>
    {
        if (Order is not { } order) return;
        var dialog = new OpenFileDialog { Title = "Добавить файл проекта", Filter = "Все файлы|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        var file = await journal.UploadProjectAttachment(order.Id, dialog.FileName);
        await Task.WhenAll(ShowAttachments(file.Id), LoadNetworkStatus());
    });

    private async void OnDownloadAttachment(object sender, RoutedEventArgs e) => await Work(async () =>
    {
        if (Order is not { } order || SelectedFile is not { } file) return;
        var dialog = new SaveFileDialog { FileName = file.FileName, Filter = "Все файлы|*.*", Title = "Скачать файл проекта (без перезаписи)",
            AddExtension = false, OverwritePrompt = false };
        if (dialog.ShowDialog(this) == true) await journal.DownloadProjectAttachment(order.Id, file.Id, dialog.FileName);
    });

    private async void OnDateAttachment(object sender, RoutedEventArgs e) => await Work(async () =>
    {
        if (Order is not { } order || SelectedFile is not { } file) return;
        var dialog = new ProjectAttachmentDateWindow(file) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try { await journal.SetProjectAttachmentDate(order.Id, file.Id, file.Revision, dialog.FileDate); }
        finally { await ShowAttachments(file.Id); }
    });

    private async void OnCopyAttachment(object sender, RoutedEventArgs e) => await Work(async () =>
    {
        if (Order is not { } order || SelectedFile is not { } file) return;
        var folder = file.CopyFolder;
        if (folder is null)
        {
            var dialog = new OpenFolderDialog { Title = "Выберите существующую локальную папку для копии проекта" };
            if (dialog.ShowDialog(this) != true) return;
            folder = dialog.FolderName;
        }
        if (MessageBox.Show(this, $"Проверить или создать копию файла «{file.FileName}»?\nПапка: {folder}\nИмя копии: {file.CopyName}\nСуществующий чужой файл не будет заменён.",
            "Копия файла проекта", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { await journal.CopyProjectAttachment(order.Id, file.Id, file.Revision, folder); }
        finally { await ShowAttachments(file.Id); }
    });

    private async void OnDeleteAttachment(object sender, RoutedEventArgs e) => await Work(async () =>
    {
        if (Order is not { } order || SelectedFile is not { } file) return;
        var detail = file.CopyFolder is { } folder ? $"\nПри любом варианте удаления журнал проверит и удалит ручную копию перед локальным вложением.\nПапка: {folder}\nИмя копии: {file.CopyName}\nПри ошибке локальное вложение останется." : "";
        if (Ui.ConfirmDeletion(this, $"Удалить файл проекта «{file.FileName}»?{detail}") is not { } deleteNetwork) return;
        try { await journal.DeleteProjectAttachment(order.Id, file.Id, file.Revision, deleteNetwork); }
        finally { await Task.WhenAll(ShowAttachments(file.Id), LoadNetworkStatus()); }
    });

    private async Task Work(Func<Task> action)
    {
        if (working) return;
        working = true;
        ProjectRequisites.IsEnabled = ProjectMaterials.IsEnabled = false;
        try { await Ui.Run(action); }
        finally
        {
            working = false;
            ProjectRequisites.IsEnabled = ProjectMaterials.IsEnabled = true;
        }
    }
}
