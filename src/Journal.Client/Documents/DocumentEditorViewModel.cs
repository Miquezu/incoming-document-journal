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
    public JournalKind Kind { get; }
    public bool IsTripOrder => Kind == JournalKind.TripOrder;
    public bool IsOrder => Kind == JournalKind.Order;
    public bool IsMemo => Kind == JournalKind.Memo;
    public bool IsMail => IsIncoming || IsOutgoing;
    public bool IsOutgoing => Kind == JournalKind.Outgoing;
    public bool IsIncoming => Kind == JournalKind.Incoming;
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
    public bool ShowWordImport => IsIncoming && IsNew;
    public bool HasRegistration => Current is not null;
    public string BasedOnWarning { get; } = "";
    public bool HasBasedOnWarning => BasedOnWarning.Length > 0;
    public string RegistrationNumberLabel => RegistrationDate.HasValue ? $"Регистрационный № · {RegistrationDate.Value.Year} *" : "Регистрационный № *";
    public string RegistrationIdentity => Current is null ? $"Новая карточка · {RegistrationDate?.Year} · № {(IsOutgoing ? NomenclatureCode + "/" : "")}{RegistrationNumberText}{RegistrationSuffix}"
        : $"№ {Current.DisplayNumber} · {Current.Year} · версия {Current.Version}";
    public bool ViewOnly { get; }
    public bool ShowSharedCopy => !ViewOnly && HasRegistration;
    public bool RequiresMove => Current?.SharedCopy is { RegistrationMismatch: true } or { MovePending: true };
    public string ImportHint => IsNew ? "PDF: при применении файл также добавится к карточке." +
        (ShowWordImport ? " Word: прикрепление по выбору." : "") : "PDF: только реквизиты, без прикрепления файла.";
    public string State => IsBusy ? OperationProgress ?? "Выполняется операция — редактирование заблокировано" : Current?.IsArchived == true ? "Архив — только чтение"
        : ViewOnly ? "Просмотр из проекта — только чтение"
        : SaveUncertain ? "Результат сохранения не подтверждён. Перед повтором проверьте карточку и файлы в журнале."
        : Current is null ? "Карточка не сохранена" + (RegistrationNumberError is null ? "" : ": " + RegistrationNumberError)
        : IsDirty ? "Есть несохранённые изменения" : "Сохранено локально";
    public string RegistrationNumberHelp => RegistrationNumberError ??
        (Current is not null ? "Изменение номера — только отдельным исправлением с причиной."
        : (registrationNumberEdited ? $"Ручной номер не заменён. Проверьте его для {RegistrationDate?.Year} года. " : "") +
          (findingNumber ? "Получаем предложение…" : suggestionError ??
            (suggestedNumber.HasValue ? $"Предложение № {Registration.Display(NomenclatureCode, suggestedNumber.Value, IsTripOrder)} — не бронь. Номер закрепится при сохранении." : "Укажите дату регистрации.")));
    public bool CanEdit => !ViewOnly && !IsBusy && Current?.IsArchived != true;
    public bool CanEditRegistrationDate => CanEdit && Current is null;
    public bool CanCorrectRegistration => CanEdit && !IsDirty && Current is not null && Current.SharedCopy?.MovePending != true && Rules.CanCorrectRegistration(Current.CreatedAt, DateTimeOffset.UtcNow);
    public bool IsReadOnly => !CanEdit;
    public bool CanSave => CanEdit && (IsDirty || Current is null);
    public bool CanManageFiles => CanEdit && Current is not null && !IsDirty;
    public bool CanAddFiles => CanEdit && (Current is null || !IsDirty);
    public bool CanCopy => !ViewOnly && !IsBusy && Current is not null && !IsDirty && (Current.SharedCopy?.CanRetry ?? !Current.IsArchived);
    public bool CanMoveFolder => !ViewOnly && !IsBusy && !IsDirty && Current?.SharedCopy is { MoveTargetFolder: not null } copy && (copy.RegistrationMismatch || copy.MovePending);
    public string MoveAction => Current?.SharedCopy?.MovePending == true ? "Повторить перенос папки…" : "Перенести папку…";
    public string CopyAction => Current?.SharedCopy is null ? "Подтвердить и копировать…" : "Повторить копирование";
    public bool CopyNeedsAttention => Current?.SharedCopy?.NeedsAttention == true;
    public string CopyStatus => Current?.SharedCopy is not { } copy ? "Общая папка · не подтверждена"
        : copy.MovePending ? "Общая папка · перенос требует повтора, копирование остановлено"
        : copy.RegistrationMismatch ? "Общая папка · регистрация исправлена, копирование остановлено"
        : copy.Deletions > 0 ? $"Общая папка · удалены или ожидают подтверждения удаления: {copy.Deletions} из {copy.Total}"
        : $"Общая папка · {(copy.NeedsAttention ? "копия не завершена" : "копирование завершено")} · {copy.Copied}/{copy.Total}";
    public string AttachmentHelp => ViewOnly ? "Здесь показаны вложения оригинала. Для изменения документа откройте его в журнале."
        : Current is null
        ? "До сохранения карточки не перемещайте и не удаляйте исходники." +
            (AutoFillNotice.Length > 0 ? "\n" + AutoFillNotice : "")
        : Current.IsArchived ? "В архиве можно просматривать файлы, но нельзя добавлять или удалять их."
        : IsDirty ? "Сначала сохраните изменения карточки, затем добавляйте или удаляйте файлы."
        : SelectedAttachment is not null ? ""
        : "Исходники остаются на месте. Сетевая копия удаляется только по отдельному выбору в окне подтверждения.";
    public bool CanReadAttachment => !IsBusy && Current is not null && SelectedAttachment is { } file && !pendingFiles.ContainsKey(file.Id);
    public bool CanDeleteAttachment => CanEdit && SelectedAttachment is { } file && (pendingFiles.ContainsKey(file.Id) || CanManageFiles);
    public string SelectedAttachmentDetails => SelectedAttachment is { } file
        ? $"{file.FileName} · {file.CopyStatus}" +
          (file.CopyError is { Length: > 0 } error ? $"\nОшибка копирования: {error}" : "") +
          $"\nДобавлен: {file.AddedAt:dd.MM.yyyy HH:mm zzz}" +
          (Current?.SharedCopy is { } copy ? $"\nОбщая папка (привязка): {copy.Folder}" : "") +
          (file.CopyName is { Length: > 0 } name ? $"\nИмя общей копии: {name}" : "")
        : "";
    public string CopySummary => Current?.SharedCopy is { } copy
        ? $"Общая папка (привязка): {copy.Folder}\n" + (copy.MovePending
            ? $"Перенос не подтверждён: проверьте/повторите отдельным действием. Папка может уже быть по новому пути: {copy.MoveTargetFolder}. Копирование остановлено. Последняя попытка переноса: {copy.MoveAttemptAt:dd.MM.yyyy HH:mm zzz}. {copy.MoveError}\n"
            : copy.RegistrationMismatch ? $"ВНИМАНИЕ: регистрация исправлена, папка осталась прежней. Дальнейшее копирование остановлено. Доступен отдельный подтверждаемый перенос в: {copy.MoveTargetFolder}. Локальные файлы доступны.\n" : "") +
            (copy.Deletions > 0 ? $"Копий удалено или ожидают подтверждения удаления: {copy.Deletions}. Повторное копирование их не восстановит.\n" : "") +
            $"{(copy.NeedsAttention ? "Общая копия не завершена" : "Копирование завершено")}: {copy.Copied} из {copy.Total}. Последняя попытка: {copy.LastAttemptAt:dd.MM.yyyy HH:mm zzz}. {copy.LastError}"
        : (Current is null ? "Сначала сохраните карточку." : "Карточка сохранена локально.") +
            " Копирование в общую папку не подтверждено. Корневая папка задаётся в настройках журнала.";
    public ObservableCollection<AssignmentChoice> Employees { get; } = [];
    public ObservableCollection<TripChoice> Trips { get; } = [];
    private readonly EmployeeInfo[] tripStaff;
    public ObservableCollection<EmployeeInfo> AuthorOptions { get; } = [];
    public ObservableCollection<EmployeeInfo> TransferOptions { get; } = [];
    public ObservableCollection<EmployeeInfo> DeveloperOptions { get; } = [];
    public ObservableCollection<AttachmentInfo> Attachments { get; } = [];
    public string FilesHeader => $"Файлы · {Attachments.Count}";
    public string TripsHeader => $"Командируемые · {Trips.Count}";
    private readonly Dictionary<Guid, (string Path, AttachmentInfo Info)> pendingFiles = [];
    private readonly Dictionary<Guid, FileStream> recognizedFiles = [];
    private readonly Dictionary<Guid, Task> wordPreviewReads = [];
    internal event Action? DraftChanged;
    internal event Action? BeforeNewSave;
    internal event Action? RegistrationRejected;
    internal event Action<Guid, string, long>? IncomingFileStaged;
    private string[] recoveredPaths = [];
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
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AttachmentHelp))] private string autoFillNotice = "";
    [ObservableProperty] private bool senderFromFile;
    [ObservableProperty] private bool titleFromFile;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(State))] private bool saveUncertain;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(State))] private string? operationProgress;
    internal string? FormError { get; private set; }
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
        NotifyPropertyChangedFor(nameof(SelectedAttachmentDetails)), NotifyPropertyChangedFor(nameof(AttachmentHelp))] private AttachmentInfo? selectedAttachment;

    public DocumentEditorViewModel(LocalJournal journal, DocumentDetail? document, IEnumerable<EmployeeInfo> staff, JournalKind kind = JournalKind.Incoming, bool createBasedOn = false, bool viewOnly = false)
    {
        if (createBasedOn && document is null) throw new ArgumentNullException(nameof(document));
        Journal = journal;
        ViewOnly = viewOnly;
        Current = createBasedOn ? null : document;
        Kind = document?.Kind ?? kind;
        Attachments.CollectionChanged += (_, _) => OnPropertyChanged(nameof(FilesHeader));
        Trips.CollectionChanged += (_, _) => OnPropertyChanged(nameof(TripsHeader));
        if (!Enum.IsDefined(Kind)) throw new ArgumentOutOfRangeException(nameof(kind));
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
            choice.PropertyChanged += (_, _) => MarkDraftChanged();
            Employees.Add(choice);
        }
        if (skipped.Count > 0)
            BasedOnWarning = "Не скопированы назначения отключённых или недоступных сотрудников:\n" + string.Join("\n", skipped) +
                (IsTripOrder ? "\nВ этих строках очищен только сотрудник; даты, город и организация сохранены." : "") +
                "\nОбязательные поля заполните вручную.";
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Sender)) SenderFromFile = false;
            if (e.PropertyName == nameof(Title)) TitleFromFile = false;
            if (e.PropertyName is nameof(RegistrationDate) or nameof(IncomingDate) or nameof(IncomingNumber) or nameof(Sender) or nameof(Title) or nameof(Content)
                or nameof(NomenclatureCode) or nameof(Recipient) or nameof(Executor) or nameof(MemoType) or nameof(Author)
                or nameof(TransferredToEmployee) or nameof(TransferredToText) or nameof(PaymentRecipient) or nameof(AmountText)
                or nameof(DeveloperEmployee) or nameof(DeveloperText)) MarkDraftChanged();
        };
        IsDirty = createBasedOn;
        if (Current is null) RegistrationSuggestionTask = RefreshRegistrationSuggestion();
    }

    private void AddTripChoice(BusinessTrip trip)
    {
        var choice = new TripChoice(tripStaff, trip);
        choice.PropertyChanged += (_, _) => MarkDraftChanged();
        Trips.Add(choice);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void AddTrip()
    {
        if (!IsTripOrder) return;
        AddTripChoice(new()); MarkDraftChanged();
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void RemoveTrip(TripChoice? trip)
    {
        if (trip is not null && Trips.Remove(trip)) MarkDraftChanged();
    }

    partial void OnRegistrationNumberTextChanged(string value)
    {
        if (settingRegistrationNumber) return;
        registrationNumberEdited = true;
        numberEdits++;
        RegistrationNumberError = null;
        MarkDraftChanged();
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
            var number = await Journal.NextRegistrationNumber(year!.Value, Kind);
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
        finally { OperationProgress = null; IsBusy = false; }
    }

    internal static Task<(string Path, long Size)[]> InspectFilesAsync(string[] paths) => Task.Run(() =>
        paths.Select(path =>
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || new FileInfo(path) is not { Exists: true } file)
                throw new ArgumentException("Выберите доступные файлы, без папок. Ничего не добавлено.");
            return (path, file.Length);
        }).ToArray());

    internal Task AddNewCardFiles(string[] paths) => Work(async () =>
    {
        if (!IsNew || ViewOnly) return;
        AutoFillNotice = "";
        foreach (var (path, size) in await InspectFilesAsync(paths))
            if (!HasStagedFile(path)) StageFile(path, size);
        if (!IsIncoming || (!string.IsNullOrWhiteSpace(Sender) && !string.IsNullOrWhiteSpace(Title))) return;
        // shortcut: one supported source per selection, so a batch cannot pick an arbitrary document.
        if (paths.Where(path => Path.GetExtension(path).ToLowerInvariant() is ".pdf" or ".doc" or ".docx")
            .Take(2).ToArray() is not [var source]) return;

        // Staging deduplicates case-insensitively; never recognize a differently spelled source for that entry.
        var id = pendingFiles.FirstOrDefault(file => StringComparer.Ordinal.Equals(file.Value.Path, source)).Key;
        // Re-selecting the path must not replace fields from the already pinned bytes.
        if (id == Guid.Empty || recognizedFiles.ContainsKey(id)) return;
        var isPdf = Path.GetExtension(source).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
        var format = isPdf ? "PDF" : "Word";
        var timeout = TimeSpan.FromSeconds(15);
        FileStream? opened = null;
        AutoFillNotice = isPdf ? "Распознаём первую страницу PDF…" : "Читаем начало файла Word…";
        try
        {
            var (foundSender, foundTitle, input) = isPdf ? await ReadPdf() : await WordImport.ReadAutomaticAsync(source, timeout);
            opened = input;
            var sender = string.IsNullOrWhiteSpace(Sender) ? foundSender : null;
            var title = string.IsNullOrWhiteSpace(Title) ? foundTitle : null;
            if (sender is null && title is null)
            {
                AutoFillNotice = isPdf
                    ? "Не удалось заполнить пустые поля из PDF. Укажите значения вручную или через «Заполнить из файла…»."
                    : "В начале файла Word не найдено однозначных реквизитов. Укажите значения вручную.";
                return;
            }

            // Save the bytes we recognized, not whatever is at the source path later.
            recognizedFiles.Add(id, input);
            opened = null;
            if (sender is not null) { Sender = sender; SenderFromFile = true; }
            if (title is not null) { Title = title; TitleFromFile = true; }
            AutoFillNotice = $"Из {format} заполнены реквизиты. Проверьте отправителя и название на вкладке «Реквизиты».";
        }
        catch (TimeoutException)
        {
            AutoFillNotice = "Обработка не завершилась за 15 секунд. Файл добавлен; заполните реквизиты вручную.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            AutoFillNotice = $"Не удалось {(isPdf ? "распознать PDF" : "прочитать файл Word")}. Файл добавлен; заполните реквизиты вручную.";
        }
        finally { opened?.Dispose(); }

        async Task<(string? Sender, string? Title, FileStream Input)> ReadPdf()
        {
            var (suggestions, input) = await PdfImport.ReadAutomaticAsync(source, timeout,
                needSender: string.IsNullOrWhiteSpace(Sender), needTitle: string.IsNullOrWhiteSpace(Title));
            return (suggestions.Sender, suggestions.Title, input);
        }
    });

    internal void StageFile(string path)
    {
        if (HasStagedFile(path)) return;
        StageFile(path, new FileInfo(path).Length);
    }

    private Guid StageFile(string path, long length)
    {
        var id = Guid.NewGuid();
        var info = new AttachmentInfo(id, Path.GetFileName(path), length, DateTimeOffset.Now) { CopyStatus = "Ожидает сохранения" };
        pendingFiles.Add(id, (path, info));
        Attachments.Add(info);
        recoveredPaths = recoveredPaths.Where(previous => !StringComparer.Ordinal.Equals(path, previous)).ToArray();
        MarkDraftChanged();
        if (IsNew && IsIncoming) IncomingFileStaged?.Invoke(id, path, length);
        return id;
    }

    internal bool IsStaged(Guid id) => pendingFiles.ContainsKey(id);

    internal bool HasStagedFile(string path) => pendingFiles.Values.Any(file => StringComparer.OrdinalIgnoreCase.Equals(file.Path, path));

    internal string? StagedWordPath(AttachmentInfo file) =>
        CanEdit && ShowWordImport && Path.GetExtension(file.FileName).ToLowerInvariant() is ".doc" or ".docx"
            ? pendingFiles.GetValueOrDefault(file.Id).Path : null;

    internal Task<(string Text, FileStream? Input)> ReadWordPreview(string path)
    {
        var (id, (staged, _)) = pendingFiles.FirstOrDefault(file => StringComparer.OrdinalIgnoreCase.Equals(file.Value.Path, path));
        if (staged is not null && !StringComparer.Ordinal.Equals(path, staged))
            throw new InvalidOperationException("Этот путь совпадает с путём вложения без учёта регистра. Откройте реквизиты из строки вложения.");
        if (wordPreviewReads.TryGetValue(id, out var previous) && !previous.IsCompleted)
            throw new InvalidOperationException("Чтение этого вложения ещё не завершилось.");
        recognizedFiles.TryGetValue(id, out var pinned);
        var (result, worker) = WordImport.OpenPreview(path, TimeSpan.FromSeconds(15), pinned?.SafeFileHandle);
        if (pinned is not null) wordPreviewReads[id] = worker;
        return result;
    }

    internal bool KeepWordPreviewFile(string path, FileStream input, bool attach)
    {
        if (!CanEdit || !ShowWordImport) return false;
        var (id, (staged, _)) = pendingFiles.FirstOrDefault(file => StringComparer.OrdinalIgnoreCase.Equals(file.Value.Path, path));
        if (staged is not null)
        {
            if (!StringComparer.Ordinal.Equals(path, staged) || recognizedFiles.ContainsKey(id)) return false;
        }
        else
        {
            if (!attach) return false;
            id = StageFile(path, input.Length);
        }
        recognizedFiles.Add(id, input);
        return true;
    }

    internal bool RemoveStagedFile(AttachmentInfo file)
    {
        if (!pendingFiles.Remove(file.Id)) return false;
        ReleaseRecognizedFile(file.Id);
        Attachments.Remove(file);
        if (IsNew) MarkDraftChanged();
        return true;
    }

    private void ReleaseRecognizedFile(Guid id)
    {
        wordPreviewReads.Remove(id, out var reading);
        if (!recognizedFiles.Remove(id, out var input)) return;
        if (reading is null || reading.IsCompleted) input.Dispose();
        else _ = reading.ContinueWith(_ => input.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal void ReleaseRecognizedFiles()
    {
        foreach (var id in recognizedFiles.Keys.ToArray()) ReleaseRecognizedFile(id);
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

    internal void ApplyWordSuggestions(string sender, string title, bool replaceFilled)
    {
        if (!CanEdit || !ShowWordImport) return;
        if (sender.Length is > 0 and <= 500 && (replaceFilled || string.IsNullOrWhiteSpace(Sender))) Sender = sender;
        if (title.Length is > 0 and <= 500 && (replaceFilled || string.IsNullOrWhiteSpace(Title))) Title = title;
    }

    internal DocumentWrite ReadForm() => ReadForm(out _);
    internal string? ErrorField { get; private set; }

    private DocumentWrite ReadForm(out string? field)
    {
        field = nameof(RegistrationDate);
        if (!RegistrationDate.HasValue) throw new ArgumentException("Укажите дату регистрации.");
        long? number = null;
        if (Current is null)
        {
            field = nameof(RegistrationNumberText);
            if (RegistrationNumberText.Length > 19 || !long.TryParse(RegistrationNumberText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 1)
                throw new ArgumentException("Укажите положительный целый регистрационный номер (до 9223372036854775807) или нажмите «Предложить следующий».");
            number = parsed;
        }
        field = IsTripOrder ? nameof(Trips) : IsPayment ? nameof(AmountText) : null;
        var value = new DocumentWrite
        {
            Kind = Kind, Trips = IsTripOrder ? Trips.Select(t => t.Read()).ToList() : [],
            DeveloperId = IsOrder && DeveloperEmployee?.FullName == DeveloperText ? DeveloperEmployee?.Id : null,
            Developer = IsOrder && DeveloperEmployee?.FullName != DeveloperText ? DeveloperText : "",
            MemoType = IsMemo ? MemoType : "", AuthorId = IsMemo ? Author?.Id : null,
            TransferredToId = IsMemo && TransferredToEmployee?.FullName == TransferredToText ? TransferredToEmployee?.Id : null,
            TransferredTo = IsMemo && TransferredToEmployee?.FullName != TransferredToText ? TransferredToText : "",
            PaymentRecipient = IsPayment ? PaymentRecipient : "", AmountKopecks = IsPayment ? Memo.ParseAmount(AmountText) : null,
            NomenclatureCode = NomenclatureCode, Recipient = Recipient, Executor = Executor,
            RegistrationDate = DateOnly.FromDateTime(RegistrationDate.Value), RegistrationNumber = number,
            IncomingDate = IncomingDate.HasValue ? DateOnly.FromDateTime(IncomingDate.Value) : null,
            IncomingNumber = IncomingNumber, Sender = Sender, Title = IsPayment ? "" : Title, Content = Content,
            Employees = Employees.Where(e => e.IsSelected && IsMail).Select(e => new Assignment(e.Employee.Id,
                e.TransferDate.HasValue ? DateOnly.FromDateTime(e.TransferDate.Value) : null)).ToList(), Version = Current?.Version ?? 0
        };
        if (Rules.Validate(value, Current?.Year) is { } error)
        {
            field = IsMemo && !MemoTypes.ContainsKey(MemoType) ? nameof(MemoType)
                : IsMemo && Author is null ? nameof(Author)
                : IsPayment && string.IsNullOrWhiteSpace(PaymentRecipient) ? nameof(PaymentRecipient)
                : IsReport && string.IsNullOrWhiteSpace(Title) ? nameof(Title)
                : IsOutgoing && !NomenclatureCodes.Contains(NomenclatureCode) ? nameof(NomenclatureCode)
                : RegistrationDate.Value.Year < 1900 ? nameof(RegistrationDate)
                : IsTripOrder ? nameof(Trips) : null;
            throw new ArgumentException(error);
        }
        return value;
    }

    private void MarkDraftChanged()
    {
        IsDirty = true;
        FormError = ErrorField = null;
        DraftChanged?.Invoke();
    }

    internal DraftState CaptureDraft(bool interrupted) => new(Kind,
        RegistrationNumberText, RegistrationDate, IncomingDate, IncomingNumber, Sender, Title, Content,
        NomenclatureCode, Recipient, Executor, DeveloperEmployee?.Id, DeveloperText, MemoType, Author?.Id,
        TransferredToEmployee?.Id, TransferredToText, PaymentRecipient, AmountText,
        Employees.Where(e => e.IsSelected).Select(e => new DraftAssignment(e.Employee.Id, e.TransferDate)).ToArray(),
        Trips.Select(t => t.Read()).ToArray(), pendingFiles.Values.Select(f => f.Path).Concat(recoveredPaths).ToArray(), interrupted);

    internal void RestoreDraft(DraftState draft)
    {
        if (!IsNew || draft.SaveInterrupted != ViewOnly || Kind != draft.Kind)
            throw new InvalidOperationException("Этот черновик нельзя открыть для регистрации.");
        RegistrationDate = draft.RegistrationDate;
        numberRequest++;
        RegistrationSuggestionTask = Task.CompletedTask;
        findingNumber = false;
        suggestedNumber = null; suggestionError = null;
        registrationNumberEdited = true;
        SetRegistrationNumber(draft.Number);
        OnPropertyChanged(nameof(RegistrationNumberHelp));
        IncomingDate = draft.IncomingDate; IncomingNumber = draft.IncomingNumber ?? "";
        Sender = draft.Sender ?? ""; Title = draft.Title ?? ""; Content = draft.Content ?? "";
        NomenclatureCode = draft.Nomenclature ?? ""; Recipient = draft.Recipient ?? ""; Executor = draft.Executor ?? "";
        DeveloperEmployee = DeveloperOptions.FirstOrDefault(e => e.Id == draft.DeveloperId);
        DeveloperText = draft.Developer ?? "";
        MemoType = draft.MemoType ?? "payment";
        Author = AuthorOptions.FirstOrDefault(e => e.Id == draft.AuthorId);
        TransferredToEmployee = TransferOptions.FirstOrDefault(e => e.Id == draft.TransferredToId);
        TransferredToText = draft.TransferredTo ?? "";
        PaymentRecipient = draft.PaymentRecipient ?? ""; AmountText = draft.Amount ?? "";
        foreach (var choice in Employees)
            if (draft.Assignments.FirstOrDefault(e => e?.EmployeeId == choice.Employee.Id) is { } assignment)
            {
                choice.IsSelected = true;
                choice.TransferDate = assignment.Date;
            }
        Trips.Clear();
        foreach (var trip in draft.Trips)
            if (trip is not null) AddTripChoice(trip);
        recoveredPaths = draft.Paths.Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
        if (ViewOnly) IsDirty = false;
        else MarkDraftChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task SaveAsync() => !CanSave ? Task.CompletedTask : Work(async () =>
    {
        await RegistrationSuggestionTask;
        RegistrationNumberError = null;
        FormError = ErrorField = null;
        DocumentWrite value;
        string? field = null;
        try { value = ReadForm(out field); }
        catch (ArgumentException ex) { ErrorField = field; FormError = ex.Message; return; }
        if (IsNew) BeforeNewSave?.Invoke();
        try { Apply(await Journal.Save(Current?.Id, value)); }
        catch (ApiError ex) when (Current is null && ex.Status is 400 or 409)
        {
            RegistrationRejected?.Invoke();
            if (ex.Status != 409) throw;
            RegistrationNumberError = ex.Message;
            return; // Keep the exact draft, including staged files, until an explicit retry/change.
        }
        catch { SaveUncertain = true; throw; }
        SaveUncertain = false;
        IsDirty = pendingFiles.Count > 0;
        var total = pendingFiles.Count;
        foreach (var (id, (path, info)) in pendingFiles.ToArray())
        {
            OperationProgress = $"Карточка сохранена · прикрепляем файл {total - pendingFiles.Count + 1} из {total}";
            try
            {
                if (recognizedFiles.TryGetValue(id, out var input))
                {
                    input.Position = 0;
                    await Journal.Upload(Current!.Id, Current.Version, info.FileName, input);
                }
                else await Journal.Upload(Current!.Id, Current.Version, path);
            }
            catch (Exception uploadError)
            {
                SaveUncertain = true;
                throw new InvalidOperationException($"Карточка уже сохранена. Перед повтором проверьте в журнале, есть ли «{info.FileName}» среди вложений. {uploadError.Message}", uploadError);
            }
            pendingFiles.Remove(id);
            ReleaseRecognizedFile(id);
            try { Apply(await Journal.GetDocument(Current.Id)); }
            catch { SaveUncertain = true; throw; }
        }
        IsDirty = false;
    });

    public void Apply(DocumentDetail document)
    {
        // A GET after a file operation must not advance the edit version past somebody else's changed form fields.
        if (Current is not null && (document.Id != Current.Id || document.Version != Current.Version + 1))
            throw new InvalidOperationException("Во время операции документ изменён в другом экземпляре приложения. Операция могла сохраниться. Закройте и заново откройте карточку перед дальнейшим редактированием.");
        Current = document;
        SenderFromFile = TitleFromFile = false;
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
        foreach (var (_, info) in pendingFiles.Values) Attachments.Add(info);
        OnPropertyChanged(nameof(RegistrationIdentity)); OnPropertyChanged(nameof(State)); OnPropertyChanged(nameof(CanEdit)); OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(CanManageFiles)); OnPropertyChanged(nameof(CanSave)); SaveCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanAddFiles));
        OnPropertyChanged(nameof(CanCopy)); OnPropertyChanged(nameof(CopySummary)); OnPropertyChanged(nameof(CopyAction));
        OnPropertyChanged(nameof(CanMoveFolder)); OnPropertyChanged(nameof(MoveAction));
        OnPropertyChanged(nameof(CanEditRegistrationDate)); OnPropertyChanged(nameof(CanCorrectRegistration));
        OnPropertyChanged(nameof(IsNew)); OnPropertyChanged(nameof(ShowWordImport)); OnPropertyChanged(nameof(HasRegistration)); OnPropertyChanged(nameof(RegistrationNumberHelp)); SuggestRegistrationNumberCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowSharedCopy)); OnPropertyChanged(nameof(RequiresMove)); OnPropertyChanged(nameof(ImportHint));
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
        foreach (var (_, info) in pendingFiles.Values) Attachments.Add(info);
        SelectedAttachment = Attachments.FirstOrDefault(file => file.Id == selectedId);
        OnPropertyChanged(nameof(SelectedAttachmentDetails));
        OnPropertyChanged(nameof(CopySummary)); OnPropertyChanged(nameof(CopyAction)); OnPropertyChanged(nameof(CanCopy));
        OnPropertyChanged(nameof(CanMoveFolder)); OnPropertyChanged(nameof(MoveAction)); OnPropertyChanged(nameof(CanCorrectRegistration));
        OnPropertyChanged(nameof(CopyNeedsAttention)); OnPropertyChanged(nameof(CopyStatus));
        OnPropertyChanged(nameof(RequiresMove));
    }
}
