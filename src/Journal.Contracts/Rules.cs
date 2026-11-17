namespace Journal.Contracts;

public static class Rules
{
    public static string? Validate(DocumentWrite value, int? existingYear = null)
    {
        if (value.IsTripOrder && (value.IsOrder || value.IsMemo || value.IsOutgoing)) return "Командировки относятся только к журналу приказов о командировках.";
        if (value.Trips is null || value.Trips.Any(t => t is null)) return "Список командировок не может быть null.";
        if (!value.IsTripOrder && value.Trips.Count > 0) return "Поездки доступны только в журнале приказов о командировках.";
        if (value.IsTripOrder)
        {
            if (value.Employees?.Count > 0 || value.IncomingDate.HasValue || !string.IsNullOrEmpty(value.IncomingNumber) ||
                !string.IsNullOrEmpty(value.Sender) || !string.IsNullOrEmpty(value.Recipient) || !string.IsNullOrEmpty(value.Executor) || !string.IsNullOrEmpty(value.Content))
                return "У приказа о командировках нет реквизитов почты, содержания и дат передачи.";
            if (value.Trips.Count > 500) return "Не более 500 командируемых в приказе.";
            foreach (var trip in value.Trips)
            {
                if (trip.FullName is null || trip.City is null || trip.Organization is null) return "Поля поездки не могут быть null.";
                if (trip.EmployeeId == Guid.Empty || trip.EmployeeId.HasValue && !string.IsNullOrWhiteSpace(trip.FullName))
                    return "Командируемый: выберите сотрудника или введите ФИО, не оба значения.";
                if (trip.FullName.Length > 200 || trip.FullName.Any(char.IsControl) ||
                    trip.City.Length > 500 || trip.Organization.Length > 500 || trip.City.Contains('\0') || trip.Organization.Contains('\0'))
                    return "ФИО — до 200 символов без управляющих символов, город и организация — до 500 без нулевого символа.";
                if (trip.From > trip.To) return "Окончание командировки не может быть раньше начала.";
            }
            var ids = value.Trips.Where(t => t.EmployeeId.HasValue).Select(t => t.EmployeeId).ToArray();
            var names = value.Trips.Where(t => !string.IsNullOrWhiteSpace(t.FullName)).Select(t => TripOrder.PersonKey(t.FullName)).ToArray();
            if (ids.Distinct().Count() != ids.Length || names.Distinct().Count() != names.Length)
                return "Один человек не может повторяться в приказе.";
        }
        if (value.IsOrder && (value.IsMemo || value.IsOutgoing)) return "Приказ относится только к журналу приказов организации.";
        if (value.IsOrder)
        {
            if (value.DeveloperId.HasValue && !string.IsNullOrWhiteSpace(value.Developer))
                return "Разработчик: выберите сотрудника или введите текст, не оба значения.";
            if (value.Employees?.Count > 0 || value.IncomingDate.HasValue || !string.IsNullOrEmpty(value.IncomingNumber) ||
                !string.IsNullOrEmpty(value.Sender) || !string.IsNullOrEmpty(value.Recipient) || !string.IsNullOrEmpty(value.Executor) || !string.IsNullOrEmpty(value.Content))
                return "У приказа нет входящих/исходящих реквизитов, содержания и дат передачи.";
        }
        else if (value.DeveloperId.HasValue || !string.IsNullOrEmpty(value.Developer))
            return "Разработчик доступен только в журнале приказов организации.";
        if (value.IsMemo && value.IsOutgoing) return "Записка не может быть исходящим документом.";
        if (value.IsMemo)
        {
            if (string.IsNullOrEmpty(value.MemoType) || !Memo.Types.ContainsKey(value.MemoType)) return "Выберите тип записки.";
            if (value.AuthorId is null || value.AuthorId == Guid.Empty) return "Выберите автора из сотрудников.";
            if (value.TransferredToId.HasValue && !string.IsNullOrWhiteSpace(value.TransferredTo))
                return "Кому передана: выберите сотрудника или введите текст, не оба значения.";
            if (value.MemoType == "payment" && (string.IsNullOrWhiteSpace(value.PaymentRecipient) || value.AmountKopecks is null or <= 0))
                return "Для оплаты укажите получателя платежа и положительную общую сумму в рублях.";
            if (value.MemoType == "report" && string.IsNullOrWhiteSpace(value.Title)) return "Укажите тему докладной.";
            if (value.Employees?.Count > 0 || value.IncomingDate.HasValue || !string.IsNullOrEmpty(value.IncomingNumber) ||
                !string.IsNullOrEmpty(value.Sender) || !string.IsNullOrEmpty(value.Recipient) || !string.IsNullOrEmpty(value.Executor) || !string.IsNullOrEmpty(value.Content))
                return "У записки нет входящих/исходящих реквизитов, содержания и дат передачи.";
            if (value.MemoType == "payment" && !string.IsNullOrEmpty(value.Title) ||
                value.MemoType == "report" && (!string.IsNullOrEmpty(value.PaymentRecipient) || value.AmountKopecks.HasValue))
                return "Реквизиты оплаты и тема докладной относятся к разным типам записки.";
        }
        else if (value.MemoType != "" || value.AuthorId.HasValue || value.TransferredToId.HasValue ||
            !string.IsNullOrEmpty(value.TransferredTo) || !string.IsNullOrEmpty(value.PaymentRecipient) || value.AmountKopecks.HasValue)
            return "Реквизиты записки доступны только в журнале записок.";
        if (value.IsOutgoing ? !Registration.Codes.Contains(value.NomenclatureCode) : value.NomenclatureCode != "")
            return "Для исходящих выберите код номенклатуры 01–07; у входящих код отсутствует.";
        if (value.Employees is null || value.Employees.Any(e => e is null))
            return "Списки документа не могут быть null; используйте пустой список.";
        if (new[] { value.Title, value.Sender, value.IncomingNumber, value.Content, value.Recipient, value.Executor, value.TransferredTo, value.PaymentRecipient, value.Developer }.Any(s => s?.Contains('\0') == true))
            return "Текстовые поля не могут содержать нулевой символ.";
        if (value.RegistrationDate == default) return "Укажите дату регистрации.";
        if (value.RegistrationDate.Year is < 1900 or > 9999) return "Год регистрации должен быть не ранее 1900.";
        if (value.RegistrationNumber is <= 0) return "Регистрационный номер должен быть положительным целым числом (до 9223372036854775807).";
        if (existingYear.HasValue && value.RegistrationDate.Year != existingYear)
            return "Для изменения регистрации используйте отдельное действие «Исправить регистрацию».";
        if (value.Title?.Length > 500 || value.Sender?.Length > 500 || value.IncomingNumber?.Length > 100 || value.Content?.Length > 100_000)
            return "Превышена длина поля: название/отправитель — 500, входящий номер — 100, содержание — 100000 символов.";
        if (value.Recipient?.Length > 500 || value.Executor?.Length > 200)
            return "Кому — до 500 символов, ФИО исполнителя — до 200 символов.";
        if (value.TransferredTo?.Length > 500 || value.PaymentRecipient?.Length > 2000)
            return "Кому передана — до 500 символов, получатели платежа — до 2000 символов.";
        if (value.Developer?.Length > 500) return "Разработчик — до 500 символов.";
        if (value.Employees.Count > 500) return "Слишком много назначений.";
        if (value.Employees.Select(e => e.EmployeeId).Distinct().Count() != value.Employees.Count)
            return "Сотрудник указан несколько раз.";
        return null;
    }

    public static string? Validate(RegistrationCorrection value)
    {
        if (value.NomenclatureCode is not null && !Registration.Codes.Contains(value.NomenclatureCode))
            return "Выберите код номенклатуры 01–07.";
        if (value.RegistrationDate.Year < 1900 || value.Year is < 1900 or > 9999 || value.Year != value.RegistrationDate.Year)
            return "Укажите дату не ранее 1900 года и совпадающий с ней год регистрации.";
        if (value.Number < 1) return "Регистрационный номер должен быть положительным целым числом (до 9223372036854775807).";
        if (string.IsNullOrWhiteSpace(value.Reason) || value.Reason.Length > 2000 || value.Reason.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            return "Укажите причину исправления (1–2000 символов, без управляющих символов).";
        if (value.Version < 1) return "Не указана версия карточки. Откройте её заново.";
        return null;
    }

    public static bool CanCorrectRegistration(DateTimeOffset createdAt, DateTimeOffset now) =>
        now >= createdAt && DateOnly.FromDateTime(now.LocalDateTime).DayNumber - DateOnly.FromDateTime(createdAt.LocalDateTime).DayNumber is >= 0 and < 7;

    public static string? Validate(DocumentFilter f)
    {
        if (f.IsTripOrder && (f.IsOrder || f.IsMemo || f.IsOutgoing)) return "Командировки относятся только к журналу приказов о командировках.";
        if (!f.IsTripOrder && (!string.IsNullOrEmpty(f.TripEmployee) || f.TripFrom.HasValue || f.TripTo.HasValue ||
            !string.IsNullOrEmpty(f.TripCity) || !string.IsNullOrEmpty(f.TripOrganization))) return "Фильтры поездок доступны только в журнале приказов о командировках.";
        if (f.IsTripOrder && (!string.IsNullOrEmpty(f.Developer) || !string.IsNullOrEmpty(f.MemoType) || f.AuthorId.HasValue ||
            !string.IsNullOrEmpty(f.TransferredTo) || !string.IsNullOrEmpty(f.PaymentRecipient) || f.AmountKopecks.HasValue ||
            f.TransferFrom.HasValue || f.TransferTo.HasValue || f.IncomingFrom.HasValue || f.IncomingTo.HasValue ||
            !string.IsNullOrEmpty(f.IncomingNumber) || !string.IsNullOrEmpty(f.Sender) || !string.IsNullOrEmpty(f.Recipient) ||
            !string.IsNullOrEmpty(f.Executor) || !string.IsNullOrEmpty(f.Content)))
            return "Для командировок используйте название и фильтры поездки, без реквизитов других журналов.";
        if (f.IsOrder && (f.IsMemo || f.IsOutgoing)) return "Приказ относится только к журналу приказов организации.";
        if (!f.IsOrder && !string.IsNullOrEmpty(f.Developer)) return "Разработчик доступен только в журнале приказов организации.";
        if (f.IsOrder && (!string.IsNullOrEmpty(f.MemoType) || f.AuthorId.HasValue || !string.IsNullOrEmpty(f.TransferredTo) ||
            !string.IsNullOrEmpty(f.PaymentRecipient) || f.AmountKopecks.HasValue || f.EmployeeId.HasValue || f.TransferFrom.HasValue || f.TransferTo.HasValue ||
            f.IncomingFrom.HasValue || f.IncomingTo.HasValue || !string.IsNullOrEmpty(f.IncomingNumber) || !string.IsNullOrEmpty(f.Sender) ||
            !string.IsNullOrEmpty(f.Recipient) || !string.IsNullOrEmpty(f.Executor) || !string.IsNullOrEmpty(f.Content)))
            return "Для приказов используйте тему и разработчика, без реквизитов почты/записок и передачи.";
        if (f.IsMemo && f.IsOutgoing || !string.IsNullOrEmpty(f.MemoType) && (!f.IsMemo || !Memo.Types.ContainsKey(f.MemoType)))
            return "Некорректный раздел или тип записки.";
        if (f.AmountKopecks is <= 0) return "Сумма должна быть положительной.";
        if (f.IsMemo && (f.TransferFrom.HasValue || f.TransferTo.HasValue || f.EmployeeId.HasValue))
            return "У записок нет назначений с датой передачи; используйте автора и поле «Кому передана».";
        if (!string.IsNullOrEmpty(f.NomenclatureCode) && (!f.IsOutgoing || !Registration.Codes.Contains(f.NomenclatureCode)))
            return "Код номенклатуры 01–07 доступен только в исходящих.";
        if (f.Page < 1 || f.PageSize is < 1 or > 200) return "Недопустимый размер или номер страницы.";
        if (f.Year is < 1900 or > 9999 || f.Number is < 1) return "Некорректный год или номер.";
        if (f.DateFrom > f.DateTo || f.IncomingFrom > f.IncomingTo || f.TransferFrom > f.TransferTo || f.TripFrom > f.TripTo)
            return "Начало периода позже окончания.";
        if (f.Archive is not ("active" or "archived" or "all")) return "Неизвестный режим архива.";
        if (f.SharedCopy is not ("all" or "unconfirmed" or "attention" or "completed")) return "Неизвестное состояние общей копии.";
        if (new[] { f.Text, f.Sender, f.Title, f.Content, f.IncomingNumber, f.Recipient, f.Executor, f.TransferredTo, f.PaymentRecipient, f.Developer,
            f.TripEmployee, f.TripCity, f.TripOrganization }.Any(s => s?.Length > 500 || s?.Contains('\0') == true))
            return "Поисковая строка: максимум 500 символов, без нулевого символа.";
        return null;
    }

}
