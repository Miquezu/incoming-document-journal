using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Journal.Contracts;
using Microsoft.Win32;

namespace Journal.Client;

public partial class DocumentEditorWindow : Window
{
    private readonly DocumentEditorViewModel vm;
    private bool needsInitialCopyConfirmation;
    public DocumentEditorWindow(DocumentEditorViewModel vm)
    {
        this.vm = vm;
        needsInitialCopyConfirmation = vm.Current is null;
        InitializeComponent(); DataContext = vm;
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
        await vm.SaveCommand.ExecuteAsync(null);
        if (needsInitialCopyConfirmation && vm.Current is not null && !vm.IsDirty)
        {
            needsInitialCopyConfirmation = false;
            await CopyShared();
        }
    }
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (vm.IsBusy) { e.Cancel = true; return; }
        if (vm.IsDirty && !Ui.Confirm("Закрыть карточку без сохранения изменений? Ещё не сохранённые вложения не будут прикреплены.")) e.Cancel = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        vm.ReleaseRecognizedPdfs();
        base.OnClosed(e);
    }

    private async void OnAddFiles(object sender, RoutedEventArgs e)
    {
        if (!vm.CanAddFiles) return;
        var dialog = new OpenFileDialog { Multiselect = true, Title = "Добавить файлы", Filter = "Все файлы|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        if (vm.Current is null)
        {
            await vm.AddNewCardFiles(dialog.FileNames);
            return;
        }
        await vm.Work(async () =>
        {
            var warnings = new HashSet<string>();
            foreach (var path in dialog.FileNames)
            {
                var warning = await vm.Journal.Upload(vm.Current.Id, vm.Current.Version, path);
                vm.Apply(await vm.Journal.GetDocument(vm.Current.Id));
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

    private async void OnSharedCopy(object sender, RoutedEventArgs e) => await CopyShared();
    private Task CopyShared()
    {
        if (!vm.CanCopy || vm.Current is null) return Task.CompletedTask;
        return vm.Work(async () =>
        {
            string? warning;
            if (vm.Current.SharedCopy is null)
            {
                var root = await vm.Journal.RegisteredMailRoot(vm.IsOutgoing, vm.IsMemo, vm.IsOrder, vm.IsTripOrder);
                if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException("Карточка сохранена локально. Общая папка не настроена: выберите её в настройках журнала, затем нажмите «Подтвердить регистрацию и копировать» на вкладке «Файлы».");
                if (!Ui.Confirm($"Карточка уже сохранена с номером № {vm.Current.DisplayNumber} за {vm.Current.Year} год. Подтвердить регистрацию и копирование всех её вложений?\n\nПапка: {Path.Combine(root, vm.Current.Year.ToString(System.Globalization.CultureInfo.InvariantCulture), vm.Current.FolderName)}\nДобавляемые впоследствии файлы тоже будут копироваться. Исходники останутся на месте. Доступ к копиям определяется правами Windows. Отказ не отменяет сохранение номера.")) return;
                warning = await vm.Journal.ConfirmSharedCopy(vm.Current.Id, vm.Current.Version, root);
            }
            else warning = await vm.Journal.RetrySharedCopy(vm.Current.Id);
            vm.ApplyCopyStatus(await vm.Journal.GetDocument(vm.Current.Id));
            if (warning is not null) CopyWarning(warning);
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
            await vm.Journal.DeleteFile(document.Id, file.Id, document.Version, deleteNetwork);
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

    private void OnAttachmentMenuOpening(object sender, ContextMenuEventArgs e) =>
        e.Handled = vm.IsBusy || sender is not DataGridRow { Item: AttachmentInfo file } ||
            vm.Current?.Attachments.Any(a => a.Id == file.Id) != true;

    private async void OnOpenFileLocation(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: AttachmentInfo file } || vm.Current is not { } document ||
            !document.Attachments.Any(a => a.Id == file.Id)) return;
        await vm.Work(() => Ui.OpenFileLocation(file.FileName, (reveal, ct) => vm.Journal.RevealDocumentSharedFile(document.Id, file.Id, reveal, ct),
            path => vm.Journal.Download(document.Id, file.Id, path)));
    }

    private Task OpenFile(AttachmentInfo file) =>
        vm.Current is { } document && document.Attachments.Any(a => a.Id == file.Id)
            ? vm.Work(() => Ui.OpenLocalCopy(this, file.FileName, path => vm.Journal.Download(document.Id, file.Id, path)))
            : Task.CompletedTask;
}
