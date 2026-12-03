using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Journal.Contracts;
using Journal.Data;

namespace Journal.Client;

public partial class AssignmentChoice : ObservableObject
{
    public required EmployeeInfo Employee { get; init; }
    public string Label => Employee.FullName + (Employee.IsActive ? "" : " (отключён)");
    [ObservableProperty] private bool isSelected;
    [ObservableProperty] private DateTime? transferDate = DateTime.Today;
}

public partial class DocumentEditorViewModel : ObservableObject
{
    public LocalJournal Journal { get; }
    public DocumentDetail? Current { get; private set; }
    public bool IsTripOrder { get; }
    public bool IsOrder { get; }
    public bool IsMemo { get; }
    public bool IsMail => !IsMemo && !IsOrder && !IsTripOrder;
    public bool IsOutgoing { get; }
    public bool IsIncoming => !IsOutgoing && IsMail;
    public bool ShowTransfers => !IsOrder && !IsTripOrder;
    public bool IsPayment => IsMemo && MemoType == "payment";
    public bool IsReport => IsMemo && MemoType == "report";
    public bool ShowTitle => !IsMemo || IsReport;
    public IReadOnlyDictionary<string, string> MemoTypes => Memo.Types;
    public string EditorTitle => IsTripOrder ? "Карточка приказа о командировках" : IsOrder ? "Карточка приказа организации" : IsMemo ? "Карточка служебной / докладной записки" : IsOutgoing ? "Карточка исходящего документа" : "Карточка входящего документа";
    public string PartyHeading => IsTripOrder || IsOrder ? "Реквизиты приказа" : IsMemo ? "Реквизиты записки" : IsOutgoing ? "Адресат и исполнитель" : "Реквизиты отправителя";
    public string TitleLabel => IsTripOrder ? "Название приказа" : IsOrder ? "Тема приказа" : IsMemo ? "Тема *" : IsOutgoing ? "Тема" : "Название";
    public string RegistrationDateLabel => IsTripOrder ? "Дата приказа *" : "Дата регистрации *";
    public string RegistrationSuffix => IsTripOrder ? "-л" : "";
    public string RegistrationHelp => "Предложенный номер можно заменить ранее не выданным положительным целым номером. Пропущенный номер остаётся доступным, следующий автоматический — после наибольшего выданного. Старые резервации повторно не выдаются. " +
        (IsTripOrder ? "Отдельный счётчик командировочных приказов с 1 каждого года. Суффикс «-л» добавляется автоматически; вводите только число. Неполные поездки можно заполнить позже."
        : IsOrder ? "Отдельный счётчик приказов с 1 каждого года. Тема и разработчик необязательны."
        : IsMemo ? "Один счётчик для обоих типов записок, с 1 каждого года. Автор обязателен."
        : IsOutgoing ? "Код 01–07 выбирается отдельно; порядковый номер общий для всех кодов в году."
        : "Остальные реквизиты необязательны.");
    public IReadOnlyList<string> NomenclatureCodes => Registration.Codes;
    public bool IsNew => Current is null;
    public bool HasRegistration => Current is not null;
    public string BasedOnWarning { get; } = "";
    public bool HasBasedOnWarning => BasedOnWarning.Length > 0;
    public string RegistrationNumberLabel => RegistrationDate.HasValue ? $"Регистрационный № · {RegistrationDate.Value.Year} *" : "Регистрационный № *";
    public string RegistrationIdentity => Current is null ? $"Новая карточка · {RegistrationDate?.Year} · № {(IsOutgoing ? NomenclatureCode + "/" : "")}{RegistrationNumberText}{RegistrationSuffix} · не сохранена"
        : $"№ {Current.DisplayNumber} · {Current.Year} · версия {Current.Version}";
    public bool ViewOnly { get; }
    public bool ShowSharedCopy => !ViewOnly;
    public string State => IsBusy ? "Выполняется операция — редактирование заблокировано" : Current?.IsArchived == true ? "Архив — только чтение"
        : ViewOnly ? "Просмотр из проекта — только чтение"
        : Current is null ? "Карточка не сохранена" + (RegistrationNumberError is null ? "" : ": " + RegistrationNumberError)
        : IsDirty ? "Есть несохранённые изменения" : "Сохранено локально";
    public string RegistrationNumberHelp => RegistrationNumberError ??
        (Current is not null ? "Изменение номера — только отдельным исправлением с причиной."
        : (registrationNumberEdited ? $"Ручной номер не заменён. Проверьте его для {RegistrationDate?.Year} года. " : "") +
          (findingNumber ? "Получаем предложение…" : suggestionError ??
            (suggestedNumber.HasValue ? $"Предложен № {Registration.Display(NomenclatureCode, suggestedNumber.Value, IsTripOrder)} за {RegistrationDate?.Year} год. Это не бронь; занятость проверяется при сохранении." : "Укажите дату регистрации.")));
    public bool CanEdit => !ViewOnly && !IsBusy && Current?.IsArchived != true;
    public bool CanEditRegistrationDate => CanEdit && Current is null;
    public bool CanCorrectRegistration => CanEdit && !IsDirty && Current is not null && Current.SharedCopy?.MovePending != true && Rules.CanCorrectRegistration(Current.CreatedAt, DateTimeOffset.UtcNow);
    public bool IsReadOnly => !CanEdit;
    public bool CanSave => CanEdit && (IsDirty || Current is null);
    public bool CanManageFiles => CanEdit && Current is not null && !IsDirty;
    public bool CanAddFiles => CanEdit && (Current is null || !IsDirty);
    public bool CanCopy => !ViewOnly && !IsBusy && Current is not null && !IsDirty && Current.SharedCopy?.RegistrationMismatch != true && Current.SharedCopy?.MovePending != true && (!Current.IsArchived || Current.SharedCopy is not null);
    public bool CanMoveFolder => !ViewOnly && !IsBusy && !IsDirty && Current?.SharedCopy is { MoveTargetFolder: not null } copy && (copy.RegistrationMismatch || copy.MovePending);
    public string MoveAction => Current?.SharedCopy?.MovePending == true ? "Повторить перенос папки…" : "Перенести папку…";
    public string CopyAction => Current?.SharedCopy is null ? "Подтвердить регистрацию и копировать…" : "Повторить копирование";
    public bool CopyNeedsAttention => Current?.SharedCopy is { } copy && (copy.NeedsRetry || copy.RegistrationMismatch || copy.MovePending);
    public string CopyStatus => Current?.SharedCopy is not { } copy ? "Общая папка · не подтверждена"
        : copy.MovePending ? "Общая папка · перенос требует повтора, копирование остановлено"
        : copy.RegistrationMismatch ? "Общая папка · регистрация исправлена, копирование остановлено"
        : $"Общая папка · {(copy.NeedsRetry ? "копия не завершена" : "копирование завершено")} · {copy.Copied}/{copy.Total}";
    public string AttachmentHelp => ViewOnly ? "Здесь показаны вложения оригинала. Для изменения документа откройте его в журнале."
        : Current is null
        ? "Файлы сохранятся вместе с карточкой. До сохранения не перемещайте и не удаляйте исходники." +
            (PdfAutoFillNotice.Length > 0 ? "\n" + PdfAutoFillNotice : "")
        : IsDirty ? "Сначала сохраните изменения карточки, затем добавляйте или удаляйте файлы."
        : "Исходники остаются на месте. Удаление локального вложения не удаляет общую копию.";
    public bool CanReadAttachment => !IsBusy && Current is not null && SelectedAttachment is { } file && !pendingFiles.ContainsKey(file.Id);
    public bool CanDeleteAttachment => CanEdit && SelectedAttachment is { } file && (pendingFiles.ContainsKey(file.Id) || CanManageFiles);
    public string SelectedAttachmentDetails => SelectedAttachment is { } file
        ? $"{file.FileName} · {file.CopyStatus}\nДобавлен: {file.AddedAt:dd.MM.yyyy HH:mm zzz}" +
          (Current?.SharedCopy is { } copy ? $"\nОбщая папка (привязка): {copy.Folder}" : "") +
          (file.CopyName is { Length: > 0 } name ? $"\nИмя общей копии: {name}" : "") +
          (file.CopyError is { Length: > 0 } error ? $"\nОшибка копирования: {error}" : "")
        : "";
    public string CopySummary => Current?.SharedCopy is { } copy
        ? $"Общая папка (привязка): {copy.Folder}\n" + (copy.MovePending
            ? $"Перенос не подтверждён: проверьте/повторите отдельным действием. Папка может уже быть по новому пути: {copy.MoveTargetFolder}. Копирование остановлено. Последняя попытка переноса: {copy.MoveAttemptAt:dd.MM.yyyy HH:mm zzz}. {copy.MoveError}\n"
            : copy.RegistrationMismatch ? $"ВНИМАНИЕ: регистрация исправлена, папка осталась прежней. Дальнейшее копирование остановлено. Доступен отдельный подтверждаемый перенос в: {copy.MoveTargetFolder}. Локальные файлы доступны.\n" : "") +
            $"{(copy.NeedsRetry ? "Общая копия не завершена" : "Копирование завершено")}: {copy.Copied} из {copy.Total}. Последняя попытка: {copy.LastAttemptAt:dd.MM.yyyy HH:mm zzz}. {copy.LastError}"
        : (Current is null ? "Сначала сохраните карточку." : "Карточка сохранена локально.") +
            " Копирование в общую папку не подтверждено. Корневая папка задаётся в настройках журнала.";
    public ObservableCollection<AssignmentChoice> Employees { get; } = [];
    public ObservableCollection<TripChoice> Trips { get; } = [];
    private readonly EmployeeInfo[] tripStaff;
    public ObservableCollection<EmployeeInfo> AuthorOptions { get; } = [];
    public ObservableCollection<EmployeeInfo> TransferOptions { get; } = [];
    public ObservableCollection<EmployeeInfo> DeveloperOptions { get; } = [];
    public ObservableCollection<AttachmentInfo> Attachments { get; } = [];
    private readonly Dictionary<Guid, string> pendingFiles = [];
    private readonly Dictionary<Guid, FileStream> recognizedPdfs = [];
    private bool settingRegistrationNumber;
    private bool registrationNumberEdited;
    private bool findingNumber;
    private int numberRequest;
    private int numberEdits;
    private long? suggestedNumber;
    private string? suggestionError;
    internal Task RegistrationSuggestionTask { get; private set; } = Task.CompletedTask;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RegistrationIdentity))] private string registrationNumberText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(State)), NotifyPropertyChangedFor(nameof(RegistrationNumberHelp))] private string? registrationNumberError;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanReadAttachment)), NotifyPropertyChangedFor(nameof(CanDeleteAttachment)), NotifyPropertyChangedFor(nameof(CanEdit)), NotifyPropertyChangedFor(nameof(CanEditRegistrationDate)), NotifyPropertyChangedFor(nameof(CanCorrectRegistration)), NotifyPropertyChangedFor(nameof(IsReadOnly)), NotifyPropertyChangedFor(nameof(State)), NotifyPropertyChangedFor(nameof(CanSave)), NotifyPropertyChangedFor(nameof(CanManageFiles)), NotifyPropertyChangedFor(nameof(CanAddFiles)), NotifyPropertyChangedFor(nameof(CanCopy)), NotifyPropertyChangedFor(nameof(CanMoveFolder)), NotifyCanExecuteChangedFor(nameof(SaveCommand)), NotifyCanExecuteChangedFor(nameof(SuggestRegistrationNumberCommand))] private bool isBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(State)), NotifyPropertyChangedFor(nameof(AttachmentHelp)), NotifyPropertyChangedFor(nameof(CanDeleteAttachment)), NotifyPropertyChangedFor(nameof(CanSave)), NotifyPropertyChangedFor(nameof(CanManageFiles)), NotifyPropertyChangedFor(nameof(CanAddFiles)), NotifyPropertyChangedFor(nameof(CanCopy)), NotifyPropertyChangedFor(nameof(CanMoveFolder)), NotifyPropertyChangedFor(nameof(CanCorrectRegistration)), NotifyCanExecuteChangedFor(nameof(SaveCommand))] private bool isDirty;
    [ObservableProperty] private DateTime? registrationDate = DateTime.Today;
    [ObservableProperty] private DateTime? incomingDate;
    [ObservableProperty] private string incomingNumber = "";
    [ObservableProperty] private string sender = "";
    [ObservableProperty] private string title = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AttachmentHelp))] private string pdfAutoFillNotice = "";
    [ObservableProperty] private string content = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RegistrationIdentity)), NotifyPropertyChangedFor(nameof(RegistrationNumberHelp))] private string nomenclatureCode = "";
    [ObservableProperty] private string recipient = "";
    [ObservableProperty] private string executor = "";
    [ObservableProperty] private EmployeeInfo? developerEmployee;
    [ObservableProperty] private string developerText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPayment)), NotifyPropertyChangedFor(nameof(IsReport)), NotifyPropertyChangedFor(nameof(ShowTitle))] private string memoType = "payment";
    [ObservableProperty] private EmployeeInfo? author;
    [ObservableProperty] private EmployeeInfo? transferredToEmployee;
    [ObservableProperty] private string transferredToText = "";
    [ObservableProperty] private string paymentRecipient = "";
    [ObservableProperty] private string amountText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanReadAttachment)), NotifyPropertyChangedFor(nameof(CanDeleteAttachment)),
        NotifyPropertyChangedFor(nameof(SelectedAttachmentDetails))] private AttachmentInfo? selectedAttachment;

    public DocumentEditorViewModel(LocalJournal journal, DocumentDetail? document, IEnumerable<EmployeeInfo> staff, bool outgoing = false, bool memo = false, bool order = false, bool tripOrder = false, bool createBasedOn = false, bool viewOnly = false)
    {
        if (createBasedOn && document is null) throw new ArgumentNullException(nameof(document));
        Journal = journal;
        ViewOnly = viewOnly;
        Current = createBasedOn ? null : document;
        IsTripOrder = document?.IsTripOrder ?? tripOrder;
        IsOrder = document?.IsOrder ?? order;
        IsMemo = document?.IsMemo ?? memo;
        IsOutgoing = document?.IsOutgoing ?? outgoing;
        NomenclatureCode = document?.NomenclatureCode ?? (IsOutgoing ? "01" : "");
        if (document is not null)
        {
            if (!createBasedOn)
            {
                SetRegistrationNumber(document.Number.ToString(CultureInfo.InvariantCulture));
                RegistrationDate = document.RegistrationDate.ToDateTime(TimeOnly.MinValue);
                foreach (var file in document.Attachments) Attachments.Add(file);
            }
            IncomingDate = document.IncomingDate?.ToDateTime(TimeOnly.MinValue);
            IncomingNumber = document.IncomingNumber; Sender = document.Sender; Title = document.Title;
            Content = document.Content;
            Recipient = document.Recipient; Executor = document.Executor;
            MemoType = document.MemoType;
            PaymentRecipient = document.PaymentRecipient; AmountText = Memo.Amount(document.AmountKopecks);
        }
        var employees = staff.ToArray();
        var skipped = new List<string>();
        bool SkipEmployee(Guid? id, string role)
        {
            if (!createBasedOn || !id.HasValue || employees.Any(e => e.Id == id && e.IsActive)) return false;
            skipped.Add($"{role}: {employees.FirstOrDefault(e => e.Id == id)?.FullName ?? id.ToString()}");
            return true;
        }
        var skipAuthor = SkipEmployee(document?.AuthorId, "Автор");
        var skipTransfer = SkipEmployee(document?.TransferredToId, "Кому передана");
        var skipDeveloper = SkipEmployee(document?.DeveloperId, "Разработчик");
        if (createBasedOn)
            foreach (var assignment in document!.Employees) SkipEmployee(assignment.EmployeeId, "Передача");
        tripStaff = employees;
        if (document is null && IsTripOrder) Title = TripOrder.DefaultTitle;
        foreach (var trip in document?.Trips ?? [])
            AddTripChoice(SkipEmployee(trip.EmployeeId, $"Командируемый, строка {Trips.Count + 1}")
                ? trip with { EmployeeId = null, FullName = "" } : trip);
        foreach (var employee in employees)
        {
            if (employee.IsActive || Current?.AuthorId == employee.Id) AuthorOptions.Add(employee);
            if (employee.IsActive || Current?.TransferredToId == employee.Id) TransferOptions.Add(employee);
            if (employee.IsActive || Current?.DeveloperId == employee.Id) DeveloperOptions.Add(employee);
        }
        Author = skipAuthor ? null : AuthorOptions.FirstOrDefault(e => e.Id == document?.AuthorId);
        TransferredToEmployee = skipTransfer ? null : TransferOptions.FirstOrDefault(e => e.Id == document?.TransferredToId);
        TransferredToText = skipTransfer ? "" : TransferredToEmployee?.FullName ?? document?.TransferredTo ?? "";
        DeveloperEmployee = skipDeveloper ? null : DeveloperOptions.FirstOrDefault(e => e.Id == document?.DeveloperId);
        DeveloperText = skipDeveloper ? "" : DeveloperEmployee?.FullName ?? document?.Developer ?? "";
        foreach (var employee in employees.Where(e => e.IsActive || Current?.Employees.Any(a => a.EmployeeId == e.Id) == true))
        {
            var assignment = document?.Employees.SingleOrDefault(a => a.EmployeeId == employee.Id);
            var choice = new AssignmentChoice { Employee = employee, IsSelected = assignment is not null,
                TransferDate = assignment is null ? DateTime.Today : assignment.TransferDate?.ToDateTime(TimeOnly.MinValue) };
            choice.PropertyChanged += (_, _) => IsDirty = true;
            Employees.Add(choice);
        }
        if (skipped.Count > 0)
            BasedOnWarning = "Не скопированы назначения отключённых или недоступных сотрудников:\n" + string.Join("\n", skipped) +
                (IsTripOrder ? "\nВ этих строках очищен только сотрудник; даты, город и организация сохранены." : "") +
                "\nОбязательные поля заполните вручную.";
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(RegistrationDate) or nameof(IncomingDate) or nameof(IncomingNumber) or nameof(Sender) or nameof(Title) or nameof(Content)
                or nameof(NomenclatureCode) or nameof(Recipient) or nameof(Executor) or nameof(MemoType) or nameof(Author)
                or nameof(TransferredToEmployee) or nameof(TransferredToText) or nameof(PaymentRecipient) or nameof(AmountText)
                or nameof(DeveloperEmployee) or nameof(DeveloperText)) IsDirty = true;
        };
        IsDirty = createBasedOn;
        if (Current is null) RegistrationSuggestionTask = RefreshRegistrationSuggestion();
    }

    private void AddTripChoice(BusinessTrip trip)
    {
        var choice = new TripChoice(tripStaff, trip);
        choice.PropertyChanged += (_, _) => IsDirty = true;
        Trips.Add(choice);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void AddTrip()
    {
        if (!IsTripOrder) return;
        AddTripChoice(new()); IsDirty = true;
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void RemoveTrip(TripChoice? trip)
    {
        if (trip is not null && Trips.Remove(trip)) IsDirty = true;
    }

    partial void OnRegistrationNumberTextChanged(string value)
    {
        if (settingRegistrationNumber) return;
        registrationNumberEdited = true;
        numberEdits++;
        RegistrationNumberError = null;
        IsDirty = true;
        OnPropertyChanged(nameof(RegistrationNumberHelp));
    }

    partial void OnRegistrationDateChanged(DateTime? oldValue, DateTime? newValue)
    {
        OnPropertyChanged(nameof(RegistrationNumberLabel));
        OnPropertyChanged(nameof(RegistrationIdentity));
        if (Current is null && oldValue?.Year != newValue?.Year)
            RegistrationSuggestionTask = RefreshRegistrationSuggestion();
    }

    private void SetRegistrationNumber(string text)
    {
        settingRegistrationNumber = true;
        try { RegistrationNumberText = text; }
        finally { settingRegistrationNumber = false; }
    }

    private async Task RefreshRegistrationSuggestion(bool replaceManual = false)
    {
        if (Current is not null) return;
        var request = ++numberRequest;
        var edits = numberEdits;
        var year = RegistrationDate?.Year;
        suggestedNumber = null; suggestionError = null; RegistrationNumberError = null;
        if (!registrationNumberEdited) SetRegistrationNumber("");
        findingNumber = year is >= 1900 and <= 9999;
        OnPropertyChanged(nameof(RegistrationNumberHelp));
        if (!findingNumber)
        {
            suggestionError = "Укажите дату регистрации не ранее 1900 года.";
            OnPropertyChanged(nameof(RegistrationNumberHelp));
            return;
        }
        try
        {
            var number = await Journal.NextRegistrationNumber(year!.Value, IsOutgoing, IsMemo, IsOrder, IsTripOrder);
            if (request != numberRequest || Current is not null) return;
            suggestedNumber = number;
            // An older lookup must not overwrite a newer year or text typed while it was in flight.
            if (!registrationNumberEdited || replaceManual && edits == numberEdits)
            {
                registrationNumberEdited = false;
                SetRegistrationNumber(number.ToString(CultureInfo.InvariantCulture));
            }
        }
        catch (Exception ex)
        {
            if (request == numberRequest && Current is null) suggestionError = ex.Message;
        }
        finally
        {
            if (request == numberRequest)
            {
                findingNumber = false;
                OnPropertyChanged(nameof(RegistrationNumberHelp));
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditRegistrationDate))]
    private Task SuggestRegistrationNumberAsync() => Work(async () =>
    {
        RegistrationSuggestionTask = RefreshRegistrationSuggestion(replaceManual: true);
        await RegistrationSuggestionTask;
    });

    public async Task Work(Func<Task> action)
    {
        if (IsBusy) return;
        IsBusy = true;
        try { await Ui.Run(action); }
        finally { IsBusy = false; }
    }

    internal Task AddNewCardFiles(string[] paths) => Work(async () =>
    {
        if (!IsNew || ViewOnly) return;
        PdfAutoFillNotice = "";
        foreach (var path in paths) StageFile(path);
        if (!IsIncoming || (!string.IsNullOrWhiteSpace(Sender) && !string.IsNullOrWhiteSpace(Title))) return;
        // shortcut: only one PDF per selection; for batches, choose the source explicitly in the PDF dialog.
        if (paths.Where(path => Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray() is not [var pdf]) return;

        // Staging deduplicates case-insensitively; never recognize a differently spelled source for that entry.
        var id = pendingFiles.FirstOrDefault(file => StringComparer.Ordinal.Equals(file.Value, pdf)).Key;
        // Re-selecting the path must not replace fields from the already pinned bytes.
        if (id == Guid.Empty || recognizedPdfs.ContainsKey(id)) return;
        FileStream? opened = null;
        PdfAutoFillNotice = "Распознаём первую страницу PDF…";
        try
        {
            var (suggestions, input) = await PdfImport.ReadAutomaticAsync(pdf, TimeSpan.FromSeconds(15),
                needSender: string.IsNullOrWhiteSpace(Sender), needTitle: string.IsNullOrWhiteSpace(Title));
            opened = input;
            var sender = string.IsNullOrWhiteSpace(Sender) ? suggestions.Sender : null;
            var title = string.IsNullOrWhiteSpace(Title) ? suggestions.Title : null;
            if (sender is null && title is null)
            {
                PdfAutoFillNotice = "Не удалось заполнить пустые поля из PDF. Укажите значения вручную или через «Реквизиты из PDF…».";
                return;
            }

            // Save the bytes we recognized, not whatever is at the source path later.
            recognizedPdfs.Add(id, input);
            opened = null;
            Sender = sender ?? Sender;
            Title = title ?? Title;
            PdfAutoFillNotice = "Из PDF заполнены реквизиты. Проверьте отправителя и название на вкладке «Реквизиты».";
        }
        catch (TimeoutException)
        {
            PdfAutoFillNotice = "Распознавание не завершилось за 15 секунд. Файл добавлен; заполните реквизиты вручную.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            PdfAutoFillNotice = "Не удалось распознать PDF. Файл добавлен; заполните реквизиты вручную.";
        }
        finally { opened?.Dispose(); }
    });

    internal void StageFile(string path)
    {
        if (pendingFiles.Values.Contains(path, StringComparer.OrdinalIgnoreCase)) return;
        var info = new FileInfo(path);
        var id = Guid.NewGuid();
        pendingFiles.Add(id, path);
        Attachments.Add(new AttachmentInfo(id, info.Name, info.Length, DateTimeOffset.Now));
        IsDirty = true;
    }

    internal bool RemoveStagedFile(AttachmentInfo file)
    {
        if (!pendingFiles.Remove(file.Id)) return false;
        ReleaseRecognizedPdf(file.Id);
        Attachments.Remove(file);
        return true;
    }

    private void ReleaseRecognizedPdf(Guid id)
    {
        if (recognizedPdfs.Remove(id, out var input)) input.Dispose();
    }

    internal void ReleaseRecognizedPdfs()
    {
        foreach (var input in recognizedPdfs.Values) input.Dispose();
        recognizedPdfs.Clear();
    }

    internal void ApplyPdfSuggestions(PdfSuggestions suggestions, bool replaceFilled = false)
    {
        if (!CanEdit || !IsMail) return;
        if (IsOutgoing)
        {
            if (suggestions.Sender is not null && (replaceFilled || string.IsNullOrWhiteSpace(Recipient))) Recipient = suggestions.Sender;
            if (suggestions.Title is not null && (replaceFilled || string.IsNullOrWhiteSpace(Title))) Title = suggestions.Title;
            return; // PDF must never assign/correct our own registration, code or executor automatically.
        }
        if (suggestions.Sender is not null && (replaceFilled || string.IsNullOrWhiteSpace(Sender))) Sender = suggestions.Sender;
        if (suggestions.Title is not null && (replaceFilled || string.IsNullOrWhiteSpace(Title))) Title = suggestions.Title;
        if (suggestions.IncomingDate.HasValue && (replaceFilled || IncomingDate is null)) IncomingDate = suggestions.IncomingDate.Value.ToDateTime(TimeOnly.MinValue);
        if (suggestions.IncomingNumber is not null && (replaceFilled || string.IsNullOrWhiteSpace(IncomingNumber))) IncomingNumber = suggestions.IncomingNumber;
    }

    internal void ApplyPdfImport(string path, PdfSuggestions? selection, bool replaceFilled = false)
    {
        if (!CanEdit || !IsMail || selection is null) return;
        if (Current is null) StageFile(path);
        ApplyPdfSuggestions(selection, replaceFilled);
    }

    internal DocumentWrite ReadForm()
    {
        if (!RegistrationDate.HasValue) throw new ArgumentException("Укажите дату регистрации.");
        long? number = null;
        if (Current is null)
        {
            if (RegistrationNumberText.Length > 19 || !long.TryParse(RegistrationNumberText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 1)
                throw new ArgumentException("Укажите положительный целый регистрационный номер (до 9223372036854775807) или нажмите «Предложить следующий».");
            number = parsed;
        }
        var value = new DocumentWrite
        {
            IsTripOrder = IsTripOrder, Trips = IsTripOrder ? Trips.Select(t => t.Read()).ToList() : [],
            IsOrder = IsOrder,
            DeveloperId = IsOrder && DeveloperEmployee?.FullName == DeveloperText ? DeveloperEmployee?.Id : null,
            Developer = IsOrder && DeveloperEmployee?.FullName != DeveloperText ? DeveloperText : "",
            IsMemo = IsMemo, MemoType = IsMemo ? MemoType : "", AuthorId = IsMemo ? Author?.Id : null,
            TransferredToId = IsMemo && TransferredToEmployee?.FullName == TransferredToText ? TransferredToEmployee?.Id : null,
            TransferredTo = IsMemo && TransferredToEmployee?.FullName != TransferredToText ? TransferredToText : "",
            PaymentRecipient = IsPayment ? PaymentRecipient : "", AmountKopecks = IsPayment ? Memo.ParseAmount(AmountText) : null,
            IsOutgoing = IsOutgoing, NomenclatureCode = NomenclatureCode, Recipient = Recipient, Executor = Executor,
            RegistrationDate = DateOnly.FromDateTime(RegistrationDate.Value), RegistrationNumber = number,
            IncomingDate = IncomingDate.HasValue ? DateOnly.FromDateTime(IncomingDate.Value) : null,
            IncomingNumber = IncomingNumber, Sender = Sender, Title = IsPayment ? "" : Title, Content = Content,
            Employees = Employees.Where(e => e.IsSelected && IsMail).Select(e => new Assignment(e.Employee.Id,
                e.TransferDate.HasValue ? DateOnly.FromDateTime(e.TransferDate.Value) : null)).ToList(), Version = Current?.Version ?? 0
        };
        if (Rules.Validate(value, Current?.Year) is { } error) throw new ArgumentException(error);
        return value;
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task SaveAsync() => Work(async () =>
    {
        await RegistrationSuggestionTask;
        RegistrationNumberError = null;
        var value = ReadForm();
        try { Apply(await Journal.Save(Current?.Id, value)); }
        catch (ApiError ex) when (Current is null && ex.Status == 409)
        {
            RegistrationNumberError = ex.Message;
            return; // Keep the exact draft, including staged files, until an explicit retry/change.
        }
        IsDirty = pendingFiles.Count > 0;
        foreach (var (id, path) in pendingFiles.ToArray())
        {
            try
            {
                if (recognizedPdfs.TryGetValue(id, out var input))
                {
                    input.Position = 0;
                    await Journal.Upload(Current!.Id, Current.Version, Path.GetFileName(path), input);
                }
                else await Journal.Upload(Current!.Id, Current.Version, path);
            }
            catch (Exception uploadError)
            {
                throw new InvalidOperationException($"Карточка уже сохранена, но не удалось прикрепить «{Path.GetFileName(path)}». Не закрывайте окно: проверьте исходный файл и снова нажмите «Сохранить карточку». {uploadError.Message}", uploadError);
            }
            pendingFiles.Remove(id);
            ReleaseRecognizedPdf(id);
            Apply(await Journal.GetDocument(Current.Id));
        }
        IsDirty = false;
    });

    public void Apply(DocumentDetail document)
    {
        // A GET after a file operation must not advance the edit version past somebody else's changed form fields.
        if (Current is not null && (document.Id != Current.Id || document.Version != Current.Version + 1))
            throw new InvalidOperationException("Во время операции документ изменён в другом экземпляре приложения. Операция могла сохраниться. Закройте и заново откройте карточку перед дальнейшим редактированием.");
        Current = document;
        numberRequest++;
        var dirty = IsDirty;
        SetRegistrationNumber(document.Number.ToString(CultureInfo.InvariantCulture));
        RegistrationNumberError = null;
        RegistrationDate = document.RegistrationDate.ToDateTime(TimeOnly.MinValue);
        NomenclatureCode = document.NomenclatureCode;
        if (IsTripOrder)
        {
            Title = document.Title;
            Trips.Clear(); foreach (var trip in document.Trips) AddTripChoice(trip);
        }
        if (IsOrder)
        {
            Title = document.Title;
            DeveloperEmployee = DeveloperOptions.FirstOrDefault(e => e.Id == document.DeveloperId);
            DeveloperText = DeveloperEmployee?.FullName ?? document.Developer;
        }
        if (IsMemo)
        {
            // A saved type change must not resurrect discarded payment/topic fields from the previous draft.
            MemoType = document.MemoType; Title = document.Title;
            PaymentRecipient = document.PaymentRecipient; AmountText = Memo.Amount(document.AmountKopecks);
        }
        IsDirty = dirty;
        Attachments.Clear();
        foreach (var file in document.Attachments) Attachments.Add(file);
        foreach (var (id, path) in pendingFiles)
            Attachments.Add(new AttachmentInfo(id, Path.GetFileName(path), File.Exists(path) ? new FileInfo(path).Length : 0, DateTimeOffset.Now));
        OnPropertyChanged(nameof(RegistrationIdentity)); OnPropertyChanged(nameof(State)); OnPropertyChanged(nameof(CanEdit)); OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(CanManageFiles)); OnPropertyChanged(nameof(CanSave)); SaveCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanAddFiles));
        OnPropertyChanged(nameof(CanCopy)); OnPropertyChanged(nameof(CopySummary)); OnPropertyChanged(nameof(CopyAction));
        OnPropertyChanged(nameof(CanMoveFolder)); OnPropertyChanged(nameof(MoveAction));
        OnPropertyChanged(nameof(CanEditRegistrationDate)); OnPropertyChanged(nameof(CanCorrectRegistration));
        OnPropertyChanged(nameof(IsNew)); OnPropertyChanged(nameof(HasRegistration)); OnPropertyChanged(nameof(RegistrationNumberHelp)); SuggestRegistrationNumberCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CopyNeedsAttention)); OnPropertyChanged(nameof(CopyStatus)); OnPropertyChanged(nameof(AttachmentHelp));
        OnPropertyChanged(nameof(CanReadAttachment)); OnPropertyChanged(nameof(CanDeleteAttachment));
    }

    public void ApplyCopyStatus(DocumentDetail document)
    {
        if (Current is null || document.Id != Current.Id || document.Version != Current.Version)
            throw new InvalidOperationException("Карточка изменилась во время копирования. Локальные данные и готовые копии сохранены; закройте и откройте карточку заново.");
        var selectedId = SelectedAttachment?.Id;
        Current.SharedCopy = document.SharedCopy; Current.Attachments = document.Attachments;
        Attachments.Clear(); foreach (var file in document.Attachments) Attachments.Add(file);
        SelectedAttachment = document.Attachments.FirstOrDefault(file => file.Id == selectedId);
        OnPropertyChanged(nameof(SelectedAttachmentDetails));
        OnPropertyChanged(nameof(CopySummary)); OnPropertyChanged(nameof(CopyAction)); OnPropertyChanged(nameof(CanCopy));
        OnPropertyChanged(nameof(CanMoveFolder)); OnPropertyChanged(nameof(MoveAction)); OnPropertyChanged(nameof(CanCorrectRegistration));
        OnPropertyChanged(nameof(CopyNeedsAttention)); OnPropertyChanged(nameof(CopyStatus));
    }
}
