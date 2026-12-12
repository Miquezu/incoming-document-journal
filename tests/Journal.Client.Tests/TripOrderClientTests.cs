using Journal.Client;
using Journal.Contracts;

namespace Journal.Client.Tests;

public sealed class TripOrderClientTests
{
    [Fact] public async Task Editor_defaults_suffix_and_optional_trip_rows_round_trip_without_mail_fields_or_PDF()
    {
        using var data = new ClientDatabase();
        await data.Journal.SaveEmployee(null, new("Командируемый", true)); var employee = Assert.Single(await data.Journal.Employees());
        var vm = new DocumentEditorViewModel(data.Journal, null, [employee], JournalKind.TripOrder);
        await vm.RegistrationSuggestionTask;
        Assert.True(vm.IsTripOrder); Assert.False(vm.IsOrder); Assert.False(vm.IsMail); Assert.False(vm.ShowTransfers);
        Assert.Equal("О командировании", vm.Title); Assert.Equal("-л", vm.RegistrationSuffix); Assert.Contains("1-л", vm.RegistrationIdentity);
        Assert.Empty(vm.Trips); Assert.Null(Rules.Validate(vm.ReadForm()));
        var pdf = new PdfSuggestions("Не применять", "Не применять", new(2026, 1, 1), "99");
        vm.ApplyPdfImport("Не добавлять.pdf", pdf); Assert.Empty(vm.Attachments); Assert.Equal(TripOrder.DefaultTitle, vm.Title);
        vm.AddTripCommand.Execute(null); var row = Assert.Single(vm.Trips);
        row.Employee = employee; row.EmployeeText = employee.FullName; row.City = "Тверь";
        vm.AddTripCommand.Execute(null); vm.Trips[1].EmployeeText = "Внешний сотрудник"; vm.Trips[1].To = new(2026, 3, 1);
        await vm.SaveCommand.ExecuteAsync(null);
        var saved = vm.Current!; Assert.Equal("1-л", saved.DisplayNumber); Assert.Equal(2, saved.Trips.Count);
        Assert.Equal(employee.Id, saved.Trips[0].EmployeeId); Assert.Empty(saved.Trips[0].FullName);
        Assert.Equal("Внешний сотрудник", saved.Trips[1].FullName); Assert.Null(saved.Trips[1].From);
        Assert.False(vm.IsDirty); Assert.Empty(saved.Employees); Assert.True(vm.CanCorrectRegistration);
        await data.Journal.SaveEmployee(employee.Id, new(employee.FullName, false)); var staff = await data.Journal.Employees();
        var reloaded = new DocumentEditorViewModel(data.Journal, saved, staff);
        Assert.False(reloaded.Trips[0].Employee!.IsActive); Assert.Empty(reloaded.Trips[1].EmployeeOptions);
        reloaded.Trips[0].EmployeeText = "Другой человек"; reloaded.Title = "Иное название";
        await reloaded.SaveCommand.ExecuteAsync(null);
        Assert.Null(reloaded.Trips[0].Employee); Assert.Null(reloaded.Current!.Trips[0].EmployeeId);
        reloaded.RemoveTripCommand.Execute(reloaded.Trips[1]); reloaded.RemoveTripCommand.Execute(reloaded.Trips[0]);
        await reloaded.SaveCommand.ExecuteAsync(null);
        Assert.Empty(reloaded.Current!.Trips);
        await data.Journal.Archive(saved.Id, reloaded.Current.Version, true);
        var archived = new DocumentEditorViewModel(data.Journal, await data.Journal.GetDocument(saved.Id), staff);
        Assert.False(archived.CanEdit); Assert.False(archived.AddTripCommand.CanExecute(null)); Assert.False(archived.CanSave);
    }

    [Fact] public async Task Form_rejects_duplicate_people_and_reversed_dates_but_accepts_unknown_bounds_and_blank_rows()
    {
        using var data = new ClientDatabase();
        var vm = new DocumentEditorViewModel(data.Journal, null, [], JournalKind.TripOrder);
        await vm.RegistrationSuggestionTask; vm.AddTripCommand.Execute(null);
        var row = Assert.Single(vm.Trips); row.From = new(2026, 2, 2); row.To = new(2026, 2, 1);
        Assert.Throws<ArgumentException>(() => vm.ReadForm());
        row.To = null; Assert.Null(Rules.Validate(vm.ReadForm())); row.From = null;
        vm.AddTripCommand.Execute(null); Assert.Equal(2, vm.ReadForm().Trips.Count);
        vm.Trips[0].EmployeeText = " Иванов   Иван "; vm.Trips[1].EmployeeText = "иванов Иван";
        Assert.Throws<ArgumentException>(() => vm.ReadForm());
        Assert.Equal(2, vm.Trips.Count); Assert.True(vm.IsDirty);
        vm.RemoveTripCommand.Execute(vm.Trips[1]); Assert.Single(vm.ReadForm().Trips);
    }

    [Fact] public async Task Filters_applied_draft_sections_and_print_use_trip_rows_not_fields_of_other_journals()
    {
        using var data = new ClientDatabase();
        await data.Journal.Save(null, new() { Kind = JournalKind.Order, Title = "Обычный приказ" });
        var d = await data.Journal.Save(null, new() { Kind = JournalKind.TripOrder, Title = TripOrder.DefaultTitle,
            Trips = [new(FullName: "Ёлкин", From: new(2026, 1, 1), To: new(2026, 2, 1), City: "Тверь", Organization: "ООО"), new(FullName: "Другой", City: "Москва")] });
        var vm = new MainViewModel(data.Journal); await vm.Initialize(); vm.Developer = "Не переносить";
        await vm.TripOrdersCommand.ExecuteAsync(null);
        Assert.True(vm.IsTripOrder); Assert.True(vm.AppliedFilter!.IsTripOrder); Assert.False(vm.IsMail); Assert.Empty(vm.Developer);
        Assert.Equal(2, vm.Documents.Count); Assert.Equal(TripOrder.Folder, vm.SectionName);
        vm.TripEmployee = "ёлкин"; vm.TripFrom = new(2026, 2, 1); vm.TripTo = new(2026, 2, 1); vm.TripCity = "ТВЕРЬ"; vm.TripOrganization = "ооо";
        await vm.SearchCommand.ExecuteAsync(null);
        var row = Assert.Single(vm.Documents); Assert.Equal(d.Id, row.Id);
        foreach (var text in new[] { "Командируемый: ёлкин", "Пересечение поездки", "Город: ТВЕРЬ", "Организация: ооо" }) Assert.Contains(text, vm.AppliedFilterSummary);
        Assert.Equal(new[] { "1-л / " + d.Year, d.RegistrationDate.ToString("dd.MM.yyyy"), d.Title, "Ёлкин", "01.01.2026", "01.02.2026", "Тверь", "ООО", "Нет" },
            MainWindow.PrintValues(row));
        var applied = vm.AppliedFilter; vm.TripCity = "Москва"; await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Same(applied, vm.AppliedFilter); Assert.True(vm.HasPendingFilters); Assert.Single(vm.Documents);
        await vm.ResetCommand.ExecuteAsync(null); Assert.Equal(2, vm.Documents.Count); Assert.Empty(vm.TripEmployee); Assert.Null(vm.TripFrom);
        vm.SelectedDocument = vm.Documents[0]; await vm.OrdersCommand.ExecuteAsync(null);
        Assert.False(vm.IsTripOrder); Assert.Null(vm.SelectedDocument); Assert.Single(vm.Documents); Assert.Empty(vm.TripOrganization);
        await vm.TripOrdersCommand.ExecuteAsync(null); Assert.Equal(2, vm.Documents.Count); Assert.False(vm.HasPendingFilters);
    }
}
