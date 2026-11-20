using System.IO;
using System.Text.Json;
using Journal.Client;
using Journal.Contracts;

namespace Journal.Client.Tests;

public sealed class BasedOnClientTests
{
    [Theory]
    [InlineData("incoming")] [InlineData("outgoing")] [InlineData("payment")]
    [InlineData("report")] [InlineData("order")] [InlineData("trip")]
    public async Task Based_on_archived_card_is_an_independent_unsaved_draft_with_fresh_registration_and_no_files_copy_or_history(string kind)
    {
        using var data = new ClientDatabase(); var journal = data.Journal; var staff = await Staff(data);
        var today = DateOnly.FromDateTime(DateTime.Today);
        await journal.Save(null, Write(kind, staff, today, 41));
        var expected = Write(kind, staff, new(today.Year - 1, 2, 3), 7);
        var source = await journal.Save(null, expected);
        var root = Path.Combine(Path.GetDirectoryName(journal.DatabasePath)!, "Зарегистрированная почта");
        Directory.CreateDirectory(root); await journal.SetRegisteredMailRoot(root);
        var path = Path.Combine(Path.GetDirectoryName(journal.DatabasePath)!, "Исходное вложение.txt");
        await File.WriteAllTextAsync(path, "Синтетическое вложение");
        Assert.Null(await journal.Upload(source.Id, source.Version, path));
        source = await journal.GetDocument(source.Id);
        Assert.Null(await journal.ConfirmSharedCopy(source.Id, source.Version,
            await journal.RegisteredMailRoot(source.IsOutgoing, source.IsMemo, source.IsOrder, source.IsTripOrder)));
        await journal.Archive(source.Id, source.Version, true);
        source = await journal.GetDocument(source.Id);
        var snapshot = JsonSerializer.Serialize(source);
        var history = JsonSerializer.Serialize(await journal.History(new() { DocumentId = source.Id }));
        Assert.Single(source.Attachments); Assert.NotNull(source.SharedCopy);

        var vm = new DocumentEditorViewModel(journal, source, staff, createBasedOn: true);
        await vm.RegistrationSuggestionTask;
        Assert.Null(vm.Current); Assert.True(vm.IsNew); Assert.False(vm.HasRegistration);
        Assert.True(vm.CanEdit); Assert.True(vm.CanSave); Assert.True(vm.IsDirty);
        Assert.True(vm.CanEditRegistrationDate); Assert.False(vm.CanCorrectRegistration);
        Assert.Empty(vm.Attachments); Assert.False(vm.CanManageFiles); Assert.False(vm.CanCopy); Assert.False(vm.CanMoveFolder);
        Assert.Contains("не сохранена", vm.RegistrationIdentity); Assert.False(vm.HasBasedOnWarning);
        expected.RegistrationDate = today; expected.RegistrationNumber = 42;
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(vm.ReadForm()));

        // Opening, editing and abandoning another draft must not reserve numbers or mutate the source.
        var abandoned = new DocumentEditorViewModel(journal, source, staff, createBasedOn: true);
        await abandoned.RegistrationSuggestionTask;
        abandoned.Title = "Несохранённая тема";
        if (abandoned.IsMail) abandoned.Employees[0].IsSelected = false;
        if (abandoned.IsTripOrder) abandoned.Trips[0].City = "Несохранённый город";
        Assert.Equal(snapshot, JsonSerializer.Serialize(source));
        Assert.Equal(snapshot, JsonSerializer.Serialize(await journal.GetDocument(source.Id)));
        Assert.Equal(history, JsonSerializer.Serialize(await journal.History(new() { DocumentId = source.Id })));
        Assert.Equal(42, await journal.NextRegistrationNumber(today.Year, vm.IsOutgoing, vm.IsMemo, vm.IsOrder, vm.IsTripOrder));

        await vm.SaveCommand.ExecuteAsync(null);
        var saved = vm.Current!;
        Assert.NotNull(saved); Assert.NotEqual(source.Id, saved.Id); Assert.Equal(1, saved.Version);
        Assert.False(saved.IsArchived); Assert.False(vm.IsDirty); Assert.Equal(42, saved.Number);
        Assert.Equal(today, saved.RegistrationDate); Assert.Equal(today.Year, saved.Year);
        Assert.Empty(saved.Attachments); Assert.Null(saved.SharedCopy);
        var audit = Assert.Single((await journal.History(new() { DocumentId = saved.Id })).Items);
        Assert.Equal("Создание документа", audit.Action);
        Assert.DoesNotContain(source.Id.ToString(), audit.Data);
        Assert.Equal(snapshot, JsonSerializer.Serialize(await journal.GetDocument(source.Id)));
        Assert.Equal(history, JsonSerializer.Serialize(await journal.History(new() { DocumentId = source.Id })));
        Assert.Equal("Синтетическое вложение", await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("incoming")] [InlineData("outgoing")] [InlineData("payment")]
    [InlineData("report")] [InlineData("order")] [InlineData("trip")]
    public async Task Disabled_assignments_are_skipped_with_a_warning_without_bypassing_server_checks_or_losing_other_trip_fields(string kind)
    {
        using var data = new ClientDatabase(); var journal = data.Journal; var staff = await Staff(data);
        var active = staff[0]; var disabled = staff[1];
        var source = await journal.Save(null, Write(kind, staff, DateOnly.FromDateTime(DateTime.Today), 1));
        await journal.SaveEmployee(disabled.Id, new(disabled.FullName, false));
        staff = await journal.Employees();
        var snapshot = JsonSerializer.Serialize(source);
        var vm = new DocumentEditorViewModel(journal, source, staff, createBasedOn: true);
        await vm.RegistrationSuggestionTask;
        Assert.True(vm.HasBasedOnWarning); Assert.Contains(disabled.FullName, vm.BasedOnWarning);
        Assert.Contains("Обязательные поля заполните вручную", vm.BasedOnWarning);
        Assert.All(vm.AuthorOptions.Concat(vm.TransferOptions).Concat(vm.DeveloperOptions), e => Assert.True(e.IsActive));
        Assert.All(vm.Employees, e => Assert.True(e.Employee.IsActive));
        if (vm.IsMemo)
        {
            Assert.Null(vm.Author); Assert.Null(vm.TransferredToEmployee); Assert.Empty(vm.TransferredToText);
            Assert.Contains("Автор:", vm.BasedOnWarning); Assert.Contains("Кому передана:", vm.BasedOnWarning);
            Assert.Throws<ArgumentException>(() => vm.ReadForm());
            vm.Author = active;
        }
        if (vm.IsOrder)
        {
            Assert.Null(vm.DeveloperEmployee); Assert.Empty(vm.DeveloperText);
            Assert.Contains("Разработчик:", vm.BasedOnWarning);
        }
        if (vm.IsMail)
        {
            var assignment = Assert.Single(vm.Employees);
            Assert.Equal(active.Id, assignment.Employee.Id); Assert.True(assignment.IsSelected);
            Assert.Equal(source.Employees.Single(e => e.EmployeeId == active.Id).TransferDate?.ToDateTime(TimeOnly.MinValue), assignment.TransferDate);
            Assert.Contains("Передача:", vm.BasedOnWarning);
        }
        if (vm.IsTripOrder)
        {
            Assert.Equal(4, vm.Trips.Count);
            Assert.Equal(active.Id, vm.Trips[0].Employee!.Id);
            var original = source.Trips[1]; var skipped = vm.Trips[1].Read();
            Assert.Equal(original with { EmployeeId = null, FullName = "" }, skipped);
            Assert.All(vm.Trips, t => Assert.All(t.EmployeeOptions, e => Assert.True(e.IsActive)));
            Assert.Equal(source.Trips[2], vm.Trips[2].Read()); Assert.Equal(source.Trips[3], vm.Trips[3].Read());
            Assert.Contains("Командируемый, строка 2:", vm.BasedOnWarning);
            Assert.Contains("даты, город и организация сохранены", vm.BasedOnWarning);
        }

        var invalid = vm.ReadForm();
        if (vm.IsMemo) invalid.AuthorId = disabled.Id;
        else if (vm.IsOrder) invalid.DeveloperId = disabled.Id;
        else if (vm.IsTripOrder) invalid.Trips[1] = invalid.Trips[1] with { EmployeeId = disabled.Id };
        else invalid.Employees.Add(new(disabled.Id, null));
        Assert.Equal(400, (await Assert.ThrowsAsync<Journal.Data.ApiError>(() => journal.Save(null, invalid))).Status);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.NotNull(vm.Current); Assert.False(vm.IsDirty);
        Assert.Equal(snapshot, JsonSerializer.Serialize(await journal.GetDocument(source.Id)));
        Assert.Equal(snapshot, JsonSerializer.Serialize(source));
    }

    [Theory]
    [InlineData("payment")] [InlineData("report")] [InlineData("order")] [InlineData("trip")]
    public async Task Free_text_roles_and_empty_trip_orders_are_preserved_without_default_substitution(string kind)
    {
        using var data = new ClientDatabase(); var staff = await Staff(data);
        var value = Write(kind, staff, new(2025, 1, 2), 1);
        value.TransferredToId = null; value.TransferredTo = value.IsMemo ? "Руководителю лично" : "";
        value.DeveloperId = null; value.Developer = value.IsOrder ? "Внешний разработчик" : "";
        if (value.IsTripOrder) { value.Trips = []; value.Title = ""; }
        var source = await data.Journal.Save(null, value);
        var vm = new DocumentEditorViewModel(data.Journal, source, staff, createBasedOn: true);
        await vm.RegistrationSuggestionTask;
        var form = vm.ReadForm();
        Assert.Equal(value.TransferredTo, form.TransferredTo); Assert.Null(form.TransferredToId);
        Assert.Equal(value.Developer, form.Developer); Assert.Null(form.DeveloperId);
        Assert.Equal(value.Title, form.Title); Assert.False(vm.HasBasedOnWarning);
        if (value.IsTripOrder) Assert.Empty(form.Trips);
    }

    private static async Task<List<EmployeeInfo>> Staff(ClientDatabase data)
    {
        await data.Journal.SaveEmployee(null, new("А. Активный сотрудник", true));
        await data.Journal.SaveEmployee(null, new("Б. Сотрудник источника", true));
        return await data.Journal.Employees();
    }

    private static DocumentWrite Write(string kind, IReadOnlyList<EmployeeInfo> staff, DateOnly date, long number)
    {
        var memo = kind is "payment" or "report"; var mail = kind is "incoming" or "outgoing";
        return new()
        {
            RegistrationDate = date, RegistrationNumber = number,
            IsOutgoing = kind == "outgoing", NomenclatureCode = kind == "outgoing" ? "07" : "",
            Recipient = kind == "outgoing" ? "Адресат" : "", Executor = kind == "outgoing" ? "Исполнитель" : "",
            IncomingDate = kind == "incoming" ? new(2020, 4, 5) : null,
            IncomingNumber = kind == "incoming" ? "ИСХ-123/А" : "", Sender = kind == "incoming" ? "Отправитель" : "",
            Title = kind == "payment" ? "" : "Исходная тема", Content = mail ? "Исходное содержание\nВторая строка" : "",
            IsMemo = memo, MemoType = memo ? kind : "", AuthorId = memo ? staff[1].Id : null,
            TransferredToId = memo ? staff[1].Id : null,
            PaymentRecipient = kind == "payment" ? "ООО Первое; ИП Второй" : "", AmountKopecks = kind == "payment" ? long.MaxValue : null,
            IsOrder = kind == "order", DeveloperId = kind == "order" ? staff[1].Id : null,
            Employees = mail ? [new(staff[0].Id, new(2021, 6, 7)), new(staff[1].Id, null)] : [],
            IsTripOrder = kind == "trip",
            Trips = kind == "trip"
                ? [new(staff[0].Id, From: new(2022, 2, 3), City: "Тверь", Organization: "Первая организация"),
                    new(staff[1].Id, From: new(2023, 4, 5), To: new(2023, 6, 7), City: "Москва", Organization: "Вторая организация"),
                    new(FullName: "Внешний командируемый", To: new(2024, 8, 9), City: "Тула"), new()]
                : []
        };
    }
}
