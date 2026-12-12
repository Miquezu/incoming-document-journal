using Journal.Client;
using Journal.Contracts;

namespace Journal.Client.Tests;

public class OrderClientTests
{
    [Fact] public async Task Editor_keeps_optional_fields_and_employee_or_free_text_without_transfers_or_PDF_import()
    {
        using var data = new ClientDatabase();
        var empty = new DocumentEditorViewModel(data.Journal, null, [], JournalKind.Order);
        await empty.RegistrationSuggestionTask;
        var value = empty.ReadForm(); Assert.Null(Rules.Validate(value));
        Assert.True(value.IsOrder); Assert.Null(value.DeveloperId); Assert.Empty(value.Developer!); Assert.Empty(value.Title!);
        Assert.False(empty.IsIncoming); Assert.False(empty.IsOutgoing); Assert.False(empty.IsMemo); Assert.False(empty.IsMail);
        Assert.False(empty.ShowTransfers); Assert.True(empty.ShowTitle);
        var suggestions = new PdfSuggestions("Не применять", "Не применять", new(2026, 1, 1), "99");
        empty.ApplyPdfImport("Не добавлять.pdf", suggestions); empty.ApplyPdfSuggestions(suggestions);
        Assert.Empty(empty.Attachments); Assert.Empty(empty.Title); Assert.Empty(empty.Sender); Assert.Null(empty.IncomingDate);
        await data.Journal.SaveEmployee(null, new("Разработчик", true));
        var developer = Assert.Single(await data.Journal.Employees());
        var vm = new DocumentEditorViewModel(data.Journal, null, [developer], JournalKind.Order)
            { DeveloperEmployee = developer, DeveloperText = developer.FullName, Title = "О назначении", RegistrationDate = new(2026, 1, 1) };
        await vm.SaveCommand.ExecuteAsync(null);
        var d = vm.Current!; Assert.True(d.IsOrder); Assert.Equal(developer.Id, d.DeveloperId); Assert.Empty(d.Developer);
        await data.Journal.SaveEmployee(developer.Id, new(developer.FullName, false));
        var staff = await data.Journal.Employees();
        var reloaded = new DocumentEditorViewModel(data.Journal, d, staff);
        Assert.False(reloaded.DeveloperEmployee!.IsActive); Assert.Equal(developer.FullName, reloaded.DeveloperText);
        Assert.Empty(new DocumentEditorViewModel(data.Journal, null, staff, JournalKind.Order).DeveloperOptions);
        reloaded.DeveloperText = "Внешний разработчик"; await reloaded.SaveCommand.ExecuteAsync(null);
        d = reloaded.Current!; Assert.Null(d.DeveloperId); Assert.Equal("Внешний разработчик", d.Developer);
        reloaded.DeveloperText = ""; reloaded.Title = ""; await reloaded.SaveCommand.ExecuteAsync(null);
        Assert.Empty(reloaded.Current!.Developer); Assert.Empty(reloaded.Current.Title); Assert.Empty(reloaded.Current.Employees);
    }

    [Fact] public async Task Order_search_and_section_changes_use_only_applied_order_filters_and_print_fields()
    {
        using var data = new ClientDatabase();
        await data.Journal.Save(null, new() { Title = "Входящее" });
        var order = await data.Journal.Save(null, new() { Kind = JournalKind.Order, Title = "Тема приказа", Developer = "Семёнов" });
        var vm = new MainViewModel(data.Journal); await vm.Initialize();
        vm.Sender = "Не переносить"; vm.SelectedDocument = vm.Documents[0]; await vm.OrdersCommand.ExecuteAsync(null);
        Assert.True(vm.IsOrder); Assert.True(vm.AppliedFilter!.IsOrder); Assert.False(vm.IsIncoming); Assert.False(vm.IsMail);
        Assert.Equal(order.Id, Assert.Single(vm.Documents).Id); Assert.Empty(vm.Sender); Assert.Null(vm.SelectedDocument);
        vm.Developer = "СЕМЁНОВ"; vm.Title = "приказа"; vm.Sort = "developer"; await vm.SearchCommand.ExecuteAsync(null);
        Assert.Equal(order.Id, Assert.Single(vm.Documents).Id); Assert.Contains("Разработчик: СЕМЁНОВ", vm.AppliedFilterSummary);
        Assert.Contains("Тема приказа: приказа", vm.AppliedFilterSummary);
        Assert.Equal(new[] { "1 / " + order.Year, order.RegistrationDate.ToString("dd.MM.yyyy"), order.Title, order.Developer, "Нет" },
            MainWindow.PrintValues(Assert.Single(await data.Journal.Rows(vm.AppliedFilter))));
        var applied = vm.AppliedFilter; vm.Developer = "Другой"; await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Same(applied, vm.AppliedFilter); Assert.True(vm.HasPendingFilters); Assert.Single(vm.Documents);
        await vm.MemosCommand.ExecuteAsync(null); Assert.False(vm.IsOrder); Assert.Empty(vm.Developer); Assert.Empty(vm.Documents);
        await vm.OrdersCommand.ExecuteAsync(null); Assert.Empty(vm.Developer); Assert.Equal(order.Id, Assert.Single(vm.Documents).Id);
        await vm.OutgoingCommand.ExecuteAsync(null); Assert.False(vm.IsOrder); Assert.False(vm.AppliedFilter!.IsOrder);
        await vm.IncomingCommand.ExecuteAsync(null); Assert.Single(vm.Documents); Assert.False(vm.Documents[0].IsOrder);
    }
}
