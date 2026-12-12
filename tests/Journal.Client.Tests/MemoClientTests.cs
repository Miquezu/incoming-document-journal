using System.IO;
using Journal.Client;
using Journal.Contracts;

namespace Journal.Client.Tests;

public class MemoClientTests
{
    [Fact] public async Task Editor_saves_exact_money_author_employee_or_text_transfer_and_optional_staged_files()
    {
        using var data = new ClientDatabase();
        await data.Journal.SaveEmployee(null, new("Автор", true)); await data.Journal.SaveEmployee(null, new("Получатель", true));
        var staff = await data.Journal.Employees(); var author = staff.Single(e => e.FullName == "Автор"); var recipient = staff.Single(e => e.FullName == "Получатель");
        var vm = new DocumentEditorViewModel(data.Journal, null, staff, JournalKind.Memo)
        {
            Author = author, PaymentRecipient = "ООО Первое; ООО Второе", AmountText = "92233720368547758,07",
            TransferredToEmployee = recipient, TransferredToText = recipient.FullName, RegistrationDate = new(2026, 11, 13)
        };
        Assert.True(vm.IsPayment); Assert.False(vm.IsIncoming); Assert.False(vm.IsOutgoing);
        var path = Path.Combine(Path.GetDirectoryName(data.Configuration["Storage:Root"])!, "Синтетическая записка.txt");
        await File.WriteAllTextAsync(path, "Только синтетические тестовые данные"); vm.StageFile(path);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.NotNull(vm.Current); Assert.False(vm.IsDirty); Assert.True(File.Exists(path));
        var d = await data.Journal.GetDocument(vm.Current.Id);
        Assert.True(d.IsMemo); Assert.Equal(long.MaxValue, d.AmountKopecks); Assert.Equal(author.Id, d.AuthorId);
        Assert.Equal(recipient.Id, d.TransferredToId); Assert.Empty(d.TransferredTo); Assert.Empty(d.Employees); Assert.Single(d.Attachments);
        await data.Journal.SaveEmployee(author.Id, new(author.FullName, false)); await data.Journal.SaveEmployee(recipient.Id, new(recipient.FullName, false));
        staff = await data.Journal.Employees();
        var reloaded = new DocumentEditorViewModel(data.Journal, d, staff);
        Assert.False(reloaded.Author!.IsActive); Assert.False(reloaded.TransferredToEmployee!.IsActive);
        Assert.Equal(recipient.FullName, reloaded.TransferredToText); Assert.Equal("92233720368547758,07", reloaded.AmountText);
        reloaded.TransferredToText = "Руководитель / лично"; await reloaded.SaveCommand.ExecuteAsync(null);
        d = await data.Journal.GetDocument(d.Id); Assert.Null(d.TransferredToId); Assert.Equal("Руководитель / лично", d.TransferredTo);
        reloaded.MemoType = "report"; reloaded.Title = "Результаты проверки"; await reloaded.SaveCommand.ExecuteAsync(null);
        d = await data.Journal.GetDocument(d.Id); Assert.Equal("report", d.MemoType); Assert.Null(d.AmountKopecks); Assert.Empty(d.PaymentRecipient);
        Assert.Equal("Результаты проверки", d.Title); Assert.True(reloaded.ShowTitle); Assert.False(reloaded.IsPayment);
        Assert.Empty(reloaded.AmountText); Assert.Empty(reloaded.PaymentRecipient);
        reloaded.MemoType = "payment";
        Assert.Empty(reloaded.AmountText); Assert.Empty(reloaded.PaymentRecipient);
        reloaded.PaymentRecipient = "Новый получатель"; reloaded.AmountText = "0,01"; await reloaded.SaveCommand.ExecuteAsync(null);
        Assert.Empty(reloaded.Title); Assert.Empty(reloaded.Current!.Title); Assert.Equal(1, reloaded.Current.AmountKopecks);
        Assert.Empty(new DocumentEditorViewModel(data.Journal, null, staff, JournalKind.Memo).AuthorOptions);
        Assert.Empty((await data.Journal.Search(new())).Items);
    }

    [Fact] public async Task Memo_search_switches_reset_all_foreign_filters_selection_and_export_scope()
    {
        using var data = new ClientDatabase(); await data.Journal.SaveEmployee(null, new("Сотрудник", true));
        var author = Assert.Single(await data.Journal.Employees());
        var incoming = await data.Journal.Save(null, new() { Title = "Входящий" });
        var memo = await data.Journal.Save(null, new() { Kind = JournalKind.Memo, MemoType = "report", AuthorId = author.Id, Title = "Докладная" });
        var vm = new MainViewModel(data.Journal); await vm.Initialize();
        vm.SelectedDocument = vm.Documents[0]; vm.IncomingNumber = "Не применять"; vm.TransferFrom = DateTime.Today;
        await vm.MemosCommand.ExecuteAsync(null);
        Assert.True(vm.IsMemo); Assert.True(vm.AppliedFilter!.IsMemo); Assert.False(vm.IsIncoming); Assert.False(vm.IsOutgoing);
        Assert.Equal(memo.Id, Assert.Single(vm.Documents).Id); Assert.Null(vm.SelectedDocument); Assert.Null(vm.TransferFrom);
        Assert.Empty(vm.IncomingNumber); Assert.False(vm.HasPendingFilters);
        vm.Author = vm.EmployeeOptions.Single(e => e.Id == author.Id); vm.MemoType = "report"; vm.Title = "докладная";
        await vm.SearchCommand.ExecuteAsync(null);
        Assert.Equal(memo.Id, Assert.Single(vm.Documents).Id); Assert.Contains("Автор: Сотрудник", vm.AppliedFilterSummary);
        Assert.Contains("Тип: Докладная", vm.AppliedFilterSummary);
        await vm.OutgoingCommand.ExecuteAsync(null);
        Assert.False(vm.IsMemo); Assert.True(vm.IsOutgoing); Assert.Empty(vm.Documents); Assert.Empty(vm.MemoType);
        Assert.Equal(Guid.Empty, vm.Author!.Id); Assert.False(vm.AppliedFilter!.IsMemo);
        await vm.IncomingCommand.ExecuteAsync(null); Assert.Equal(incoming.Id, Assert.Single(vm.Documents).Id);
    }

    [Fact] public void Print_values_include_memo_type_author_transfer_payment_and_exact_rubles_without_legacy_dates()
    {
        var payment = new DocumentRow(Guid.NewGuid(), 1, 2026, new(2026, 1, 1), null, "", "", "", "", "", false, 1)
        {
            Kind = JournalKind.Memo, MemoType = "payment", Author = "Автор", TransferredTo = "Руководителю", PaymentRecipient = "ООО А; ИП Б", AmountKopecks = long.MaxValue
        };
        var text = string.Join("|", MainWindow.PrintValues(payment));
        foreach (var value in new[] { "Служебная на оплату", "Автор", "Руководителю", "ООО А; ИП Б", "92233720368547758,07 руб." }) Assert.Contains(value, text);
        var report = payment with { MemoType = "report", PaymentRecipient = "", AmountKopecks = null, Title = "Тема докладной" };
        text = string.Join("|", MainWindow.PrintValues(report)); Assert.Contains("Тема докладной", text); Assert.DoesNotContain(" руб.", text);
    }
}
