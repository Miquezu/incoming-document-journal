using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Journal.Contracts;
using Journal.Data;
using Microsoft.Win32;

namespace Journal.Client;

public sealed class FileSizeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        long n when n >= 1L << 30 => $"{n / (double)(1L << 30):0.#} ГиБ",
        long n when n >= 1 << 20 => $"{n / (double)(1 << 20):0.#} МиБ",
        long n when n >= 1024 => $"{n / 1024d:0.#} КиБ",
        long n => $"{n} Б",
        _ => ""
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public partial class DocumentEditorWindow : Window
{
    private readonly DocumentEditorViewModel vm;
    private DraftRecovery? draft;
    private DispatcherTimer? draftTimer;
    private bool draftInterrupted;
    private readonly CancellationTokenSource duplicateCancellation = new();
    private readonly Queue<(Guid Id, string Path, long Size)> duplicateCandidates = new();
    private readonly Dictionary<Guid, (Guid DocumentId, string Name)> duplicateMatches = [];
    private bool checkingDuplicates;
    private bool needsInitialCopyConfirmation;
    public DocumentEditorWindow(DocumentEditorViewModel vm)
    {
        this.vm = vm;
        needsInitialCopyConfirmation = vm.Current is null;
        InitializeComponent(); DataContext = vm;
        vm.DraftChanged += () => FormNotice.Visibility = Visibility.Collapsed;
        if (vm.IsNew && vm.IsIncoming && !vm.ViewOnly)
        {
            vm.IncomingFileStaged += QueueDuplicateCheck;
            vm.Attachments.CollectionChanged += (_, _) => RenderDuplicate();
        }
    }

    internal void TrackDraft(DraftRecovery? recovered = null, string? sources = null)
    {
        ShowRecoveredSources(sources);
        try { draft = recovered ?? DraftRecovery.Create(vm.Journal.DatabasePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowDraftNotice("Не удалось включить локальное восстановление черновика.");
            return;
        }
        draftTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(750) };
        draftTimer.Tick += (_, _) =>
        {
            draftTimer.Stop();
            if (!vm.IsNew || draftInterrupted) return;
            try { draft.Write(vm.CaptureDraft(false)); DraftNotice.Visibility = Visibility.Collapsed; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            { ShowDraftNotice("Не удалось обновить локальный черновик. Предыдущий снимок, если он был, сохранён."); }
        };
        vm.DraftChanged += () => { if (vm.IsNew) draftTimer.Start(); };
        vm.BeforeNewSave += () =>
        {
            draftTimer.Stop();
            if (!draft.PrepareSave(vm.CaptureDraft(false)))
                ShowDraftNotice("Не удалось создать снимок перед сохранением. Прежнего черновика больше нет, карточка сохраняется.");
            draftInterrupted = true;
        };
        vm.RegistrationRejected += () =>
        {
            draftInterrupted = false;
            draftTimer.Start();
        };
        if (vm.IsDirty) draftTimer.Start();
    }

    internal void ShowRecoveredSources(string? sources)
    {
        if (sources is null) return;
        RecoveredPaths.Text = sources;
        RecoveredSources.Visibility = Visibility.Visible;
    }

    private void ShowDraftNotice(string text)
    {
        DraftNotice.Text = text;
        DraftNotice.Visibility = Visibility.Visible;
        Ui.Announce(DraftNotice);
    }

    private async void QueueDuplicateCheck(Guid id, string path, long size)
    {
        if (duplicateCandidates.Count >= 8) return;
        duplicateCandidates.Enqueue((id, path, size));
        if (checkingDuplicates) return;
        checkingDuplicates = true;
        var ct = duplicateCancellation.Token;
        try
        {
            while (!ct.IsCancellationRequested && vm.IsNew && duplicateCandidates.TryDequeue(out var candidate))
            {
                if (!vm.IsStaged(candidate.Id)) continue;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    var match = await Task.Run(() => vm.Journal.FindIncomingDuplicate(candidate.Path, candidate.Size, timeout.Token), timeout.Token);
                    if (!ct.IsCancellationRequested && vm.IsNew && vm.IsStaged(candidate.Id) && match is { } document)
                    {
                        duplicateMatches[candidate.Id] = (document, Path.GetFileName(candidate.Path));
                        RenderDuplicate();
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or
                    InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException) { }
            }
        }
        finally { checkingDuplicates = false; }
    }

    private void RenderDuplicate()
    {
        var match = duplicateMatches.FirstOrDefault(entry => vm.IsStaged(entry.Key));
        DuplicatePanel.Visibility = vm.IsNew && match.Key != Guid.Empty ? Visibility.Visible : Visibility.Collapsed;
        if (DuplicatePanel.Visibility != Visibility.Visible) return;
        DuplicateNotice.Text = $"На момент проверки файл «{match.Value.Name}» совпал с вложением входящей карточки. Сохранение не заблокировано.";
        Ui.Announce(DuplicateNotice);
    }

    private async void OnOpenDuplicate(object sender, RoutedEventArgs e)
    {
        var match = duplicateMatches.FirstOrDefault(entry => vm.IsStaged(entry.Key));
        if (!vm.IsNew || match.Key == Guid.Empty) return;
        await vm.Work(async () =>
        {
            var document = await vm.Journal.GetDocument(match.Value.DocumentId);
            var staff = await vm.Journal.Employees();
            new DocumentEditorWindow(new DocumentEditorViewModel(vm.Journal, document, staff, viewOnly: true)) { Owner = this }.ShowDialog();
        });
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
    private void OnCanSave(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = vm.CanSave;
    private void OnCorrectRegistration(object sender, RoutedEventArgs e)
    {
        if (!vm.CanCorrectRegistration || vm.Current is null) return;
        var dialog = new RegistrationCorrectionWindow(vm.Journal, vm.Current) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Result is null) return;
        vm.Apply(dialog.Result);
        vm.IsDirty = false;
    }
    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (!vm.CanSave) return;
        FormNotice.Visibility = Visibility.Collapsed;
        await vm.SaveCommand.ExecuteAsync(null);
        if (vm.RegistrationNumberError is not null || vm.FormError is not null)
        {
            if (vm.FormError is { } message)
            {
                FormNotice.Text = message;
                FormNotice.Visibility = Visibility.Visible;
                Ui.Announce(FormNotice);
            }
            DocumentTabs.SelectedIndex = vm.ErrorField == nameof(vm.Trips) ? DocumentTabs.Items.IndexOf(TripsTab) : 0;
            Control field = vm.ErrorField switch
            {
                nameof(vm.RegistrationDate) => RegistrationDatePicker,
                nameof(vm.NomenclatureCode) => NomenclatureCodePicker,
                nameof(vm.MemoType) => MemoTypePicker,
                nameof(vm.Author) => MemoAuthorPicker,
                nameof(vm.PaymentRecipient) => PaymentRecipientBox,
                nameof(vm.AmountText) => AmountBox,
                nameof(vm.Title) => TitleBox,
                nameof(vm.Trips) => AddTripAction,
                _ => RegistrationNumberBox
            };
            UpdateLayout();
            field.BringIntoView();
            field.Focus();
            return;
        }
        if (draft is not null && vm.Current is not null && !vm.IsDirty)
        {
            try { draft.Clear(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { ShowDraftNotice("Документ сохранён, но временный черновик не удалось убрать."); }
        }
        if (needsInitialCopyConfirmation && vm.Current is not null && !vm.IsDirty)
        {
            needsInitialCopyConfirmation = false;
            await CopyShared();
        }
    }
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (vm.IsBusy) { e.Cancel = true; return; }
        if (vm.IsDirty && !Ui.Confirm("Закрыть карточку без сохранения изменений? Ещё не сохранённые вложения не будут прикреплены.")) { e.Cancel = true; return; }
        try { draft?.Clear(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowDraftNotice("Локальный снимок не удалён. Проверьте доступ к папке черновиков.");
            e.Cancel = MessageBox.Show(this, "Не удалось удалить локальный снимок черновика. Закрыть карточку и оставить снимок на диске?",
                "Закрытие карточки", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        draftTimer?.Stop();
        draft?.Dispose();
        duplicateCancellation.Cancel();
        duplicateCancellation.Dispose();
        vm.ReleaseRecognizedFiles();
        base.OnClosed(e);
    }

    private async void OnAddFiles(object sender, RoutedEventArgs e)
    {
        if (!vm.CanAddFiles) return;
        var dialog = new OpenFileDialog { Multiselect = true, Title = "Добавить файлы", Filter = "Все файлы|*.*" };
        if (dialog.ShowDialog(this) == true) await AddFilesAsync(dialog.FileNames);
    }

    private void OnDragFiles(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = vm.CanAddFiles && (e.AllowedEffects & DragDropEffects.Copy) != 0 && e.Data.GetDataPresent(DataFormats.FileDrop, false)
            ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void OnDropFiles(object sender, DragEventArgs e)
    {
        OnDragFiles(sender, e);
        if (e.Effects == DragDropEffects.Copy) await Ui.Run(() => DropFilesAsync(e.Data));
    }

    internal Task DropFilesAsync(IDataObject data) =>
        vm.CanAddFiles && data.GetData(DataFormats.FileDrop, false) is string[] { Length: > 0 } paths
            ? AddFilesAsync(paths) : Task.CompletedTask;

    private async Task AddFilesAsync(string[] paths)
    {
        if (!vm.CanAddFiles || paths.Length == 0) return;
        if (vm.Current is null)
        {
            await vm.AddNewCardFiles(paths);
            return;
        }
        await vm.Work(async () =>
        {
            await DocumentEditorViewModel.InspectFilesAsync(paths);
            var warnings = new HashSet<string>();
            var completed = 0;
            foreach (var path in paths)
            {
                vm.OperationProgress = $"Прикрепляем файл {completed + 1} из {paths.Length}";
                string? warning;
                try
                {
                    warning = await vm.Journal.Upload(vm.Current.Id, vm.Current.Version, path);
                    vm.Apply(await vm.Journal.GetDocument(vm.Current.Id));
                }
                catch (Exception ex)
                {
                    vm.SaveUncertain = true;
                    throw new InvalidOperationException($"Прикреплено: {completed} из {paths.Length}. Перед повтором проверьте в журнале, есть ли «{Path.GetFileName(path)}» среди вложений. {ex.Message}", ex);
                }
                completed++;
                if (warning is not null) warnings.Add(warning);
            }
            if (warnings.Count > 0) CopyWarning(string.Join(Environment.NewLine, warnings));
        });
    }

    private async void OnSuggestPdf(object sender, RoutedEventArgs e)
    {
        if (!vm.CanEdit || !vm.IsMail) return;
        var dialog = new OpenFileDialog { Title = "PDF для локальных подсказок", Filter = "PDF|*.pdf", Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        await SuggestFromPdf(dialog.FileName);
    }

    private async Task SuggestFromPdf(string path)
    {
        if (!vm.CanEdit || !vm.IsMail) return;
        PdfImportResult? result = null;
        await vm.Work(async () => result = await PdfImport.ReadFirstPageAsync(path));
        if (result is null || !vm.CanEdit) return;
        var preview = new PdfSuggestionsWindow(result, vm) { Owner = this, Title = "Проверка подсказок: " + Path.GetFileName(path) };
        if (preview.ShowDialog() != true || preview.Selection is not { } selection) return;
        var filled = new List<string>();
        if (selection.Sender is not null && !string.IsNullOrWhiteSpace(vm.IsOutgoing ? vm.Recipient : vm.Sender)) filled.Add(vm.IsOutgoing ? "кому" : "отправитель");
        if (selection.Title is not null && !string.IsNullOrWhiteSpace(vm.Title)) filled.Add("название");
        if (selection.IncomingDate.HasValue && vm.IncomingDate.HasValue) filled.Add("дата входящего");
        if (selection.IncomingNumber is not null && !string.IsNullOrWhiteSpace(vm.IncomingNumber)) filled.Add("№ входящего");
        if (filled.Count > 0 && !Ui.Confirm("Заменить уже заполненные поля выбранными подсказками?\n\n" + string.Join(", ", filled))) return;
        await Ui.Run(() => { vm.ApplyPdfImport(path, selection, replaceFilled: filled.Count > 0); return Task.CompletedTask; });
    }

    private async void OnSuggestWord(object sender, RoutedEventArgs e)
    {
        if (!vm.CanEdit || !vm.ShowWordImport) return;
        var picker = new OpenFileDialog { Title = "Выбрать файл Word", Filter = "Документы Word|*.doc;*.docx" };
        if (picker.ShowDialog(this) != true) return;
        await SuggestFromWord(picker.FileName);
    }

    private async void OnSuggestWordFromAttachment(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: AttachmentInfo file } && vm.StagedWordPath(file) is { } path)
            await SuggestFromWord(path, file);
    }

    private async Task SuggestFromWord(string path, AttachmentInfo? staged = null)
    {
        bool CanApply() => vm.CanEdit && vm.ShowWordImport && (staged is null || vm.StagedWordPath(staged) == path);
        if (!CanApply()) return;
        (string Text, FileStream? Input)? result = null;
        await vm.Work(async () => result = await vm.ReadWordPreview(path));
        if (result is not { } word) return;
        var input = word.Input;
        try
        {
            if (!CanApply()) return;
            if (string.IsNullOrWhiteSpace(word.Text))
            {
                MessageBox.Show(this, "В начале документа нет текста, доступного для выбора. Реквизиты можно ввести в карточке вручную.",
                    "Реквизиты из Word", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var preview = new WordSuggestionsWindow(Path.GetFileName(path), word.Text, canAttach: !vm.HasStagedFile(path)) { Owner = this };
            if (preview.ShowDialog() != true) return;
            var (party, title) = preview.Selection;
            var filled = new List<string>();
            if (party.Length > 0 && party != vm.Sender && !string.IsNullOrWhiteSpace(vm.Sender)) filled.Add("отправитель");
            if (title.Length > 0 && title != vm.Title && !string.IsNullOrWhiteSpace(vm.Title)) filled.Add("название");
            if (filled.Count > 0 && MessageBox.Show(this, "Заменить уже заполненные поля?\n\n" + string.Join(", ", filled),
                    "Реквизиты из Word", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (!CanApply()) return;
            await Ui.Run(() =>
            {
                if (input is not null && (preview.AttachFile || vm.HasStagedFile(path)))
                {
                    if (!vm.KeepWordPreviewFile(path, input, preview.AttachFile))
                        throw new InvalidOperationException("Вложение изменилось. Откройте реквизиты ещё раз.");
                    input = null;
                }
                vm.ApplyWordSuggestions(party, title, replaceFilled: filled.Count > 0);
                return Task.CompletedTask;
            });
        }
        finally { input?.Dispose(); }
    }

    private async void OnSharedCopy(object sender, RoutedEventArgs e) => await CopyShared();
    private Task CopyShared()
    {
        if (!vm.CanCopy || vm.Current is null) return Task.CompletedTask;
        return vm.Work(async () =>
        {
            string? warning;
            if (vm.Current.SharedCopy is null)
            {
                var root = await vm.Journal.RegisteredMailRoot(vm.Kind);
                if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException("Карточка сохранена локально. Общая папка не настроена: выберите её в настройках журнала, затем нажмите «Подтвердить регистрацию и копировать» на вкладке «Файлы».");
                if (!Ui.Confirm($"Карточка уже сохранена с номером № {vm.Current.DisplayNumber} за {vm.Current.Year} год. Подтвердить регистрацию и копирование всех её вложений?\n\nПапка: {Path.Combine(root, vm.Current.Year.ToString(System.Globalization.CultureInfo.InvariantCulture), vm.Current.FolderName)}\nДобавляемые впоследствии файлы тоже будут копироваться. Исходники останутся на месте. Доступ к копиям определяется правами Windows. Отказ не отменяет сохранение номера.")) return;
                warning = await vm.Journal.ConfirmSharedCopy(vm.Current.Id, vm.Current.Version, root);
            }
            else warning = await vm.Journal.RetrySharedCopy(vm.Current.Id);
            try { vm.ApplyCopyStatus(await vm.Journal.GetDocument(vm.Current.Id)); }
            finally { if (warning is not null) CopyWarning(warning); }
        });
    }
    private void CopyWarning(string error) => MessageBox.Show(this, "Карточка и успешно добавленные вложения сохранены локально. Общая копия не завершена. Не добавляйте те же файлы повторно. " +
        (vm.Current?.SharedCopy?.RegistrationMismatch == true
            ? "После исправления регистрационного года/номера или кода исходящего копирование остановлено. Используйте отдельное действие «Перенести папку…»/«Повторить перенос папки…» с подтверждением обоих путей. Не переименовывайте папку вручную."
            : vm.Current?.SharedCopy is not null ? "Используйте «Повторить копирование» на вкладке «Файлы»." : "") + "\n\n" + error,
        "Внимание: общая копия не завершена", MessageBoxButton.OK, MessageBoxImage.Warning);

    private async void OnMoveSharedFolder(object sender, RoutedEventArgs e)
    {
        if (!vm.CanMoveFolder || vm.Current is null) return;
        await vm.Work(async () =>
        {
            var document = vm.Current;
            if (MessageBox.Show(this, MoveConfirmation(document), "Подтверждение переноса папки", MessageBoxButton.YesNo,
                    MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            var warning = await vm.Journal.MoveSharedFolder(document.Id, new(document.Version, document.SharedCopy!.Folder, document.SharedCopy.MoveTargetFolder!));
            vm.ApplyCopyStatus(await vm.Journal.GetDocument(document.Id));
            MessageBox.Show(this, warning ?? "Путь общей папки подтверждён. Локальные вложения и исходники не перемещались. Отложенные вложения не копировались — для них отдельно нажмите «Повторить копирование».",
                warning is null ? "Путь папки подтверждён" : "Перенос требует повтора", MessageBoxButton.OK, warning is null ? MessageBoxImage.Information : MessageBoxImage.Warning);
        });
    }

    internal static string MoveConfirmation(DocumentDetail document) =>
        $"{(document.SharedCopy?.MovePending == true ? "Повторить/восстановить подтверждённый перенос" : "Перенести отдельную общую папку документа")} № {document.DisplayNumber} за {document.Year} год?\n\n" +
        $"ИЗ: {document.SharedCopy!.Folder}\nВ: {document.SharedCopy.MoveTargetFolder}\n\n" +
        "Поддерживается только локальная NTFS. Перенос по SMB/сетевому диску, на FAT/FAT32/exFAT и других ФС запрещён; сетевое копирование — отдельная операция.\n\n" +
        "Перемещается весь принадлежащий карточке каталог вместе с содержимым, не корень общей папки. Занятое назначение не заменяется, папки не объединяются. Локальные вложения и исходники остаются на месте. Копирование — отдельное действие после переноса. " +
        "Если прежняя папка отсутствует, создание новой папки не поддерживается, даже если прежняя ни разу не создавалась. Нужен администратор. Исчезнувшая или неоднозначная прежняя папка не заменяется пустой. " +
        "После сбоя повтор сверяет маркер и сохранённый идентификатор; уже выполненное переименование не повторяется вслепую. До завершения плана копирование, новое исправление регистрации и окончательное удаление карточки запрещены. Продолжить?";

    private async void OnDeleteFile(object sender, RoutedEventArgs e)
    {
        if (!vm.CanEdit || vm.SelectedAttachment is not { } file) return;
        if (vm.RemoveStagedFile(file)) return;
        if (!vm.CanManageFiles || vm.Current is not { } document ||
            Ui.ConfirmDeletion(this, $"Удалить локальное вложение «{file.FileName}»?") is not { } deleteNetwork) return;
        await vm.Work(async () =>
        {
            await Ui.DeleteWithRefresh(vm.Journal.DeleteFile(document.Id, file.Id, document.Version, deleteNetwork), deleteNetwork,
                async () => vm.ApplyCopyStatus(await vm.Journal.GetDocument(document.Id)));
            vm.Apply(await vm.Journal.GetDocument(document.Id));
        });
    }

    private async void OnDownloadFile(object sender, RoutedEventArgs e)
    {
        if (vm.Current is null || vm.SelectedAttachment is not { } file) return;
        var dialog = new SaveFileDialog { FileName = file.FileName, Filter = "Все файлы|*.*", Title = "Скачать файл", AddExtension = false };
        if (dialog.ShowDialog(this) != true) return;
        await vm.Work(() => vm.Journal.Download(vm.Current.Id, file.Id, dialog.FileName));
    }

    private async void OnOpenFile(object sender, RoutedEventArgs e)
    {
        if (vm.SelectedAttachment is { } file) await OpenFile(file);
    }

    private async void OnAttachmentDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Ui.ClickedRow<AttachmentInfo>(AttachmentsGrid, e) is { } file) await OpenFile(file);
    }

    private void OnAttachmentMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (vm.IsBusy || sender is not DataGridRow { Item: AttachmentInfo file, ContextMenu: { } menu })
        {
            e.Handled = true;
            return;
        }
        var saved = !vm.ViewOnly && vm.Current?.Attachments.Any(a => a.Id == file.Id) == true;
        var stagedWord = vm.StagedWordPath(file) is not null;
        ((MenuItem)menu.Items[0]).Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        ((MenuItem)menu.Items[1]).Visibility = stagedWord ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = !saved && !stagedWord;
    }

    private async void OnOpenFileLocation(object sender, RoutedEventArgs e)
    {
        if (vm.ViewOnly || sender is not MenuItem { DataContext: AttachmentInfo file } || vm.Current is not { } document ||
            !document.Attachments.Any(a => a.Id == file.Id)) return;
        await vm.Work(() => Ui.OpenFileLocation(file.FileName, (reveal, ct) => vm.Journal.RevealDocumentSharedFile(document.Id, file.Id, reveal, ct),
            path => vm.Journal.Download(document.Id, file.Id, path)));
    }

    private Task OpenFile(AttachmentInfo file) =>
        vm.Current is { } document && document.Attachments.Any(a => a.Id == file.Id)
            ? vm.Work(() => Ui.OpenLocalCopy(this, file.FileName, path => vm.Journal.Download(document.Id, file.Id, path)))
            : Task.CompletedTask;
}
