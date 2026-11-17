using System.IO;
using Journal.Client;
using Journal.Contracts;

namespace Journal.Client.Tests;

public sealed class RegistrationNumberClientTests
{
    private static DocumentEditorViewModel Editor(ClientDatabase data, string kind, IEnumerable<EmployeeInfo> staff) =>
        new(data.Journal, null, staff, outgoing: kind == "outgoing", memo: kind is "payment" or "report", order: kind == "order", tripOrder: kind == "trip");

    private static void Complete(DocumentEditorViewModel vm, EmployeeInfo author, string kind)
    {
        if (kind is not ("payment" or "report")) return;
        vm.Author = author; vm.MemoType = kind;
        if (kind == "payment") { vm.PaymentRecipient = "ООО Тест"; vm.AmountText = "1,23"; }
        else vm.Title = "Докладная";
    }

    private static async Task<EmployeeInfo> Author(ClientDatabase data)
    {
        await data.Journal.SaveEmployee(null, new("Синтетический автор", true));
        return Assert.Single(await data.Journal.Employees());
    }

    [Theory]
    [InlineData("incoming")][InlineData("outgoing")][InlineData("payment")][InlineData("report")][InlineData("order")]
    [InlineData("trip")]
    public async Task Proposed_number_can_be_skipped_and_filled_later_and_saved_identity_is_locked(string kind)
    {
        using var data = new ClientDatabase(); var author = await Author(data);
        var seed = Editor(data, kind, [author]); Complete(seed, author, kind);
        seed.RegistrationDate = new(2300, 1, 1); seed.RegistrationNumberText = "9";
        await seed.SaveCommand.ExecuteAsync(null);
        var vm = Editor(data, kind, [author]); Complete(vm, author, kind);
        vm.RegistrationDate = new(2300, 1, 1); await vm.RegistrationSuggestionTask;
        Assert.Equal("10", vm.RegistrationNumberText); Assert.Contains("2300", vm.RegistrationNumberLabel);
        Assert.Contains("не бронь", vm.RegistrationNumberHelp);
        vm.RegistrationNumberText = "11";
        if (vm.IsOutgoing) vm.NomenclatureCode = "07";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(11, vm.Current!.Number); Assert.Equal("11", vm.RegistrationNumberText);
        Assert.False(vm.CanEditRegistrationDate); Assert.False(vm.IsNew); Assert.False(vm.SuggestRegistrationNumberCommand.CanExecute(null));
        Assert.Contains(vm.Current.DisplayNumber, vm.RegistrationIdentity); Assert.True(vm.CanCorrectRegistration);
        var gap = Editor(data, kind, [author]); Complete(gap, author, kind);
        gap.RegistrationDate = new(2300, 1, 1); await gap.RegistrationSuggestionTask;
        Assert.Equal("12", gap.RegistrationNumberText);
        gap.RegistrationNumberText = "10";
        await gap.SaveCommand.ExecuteAsync(null); Assert.Equal(10, gap.Current!.Number);
        Assert.Equal(12, await data.Journal.NextRegistrationNumber(2300, vm.IsOutgoing, vm.IsMemo, vm.IsOrder, vm.IsTripOrder));
    }

    [Theory]
    [InlineData("incoming")][InlineData("outgoing")][InlineData("payment")][InlineData("report")][InlineData("order")]
    [InlineData("trip")]
    public async Task Year_follows_date_automatic_proposal_updates_but_manual_input_survives_inflight_lookups_and_explicit_refresh_is_required_to_replace_it(string kind)
    {
        using var data = new ClientDatabase();
        var vm = Editor(data, kind, []);
        await vm.RegistrationSuggestionTask;
        Assert.False(vm.IsDirty); Assert.Equal("1", vm.RegistrationNumberText);
        vm.RegistrationDate = new(2300, 1, 1); var oldYear = vm.RegistrationSuggestionTask;
        vm.RegistrationDate = new(2301, 1, 1); var newYear = vm.RegistrationSuggestionTask;
        vm.RegistrationNumberText = "37";
        await Task.WhenAll(oldYear, newYear);
        Assert.Equal("37", vm.RegistrationNumberText);
        Assert.Contains("2301", vm.RegistrationNumberLabel); Assert.Contains("Ручной номер не заменён", vm.RegistrationNumberHelp);
        Assert.Contains("2301", vm.RegistrationNumberHelp);
        vm.RegistrationDate = new(2301, 2, 2); await vm.RegistrationSuggestionTask;
        Assert.Equal("37", vm.RegistrationNumberText);
        if (vm.IsOutgoing)
        {
            vm.NomenclatureCode = "07";
            Assert.Equal("37", vm.RegistrationNumberText);
        }
        await vm.SuggestRegistrationNumberCommand.ExecuteAsync(null);
        Assert.Equal("1", vm.RegistrationNumberText); Assert.DoesNotContain("Ручной номер", vm.RegistrationNumberHelp);
        vm.RegistrationDate = null; await vm.RegistrationSuggestionTask;
        Assert.Empty(vm.RegistrationNumberText);
        vm.RegistrationNumberText = "5";
        vm.RegistrationDate = new(2302, 1, 1); await vm.RegistrationSuggestionTask;
        Assert.Equal("5", vm.RegistrationNumberText); Assert.Contains("2302", vm.RegistrationNumberLabel);
    }

    [Theory]
    [InlineData("incoming")][InlineData("outgoing")][InlineData("payment")][InlineData("report")][InlineData("order")]
    [InlineData("trip")]
    public async Task Stale_proposal_conflict_keeps_exact_number_fields_and_staged_files_until_explicit_refresh(string kind)
    {
        using var data = new ClientDatabase(); var author = await Author(data);
        var first = Editor(data, kind, [author]); Complete(first, author, kind);
        var second = Editor(data, kind, [author]); Complete(second, author, kind);
        first.RegistrationDate = second.RegistrationDate = new(2300, 1, 1);
        await Task.WhenAll(first.RegistrationSuggestionTask, second.RegistrationSuggestionTask);
        Assert.Equal("1", first.RegistrationNumberText); Assert.Equal("1", second.RegistrationNumberText);
        var path = Path.Combine(Path.GetDirectoryName(data.Configuration["Storage:Root"])!, "Сохранить после конфликта.txt");
        await File.WriteAllTextAsync(path, "Синтетическое вложение"); second.StageFile(path);
        await first.SaveCommand.ExecuteAsync(null);
        await second.SaveCommand.ExecuteAsync(null);
        Assert.Null(second.Current); Assert.True(second.IsDirty); Assert.True(second.CanSave); Assert.False(second.IsBusy);
        Assert.Equal("1", second.RegistrationNumberText); Assert.Single(second.Attachments);
        Assert.Contains("зарезервирован", second.RegistrationNumberError); Assert.Contains("не сохранена", second.State);
        Assert.Equal(1, (await data.Journal.Search(new() { IsOutgoing = second.IsOutgoing, IsMemo = second.IsMemo, IsOrder = second.IsOrder, IsTripOrder = second.IsTripOrder, Year = 2300 })).Total);
        await second.SuggestRegistrationNumberCommand.ExecuteAsync(null);
        Assert.Equal("2", second.RegistrationNumberText); Assert.Null(second.RegistrationNumberError);
        await second.SaveCommand.ExecuteAsync(null);
        Assert.Equal(2, second.Current!.Number); Assert.False(second.IsDirty); Assert.Single(second.Current.Attachments);
        Assert.Equal(second.IsTripOrder ? "2-л" : second.IsOutgoing ? "01-2" : "2", second.Current.FolderName);
        Assert.Equal("Синтетическое вложение", await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("incoming")][InlineData("outgoing")][InlineData("payment")][InlineData("report")][InlineData("order")]
    [InlineData("trip")]
    public async Task Form_rejects_empty_fractional_signed_overflow_and_code_prefixed_numbers_without_auto_fallback(string kind)
    {
        using var data = new ClientDatabase(); var author = await Author(data);
        var vm = Editor(data, kind, [author]); Complete(vm, author, kind);
        await vm.RegistrationSuggestionTask;
        foreach (var text in new[] { "", "0", "-1", "+1", "1.5", "1,5", "1e2", "01/1", "1-л", " 1", "9223372036854775808", "99999999999999999999", "00000000000000000001" })
        {
            vm.RegistrationNumberText = text;
            Assert.Throws<ArgumentException>(() => vm.ReadForm());
            Assert.Equal(text, vm.RegistrationNumberText);
        }
        vm.RegistrationNumberText = long.MaxValue.ToString();
        Assert.Equal(long.MaxValue, vm.ReadForm().RegistrationNumber);
        vm.RegistrationDate = null; Assert.Throws<ArgumentException>(() => vm.ReadForm());
        Assert.Null(vm.Current);
    }

    [Theory]
    [InlineData("incoming")][InlineData("outgoing")][InlineData("payment")][InlineData("report")][InlineData("order")]
    [InlineData("trip")]
    public async Task Exhausted_suggestion_is_visible_but_does_not_overwrite_or_block_a_manual_unused_gap(string kind)
    {
        using var data = new ClientDatabase(); var author = await Author(data);
        var max = Editor(data, kind, [author]); Complete(max, author, kind);
        max.RegistrationDate = new(2300, 1, 1); max.RegistrationNumberText = long.MaxValue.ToString();
        await max.SaveCommand.ExecuteAsync(null);
        var vm = Editor(data, kind, [author]); Complete(vm, author, kind);
        vm.RegistrationNumberText = "10"; vm.RegistrationDate = new(2300, 1, 1);
        await vm.RegistrationSuggestionTask;
        Assert.Equal("10", vm.RegistrationNumberText); Assert.Contains("исчерпаны", vm.RegistrationNumberHelp);
        await vm.SaveCommand.ExecuteAsync(null); Assert.Equal(10, vm.Current!.Number);
    }
}
