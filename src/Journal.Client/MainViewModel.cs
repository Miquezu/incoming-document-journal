using System.Collections.ObjectModel;
using Journal.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Journal.Contracts;

namespace Journal.Client;

public partial class MainViewModel(LocalJournal journal) : ObservableObject
{
    public LocalJournal Journal { get; } = journal;
    public string Account => "Локальный журнал — без авторизации";
    public ObservableCollection<DocumentRow> Documents { get; } = [];
    public ObservableCollection<EmployeeInfo> EmployeeOptions { get; } = [];
    public ObservableCollection<EmployeeInfo> Staff { get; } = [];
    public ObservableCollection<AuditRow> History { get; } = [];
    public Dictionary<string, string> Archives { get; } = new() { ["active"] = "Текущие", ["archived"] = "Архив", ["all"] = "Все" };
    public Dictionary<string, string> SharedCopyStates { get; } = new()
        { ["all"] = "Все", ["unconfirmed"] = "Не подтверждена", ["attention"] = "Требует внимания", ["completed"] = "Завершена" };
    public Dictionary<string, string> Sorts => IsTripOrder
        ? new() { ["number"] = "Номер приказа", ["date"] = "Дата приказа", ["title"] = "Название приказа" }
        : IsOrder
        ? new() { ["number"] = "Регистрационный номер", ["date"] = "Дата регистрации", ["title"] = "Тема приказа", ["developer"] = "Разработчик" }
        : IsMemo
        ? new() { ["number"] = "Регистрационный номер", ["date"] = "Дата регистрации", ["memoType"] = "Тип записки", ["author"] = "Автор",
            ["transferredTo"] = "Кому передана", ["paymentRecipient"] = "Получатели платежа", ["amount"] = "Общая сумма", ["title"] = "Тема" }
        : IsOutgoing
        ? new() { ["number"] = "Регистрационный номер", ["date"] = "Дата", ["recipient"] = "Кому", ["title"] = "Тема", ["executor"] = "ФИО исполнителя" }
        : new() { ["number"] = "Регистрационный номер", ["date"] = "Дата регистрации", ["incomingDate"] = "Дата входящего", ["incomingNumber"] = "№ входящего", ["sender"] = "Отправитель", ["title"] = "Название" };
    public Dictionary<string, string> FilterCodes { get; } = new[] { "" }.Concat(Registration.Codes).ToDictionary(c => c, c => c == "" ? "Все коды" : c);
    public IReadOnlyDictionary<string, string> FilterMemoTypes { get; } = new Dictionary<string, string>(Memo.Types) { [""] = "Оба типа" };
    public string MailSectionName => IsOutgoing ? "Исходящие" : "Входящие";
    public string SectionName => IsTripOrder ? TripOrder.Folder : IsOrder ? OrganizationOrder.Folder : IsMemo ? Memo.Folder : MailSectionName;
    public string WindowTitle => IsTripOrder ? "Журнал приказов о командировках" : IsOrder ? "Журнал приказов организации" : IsMemo ? "Журнал служебных и докладных записок" : IsOutgoing ? "Журнал исходящих документов" : "Журнал входящих документов";
    public bool IsIncoming => !IsOutgoing && !IsMemo && !IsOrder && !IsTripOrder;
    public bool IsMail => !IsMemo && !IsOrder && !IsTripOrder;
    public string PartyHeading => IsTripOrder || IsOrder ? "Реквизиты приказа" : IsMemo ? "Реквизиты записки" : IsOutgoing ? "Адресат и исполнитель" : "Реквизиты отправителя";
    public string TitleLabel => IsTripOrder ? "Название приказа" : IsOrder ? "Тема приказа" : IsMemo || IsOutgoing ? "Тема" : "Название";
    public int[] PageSizes { get; } = [25, 50, 100, 200];
    public DocumentFilter? AppliedFilter { get; private set; }
    private object? appliedDraft;
    private object Draft => (Text, Year, Number, DateFrom, DateTo, IncomingFrom, IncomingTo, IncomingNumber,
        Sender, Title, Content, Employee?.Id, TransferFrom, TransferTo, Archive, SharedCopy, PageSize, IsOutgoing, NomenclatureCode, Recipient, Executor,
        IsMemo, MemoType, Author?.Id, TransferredTo, PaymentRecipient, AmountText, IsOrder, Developer,
        IsTripOrder, TripEmployee, TripFrom, TripTo, TripCity, TripOrganization);
    public bool HasPendingFilters => appliedDraft is not null &&
        (!appliedDraft.Equals(Draft) || Sort != AppliedFilter?.Sort || Descending != AppliedFilter?.Descending);
    public string FilterButtonText
    {
        get
        {
            var count = AppliedConditions.Count;
            return count == 0 ? "Фильтры" : $"Фильтры · {count}";
        }
    }
    public string AppliedSearchSummary => string.Join(" · ", AppliedConditions);
    public string EmptySearchMessage => AppliedFilter is null || documentTotal != 0 ? "" : AppliedConditions.Count == 0
        ? "В текущих документах пока нет записей." : "По этим условиям ничего не найдено.";
    public string AppliedFilterSummary => AppliedFilter is { } f
        ? string.Join("\n", new[] { $"Состояние: {Archives[f.Archive]}" }.Concat(AppliedConditions)
            .Append($"Порядок: {Sorts[f.Sort]} {(f.Descending ? "↓" : "↑")} · {f.PageSize} строк на странице")) : "Поиск ещё не выполнен";
    private List<string> AppliedConditions
    {
        get
        {
            var conditions = new List<string>();
            if (AppliedFilter is not { } f) return conditions;
            void TextCondition(string label, string? value) { if (!string.IsNullOrWhiteSpace(value)) conditions.Add($"{label}: {value}"); }
            void Period(string label, DateOnly? from, DateOnly? to) { if (from.HasValue || to.HasValue) conditions.Add($"{label}: {from?.ToString("dd.MM.yyyy") ?? "…"} — {to?.ToString("dd.MM.yyyy") ?? "…"}"); }
            TextCondition("Поиск", f.Text); TextCondition("Год", f.Year?.ToString()); TextCondition("№ регистрации", f.Number?.ToString());
            Period("Регистрация", f.DateFrom, f.DateTo);
            TextCondition("Отправитель", f.Sender); TextCondition(f.IsTripOrder ? "Название приказа" : f.IsOrder ? "Тема приказа" : f.IsOutgoing || f.IsMemo ? "Тема" : "Название", f.Title); TextCondition("Содержание", f.Content);
            TextCondition("Командируемый", f.TripEmployee); Period("Пересечение поездки", f.TripFrom, f.TripTo);
            TextCondition("Город", f.TripCity); TextCondition("Организация", f.TripOrganization);
            TextCondition("Разработчик", f.Developer);
            TextCondition("Тип", f.MemoType is null ? null : Memo.TypeName(f.MemoType));
            if (f.AuthorId.HasValue) TextCondition("Автор", EmployeeOptions.FirstOrDefault(e => e.Id == f.AuthorId)?.FullName ?? f.AuthorId.ToString());
            TextCondition("Кому передана", f.TransferredTo); TextCondition("Получатели платежа", f.PaymentRecipient);
            TextCondition("Сумма, руб.", f.AmountKopecks.HasValue ? Memo.Amount(f.AmountKopecks) : null);
            TextCondition("Код", f.NomenclatureCode); TextCondition("Кому", f.Recipient); TextCondition("Исполнитель", f.Executor);
            TextCondition("№ входящего", f.IncomingNumber); Period("Дата входящего", f.IncomingFrom, f.IncomingTo);
            if (f.EmployeeId is { } id) conditions.Add($"Сотрудник: {EmployeeOptions.FirstOrDefault(e => e.Id == id)?.FullName ?? id.ToString()}");
            Period("Передача", f.TransferFrom, f.TransferTo);
            if (f.Archive != "active") conditions.Add($"Состояние: {Archives[f.Archive]}");
            if (f.SharedCopy != "all") conditions.Add($"Общая копия: {SharedCopyStates[f.SharedCopy]}");
            return conditions;
        }
    }
    private int auditPage = 1;
    private long documentTotal;
    private long auditTotal;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIdle))] private bool isBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIncoming)), NotifyPropertyChangedFor(nameof(SectionName)), NotifyPropertyChangedFor(nameof(WindowTitle)),
        NotifyPropertyChangedFor(nameof(MailSectionName)), NotifyPropertyChangedFor(nameof(Sorts)), NotifyPropertyChangedFor(nameof(PartyHeading)), NotifyPropertyChangedFor(nameof(TitleLabel))] private bool isOutgoing;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIncoming)), NotifyPropertyChangedFor(nameof(IsMail)), NotifyPropertyChangedFor(nameof(SectionName)),
        NotifyPropertyChangedFor(nameof(WindowTitle)), NotifyPropertyChangedFor(nameof(Sorts)), NotifyPropertyChangedFor(nameof(PartyHeading)),
        NotifyPropertyChangedFor(nameof(TitleLabel))] private bool isMemo;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIncoming)), NotifyPropertyChangedFor(nameof(IsMail)), NotifyPropertyChangedFor(nameof(SectionName)),
        NotifyPropertyChangedFor(nameof(WindowTitle)), NotifyPropertyChangedFor(nameof(Sorts)), NotifyPropertyChangedFor(nameof(PartyHeading)),
        NotifyPropertyChangedFor(nameof(TitleLabel))] private bool isOrder;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIncoming)), NotifyPropertyChangedFor(nameof(IsMail)), NotifyPropertyChangedFor(nameof(SectionName)),
        NotifyPropertyChangedFor(nameof(WindowTitle)), NotifyPropertyChangedFor(nameof(Sorts)), NotifyPropertyChangedFor(nameof(PartyHeading)),
        NotifyPropertyChangedFor(nameof(TitleLabel))] private bool isTripOrder;
    public bool IsIdle => !IsBusy;
    [ObservableProperty] private string status = "Готово";
    [ObservableProperty] private string pageStatus = "";
    [ObservableProperty] private string auditStatus = "";
    [ObservableProperty] private string auditPageStatus = "";
    [ObservableProperty] private string auditScope = "Документ и период (UTC)";
    [ObservableProperty] private DocumentRow? selectedDocument;
    [ObservableProperty] private EmployeeInfo? selectedStaff;
    [ObservableProperty] private AuditRow? selectedAudit;
    [ObservableProperty] private AuditDetails selectedAuditDetails = AuditDetails.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string text = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string year = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string number = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private DateTime? dateFrom;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private DateTime? dateTo;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private DateTime? incomingFrom;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private DateTime? incomingTo;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string incomingNumber = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string sender = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string title = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string content = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string nomenclatureCode = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string recipient = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string executor = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string developer = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string tripEmployee = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private DateTime? tripFrom;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private DateTime? tripTo;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string tripCity = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string tripOrganization = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string memoType = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private EmployeeInfo? author;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string transferredTo = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string paymentRecipient = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string amountText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private EmployeeInfo? employee;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private DateTime? transferFrom;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private DateTime? transferTo;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string archive = "active";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string sharedCopy = "all";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private string sort = "number";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private bool descending = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingFilters))] private int pageSize = 50;
    [ObservableProperty] private string auditDocumentId = "";
    [ObservableProperty] private string auditText = "";
    [ObservableProperty] private DateTime? auditFrom;
    [ObservableProperty] private DateTime? auditTo;

    partial void OnSelectedAuditChanged(AuditRow? value) => SelectedAuditDetails = value is null ? AuditDetails.Empty : AuditDetails.Parse(value.Data);

    public async Task Work(Func<Task> action)
    {
        if (IsBusy) return;
        IsBusy = true;
        try { await Ui.Run(action); }
        finally { IsBusy = false; }
    }

    public Task Initialize() => Work(async () =>
    {
        await LoadDirectories();
        await SearchCore(BuildFilter(), applyDraft: true);
        await AuditCore();
    });

    public async Task LoadDirectories()
    {
        var selected = Employee?.Id;
        var selectedAuthor = Author?.Id;
        var staff = await Journal.Employees();
        Staff.Clear(); EmployeeOptions.Clear();
        EmployeeOptions.Add(new EmployeeInfo(Guid.Empty, "Все сотрудники", true));
        foreach (var e in staff) { Staff.Add(e); EmployeeOptions.Add(e); }
        Employee = EmployeeOptions.FirstOrDefault(e => e.Id == selected) ?? EmployeeOptions[0];
        Author = EmployeeOptions.FirstOrDefault(e => e.Id == selectedAuthor) ?? EmployeeOptions[0];
    }

    private static DateOnly? Date(DateTime? value) => value.HasValue ? DateOnly.FromDateTime(value.Value) : null;
    internal DocumentFilter BuildFilter()
    {
        int? y = string.IsNullOrWhiteSpace(Year) ? null : int.TryParse(Year, out var parsedYear) ? parsedYear : throw new ArgumentException("Год должен быть числом.");
        long? n = string.IsNullOrWhiteSpace(Number) ? null : long.TryParse(Number, out var parsedNumber) ? parsedNumber : throw new ArgumentException("Номер должен быть числом.");
        var f = new DocumentFilter
        {
            IsTripOrder = IsTripOrder, TripEmployee = TripEmployee, TripFrom = Date(TripFrom), TripTo = Date(TripTo), TripCity = TripCity, TripOrganization = TripOrganization,
            IsOrder = IsOrder, Developer = Developer,
            IsMemo = IsMemo, MemoType = MemoType, AuthorId = Author?.Id == Guid.Empty ? null : Author?.Id,
            TransferredTo = TransferredTo, PaymentRecipient = PaymentRecipient, AmountKopecks = string.IsNullOrWhiteSpace(AmountText) ? null : Memo.ParseAmount(AmountText),
            IsOutgoing = IsOutgoing, NomenclatureCode = NomenclatureCode, Recipient = Recipient, Executor = Executor,
            Text = Text, Year = y, Number = n, DateFrom = Date(DateFrom), DateTo = Date(DateTo), IncomingFrom = Date(IncomingFrom),
            IncomingTo = Date(IncomingTo), IncomingNumber = IncomingNumber, Sender = Sender, Title = Title, Content = Content,
            EmployeeId = Employee?.Id == Guid.Empty ? null : Employee?.Id, TransferFrom = Date(TransferFrom), TransferTo = Date(TransferTo),
            Archive = Archive, SharedCopy = SharedCopy, Sort = Sort, Descending = Descending, PageSize = PageSize
        };
        if (Rules.Validate(f) is { } error) throw new ArgumentException(error);
        return f;
    }

    internal void LoadFilterDraft(DocumentFilter f)
    {
        if ((f.IsOutgoing, f.IsMemo, f.IsOrder, f.IsTripOrder) != (IsOutgoing, IsMemo, IsOrder, IsTripOrder))
            throw new ArgumentException("Этот фильтр относится к другому журналу.");
        if (Rules.Validate(f) is { } error) throw new ArgumentException(error);
        if (f.Sort is not { } sortKey || !Sorts.ContainsKey(sortKey) || !PageSizes.Contains(f.PageSize))
            throw new ArgumentException("В фильтре сохранены недоступные настройки вида таблицы.");
        EmployeeInfo? FindEmployee(Guid? id) => id is { } key
            ? EmployeeOptions.FirstOrDefault(e => e.Id == key) ?? throw new ArgumentException("Сотрудник из сохранённого фильтра не найден.")
            : EmployeeOptions.FirstOrDefault(e => e.Id == Guid.Empty);
        var selectedEmployee = FindEmployee(f.EmployeeId);
        var selectedAuthor = FindEmployee(f.AuthorId);

        static DateTime? Day(DateOnly? value) => value?.ToDateTime(TimeOnly.MinValue);
        Text = f.Text ?? ""; Year = f.Year?.ToString() ?? ""; Number = f.Number?.ToString() ?? "";
        DateFrom = Day(f.DateFrom); DateTo = Day(f.DateTo); IncomingFrom = Day(f.IncomingFrom); IncomingTo = Day(f.IncomingTo);
        IncomingNumber = f.IncomingNumber ?? ""; Sender = f.Sender ?? ""; Title = f.Title ?? ""; Content = f.Content ?? "";
        Employee = selectedEmployee; TransferFrom = Day(f.TransferFrom); TransferTo = Day(f.TransferTo);
        NomenclatureCode = f.NomenclatureCode ?? ""; Recipient = f.Recipient ?? ""; Executor = f.Executor ?? "";
        MemoType = f.MemoType ?? ""; Author = selectedAuthor; TransferredTo = f.TransferredTo ?? "";
        PaymentRecipient = f.PaymentRecipient ?? ""; AmountText = Memo.Amount(f.AmountKopecks); Developer = f.Developer ?? "";
        TripEmployee = f.TripEmployee ?? ""; TripFrom = Day(f.TripFrom); TripTo = Day(f.TripTo);
        TripCity = f.TripCity ?? ""; TripOrganization = f.TripOrganization ?? "";
        Archive = f.Archive; SharedCopy = f.SharedCopy; Sort = sortKey; Descending = f.Descending; PageSize = f.PageSize;
    }

    private async Task SearchCore(DocumentFilter f, bool applyDraft = false)
    {
        var draft = applyDraft ? Draft : null;
        var result = await Journal.Search(f);
        if (result.Items.Count == 0 && f.Page > 1)
        {
            f.Page = Math.Max(1, (int)Math.Ceiling((double)result.Total / f.PageSize));
            result = await Journal.Search(f);
        }
        Documents.Clear();
        foreach (var row in result.Items) Documents.Add(row);
        documentTotal = result.Total;
        AppliedFilter = f;
        if (applyDraft) appliedDraft = draft;
        OnPropertyChanged(nameof(AppliedFilter));
        OnPropertyChanged(nameof(HasPendingFilters)); OnPropertyChanged(nameof(FilterButtonText));
        OnPropertyChanged(nameof(AppliedSearchSummary)); OnPropertyChanged(nameof(AppliedFilterSummary)); OnPropertyChanged(nameof(EmptySearchMessage));
        Status = $"Найдено: {result.Total}";
        PageStatus = $"Страница {f.Page} из {Math.Max(1, (long)Math.Ceiling((double)result.Total / f.PageSize))}";
    }

    [RelayCommand] private Task SearchAsync() => Work(() => SearchCore(BuildFilter(), applyDraft: true));
    public Task SortBy(string sort) => Work(async () =>
    {
        if (AppliedFilter is not { } applied || !Sorts.ContainsKey(sort)) return;
        var draftSort = (Sort, Descending);
        var filter = applied.Copy();
        filter.Sort = sort; filter.Descending = applied.Sort == sort && !applied.Descending; filter.Page = 1;
        await SearchCore(filter);
        // Keep other drafts, including edits made while the server query was running.
        if ((Sort, Descending) == draftSort) { Sort = filter.Sort; Descending = filter.Descending; }
    });
    [RelayCommand] private Task RefreshAsync() => Work(() => SearchCore(AppliedFilter ?? BuildFilter()));
    [RelayCommand] private Task PreviousAsync() => Work(async () =>
    {
        if (AppliedFilter is not { Page: > 1 } f) return;
        var old = f.Page; f.Page--;
        try { await SearchCore(f); } catch { f.Page = old; throw; }
    });
    [RelayCommand] private Task NextAsync() => Work(async () =>
    {
        if (AppliedFilter is not { } f || (long)f.Page * f.PageSize >= documentTotal) return;
        var old = f.Page; f.Page++;
        try { await SearchCore(f); } catch { f.Page = old; throw; }
    });
    [RelayCommand] private Task ResetAsync()
    {
        ResetDraft();
        return SearchAsync();
    }

    private void ResetDraft()
    {
        Text = Year = Number = IncomingNumber = Sender = Title = Content = NomenclatureCode = Recipient = Executor = Developer = "";
        TripEmployee = TripCity = TripOrganization = ""; TripFrom = TripTo = null;
        MemoType = TransferredTo = PaymentRecipient = AmountText = ""; Author = EmployeeOptions.FirstOrDefault();
        DateFrom = DateTo = IncomingFrom = IncomingTo = TransferFrom = TransferTo = null;
        Employee = EmployeeOptions.FirstOrDefault(); Archive = "active"; Sort = "number"; Descending = true; PageSize = 50;
        SharedCopy = "all";
    }

    [RelayCommand] private Task IncomingAsync() => SelectSection(false);
    [RelayCommand] private Task OutgoingAsync() => SelectSection(true);
    [RelayCommand] private Task MemosAsync() => SelectSection(false, memo: true);
    [RelayCommand] private Task OrdersAsync() => SelectSection(false, order: true);
    [RelayCommand] private Task TripOrdersAsync() => SelectSection(false, tripOrder: true);
    private Task SelectSection(bool outgoing, bool memo = false, bool order = false, bool tripOrder = false) => Work(async () =>
    {
        if (IsOutgoing == outgoing && IsMemo == memo && IsOrder == order && IsTripOrder == tripOrder) return;
        SelectedDocument = null; Documents.Clear(); AppliedFilter = null; appliedDraft = null;
        OnPropertyChanged(nameof(AppliedFilter));
        IsOutgoing = outgoing; IsMemo = memo; IsOrder = order; IsTripOrder = tripOrder;
        ResetDraft();
        await SearchCore(BuildFilter(), applyDraft: true);
    });

    [RelayCommand] private Task ArchiveAsync() => ChangeState("archive", "Отправить выбранный документ в архив?");
    [RelayCommand] private Task RestoreAsync() => ChangeState("restore", "Восстановить выбранный документ из архива?");
    private Task ChangeState(string action, string question) => Work(async () =>
    {
        if (SelectedDocument is not { } row || !Ui.Confirm(question)) return;
        await Journal.Archive(row.Id, row.Version, action == "archive");
        await SearchCore(AppliedFilter ?? BuildFilter());
    });
    [RelayCommand] private Task DeleteAsync() => Work(async () =>
    {
        if (SelectedDocument is not { } row || Ui.ConfirmDeletion(System.Windows.Application.Current?.MainWindow,
            $"Окончательно удалить документ № {row.DisplayNumber} за {row.Year} год и его локальные вложения?\nВосстановить документ нельзя. Номер не освободится, история сохранится.") is not { } deleteNetwork) return;
        await Journal.Delete(row.Id, row.Version, deleteNetwork);
        await SearchCore(AppliedFilter ?? BuildFilter());
    });

    [RelayCommand] private Task AuditSearchAsync() => Work(async () => { auditPage = 1; await AuditCore(); });
    [RelayCommand] private Task AuditPreviousAsync() => Work(async () => { if (auditPage > 1) { auditPage--; await AuditCore(); } });
    [RelayCommand] private Task AuditNextAsync() => Work(async () => { if ((long)auditPage * 50 < auditTotal) { auditPage++; await AuditCore(); } });
    private async Task AuditCore()
    {
        Guid? id = string.IsNullOrWhiteSpace(AuditDocumentId) ? null : Guid.TryParse(AuditDocumentId, out var parsed) ? parsed : throw new ArgumentException("ID документа должен быть GUID. Для поиска по номеру используйте текстовый поиск истории.");
        var result = await Journal.History(new AuditFilter { DocumentId = id, Text = AuditText, From = Date(AuditFrom), To = Date(AuditTo), Page = auditPage });
        SelectedAudit = null;
        History.Clear();
        foreach (var row in result.Items) History.Add(row);
        auditTotal = result.Total;
        AuditScope = $"Документ и период (UTC) · {(id.HasValue ? "один документ" : "все документы")}" + (AuditFrom.HasValue || AuditTo.HasValue ? " · задан период" : "");
        AuditStatus = $"Событий: {result.Total}";
        AuditPageStatus = $"Страница {auditPage} из {Math.Max(1, (long)Math.Ceiling(result.Total / 50.0))}";
    }

    public Task ShowDocumentHistory(Guid id)
    {
        AuditDocumentId = id.ToString(); AuditText = ""; auditPage = 1;
        return Work(AuditCore);
    }
}
