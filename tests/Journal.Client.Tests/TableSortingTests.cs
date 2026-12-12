using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Journal.Client;
using Journal.Contracts;

namespace Journal.Client.Tests;

public class TableSortingTests
{
    [Fact]
    public async Task Removing_applied_conditions_preserves_invalid_and_concurrent_drafts()
    {
        using var data = new ClientDatabase();
        var vm = new MainViewModel(data.Journal);
        await vm.Initialize();
        vm.Archive = "all"; vm.Title = "Applied"; vm.PageSize = 25; vm.Sort = "date";
        vm.DateFrom = new DateTime(2026, 1, 1); vm.DateTo = new DateTime(2026, 12, 31);
        await vm.SearchCommand.ExecuteAsync(null);
        var original = vm.AppliedFilter!;
        Assert.Single(vm.AppliedFilterSummary.Split('\n'), line => line.StartsWith("Состояние:"));
        vm.Year = "invalid"; vm.Sort = "number"; vm.PageSize = 50;
        await vm.RemoveCondition(nameof(vm.DateFrom));
        Assert.NotNull(original.DateFrom); Assert.Null(vm.AppliedFilter!.DateFrom); Assert.Null(vm.AppliedFilter.DateTo);
        Assert.Null(vm.DateFrom); Assert.Null(vm.DateTo); Assert.Equal("invalid", vm.Year);
        Assert.Equal(25, vm.AppliedFilter.PageSize); Assert.Equal("date", vm.AppliedFilter.Sort);
        Assert.Equal(50, vm.PageSize); Assert.Equal("number", vm.Sort);
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.AppliedFilter)) vm.Title = "Later"; };
        await vm.RemoveCondition(nameof(vm.Title));
        Assert.Equal("Later", vm.Title); Assert.Equal("", vm.AppliedFilter.Title);
        vm.Archive = "archived";
        await vm.RemoveCondition(nameof(vm.Archive));
        Assert.Equal("active", vm.AppliedFilter.Archive); Assert.Equal("archived", vm.Archive);
        Assert.Empty(vm.AppliedConditions); Assert.True(vm.HasPendingFilters);
        vm.Title = vm.Year = ""; vm.Sort = "date"; vm.PageSize = 25; vm.Archive = "active";
        Assert.False(vm.HasPendingFilters);
    }

    [Theory]
    [InlineData("incoming")] [InlineData("outgoing")] [InlineData("memo")] [InlineData("order")] [InlineData("trip")]
    public async Task Sorting_uses_the_applied_filters_resets_the_page_and_preserves_drafts_and_all_result_outputs(string section)
    {
        using var data = new ClientDatabase(); var journal = data.Journal;
        await journal.SaveEmployee(null, new("Автор", true)); var author = Assert.Single(await journal.Employees());
        var titles = new[] { "Target C", "Target A", "Target B", "Excluded" };
        long[] numbers = [2, 10, 20, 21];
        var saved = new List<DocumentDetail>();
        for (var i = 0; i < titles.Length; i++)
            saved.Add(await journal.Save(null, new()
            {
                Kind = Sections.From(section), NomenclatureCode = section == "outgoing" ? "01" : "",
                MemoType = section == "memo" ? "report" : "", AuthorId = section == "memo" ? author.Id : null,
                Title = titles[i], RegistrationDate = new(2492, 1, i + 1), RegistrationNumber = numbers[i],
                Trips = section == "trip" ? [new(FullName: "Командируемый", City: "Город")] : []
            }));
        var vm = new MainViewModel(journal); await vm.Initialize();
        await SelectSection(vm, section);
        vm.Title = "Target"; vm.SharedCopy = "unconfirmed"; vm.PageSize = 1;
        if (section == "trip") vm.TripCity = "Город";
        await vm.SearchCommand.ExecuteAsync(null); await vm.NextCommand.ExecuteAsync(null);
        var original = vm.AppliedFilter!;
        Assert.Equal(2, original.Page);
        vm.Year = "invalid draft"; vm.Title = "Not applied"; vm.SharedCopy = "completed"; vm.PageSize = 25;
        vm.Sort = "date"; vm.Descending = true;
        await vm.SortBy("title");
        var expected = original.Copy(); expected.Sort = "title"; expected.Descending = false; expected.Page = 1;
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(vm.AppliedFilter));
        Assert.Equal(2, original.Page); Assert.Equal("number", original.Sort); Assert.True(original.Descending);
        Assert.Equal(saved[1].Id, Assert.Single(vm.Documents).Id);
        Assert.Equal("title", vm.Sort); Assert.False(vm.Descending); Assert.True(vm.HasPendingFilters);
        Assert.Equal("invalid draft", vm.Year); Assert.Equal("Not applied", vm.Title);
        Assert.Equal("completed", vm.SharedCopy); Assert.Equal(25, vm.PageSize);
        Assert.Contains($"Порядок: {vm.Sorts["title"]} ↑ · 1 строк", vm.AppliedFilterSummary);
        Assert.Contains("Общая копия: Не подтверждена", vm.AppliedFilterSummary);
        await vm.NextCommand.ExecuteAsync(null); await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.AppliedFilter!.Page); Assert.Equal(saved[2].Id, Assert.Single(vm.Documents).Id);
        var printRows = await journal.Rows(vm.AppliedFilter);
        Assert.Equal(new[] { saved[1].Id, saved[2].Id, saved[0].Id }, printRows.Select(r => r.Id));
        Assert.All(printRows, r => Assert.Equal("Не подтверждена", r.SharedCopyStatus));
        var export = Path.Combine(Path.GetDirectoryName(journal.DatabasePath)!, "sorted.xlsx");
        await journal.Export(vm.AppliedFilter, export);
        using (var zip = ZipFile.OpenRead(export))
        using (var stream = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open())
        {
            XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            Assert.Equal(printRows.Select(r => r.Id), XDocument.Load(stream).Descendants(ns + "row").Skip(1)
                .Select(row => Guid.Parse(row.Elements(ns + "c").Last().Value)));
        }
        await vm.SortBy("title");
        Assert.True(vm.AppliedFilter.Descending); Assert.True(vm.Descending);
        Assert.Equal(1, vm.AppliedFilter.Page); Assert.Equal(saved[0].Id, Assert.Single(vm.Documents).Id);
        await vm.SortBy("number"); // Numeric registration order, not the formatted display string.
        Assert.False(vm.AppliedFilter.Descending); Assert.Equal(saved[0].Id, Assert.Single(vm.Documents).Id);
        await vm.NextCommand.ExecuteAsync(null);
        Assert.Equal(saved[1].Id, Assert.Single(vm.Documents).Id);
        var unchanged = vm.AppliedFilter;
        foreach (var unsupported in new[] { "Year", "IsArchived", "EmployeeNames", "SharedCopyStatus", "TripEmployee", "TripFrom", "TripTo", "TripCity", "TripOrganization", "unknown" })
            await vm.SortBy(unsupported);
        Assert.Same(unchanged, vm.AppliedFilter); Assert.Equal(2, vm.AppliedFilter.Page);
        await vm.Work(() => vm.SortBy("date")); // A competing request cannot change an in-flight result.
        Assert.Same(unchanged, vm.AppliedFilter);
        vm.Year = ""; vm.Title = "Target"; vm.SharedCopy = "unconfirmed"; vm.PageSize = 1;
        Assert.False(vm.HasPendingFilters);
        foreach (var sort in vm.Sorts.Keys)
        {
            await vm.SortBy(sort);
            Assert.Equal(sort, vm.AppliedFilter.Sort); Assert.Equal(sort, vm.Sort);
            Assert.False(vm.HasPendingFilters); Assert.Equal(1, vm.AppliedFilter.Page);
        }
        await vm.ResetCommand.ExecuteAsync(null);
        Assert.Equal("number", vm.AppliedFilter.Sort); Assert.True(vm.AppliedFilter.Descending); Assert.False(vm.HasPendingFilters);
        Assert.Equal(4, vm.Documents.Count);
    }

    [Fact]
    public async Task Draft_edits_during_sort_and_search_are_not_overwritten_or_marked_applied()
    {
        using var data = new ClientDatabase();
        await data.Journal.Save(null, new() { Title = "Target" });
        var vm = new MainViewModel(data.Journal); await vm.Initialize();
        void EditDraft(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(vm.AppliedFilter)) return;
            vm.Title = "Later draft"; vm.Sort = "date"; vm.Descending = true;
        }
        vm.PropertyChanged += EditDraft;
        await vm.SortBy("title");
        Assert.Equal("title", vm.AppliedFilter!.Sort); Assert.False(vm.AppliedFilter.Descending);
        Assert.Equal("date", vm.Sort); Assert.True(vm.Descending); Assert.Equal("Later draft", vm.Title);
        Assert.True(vm.HasPendingFilters); Assert.Single(vm.Documents);
        vm.PropertyChanged -= EditDraft;
        vm.Title = "Target";
        vm.PropertyChanged += EditDraft;
        await vm.SearchCommand.ExecuteAsync(null);
        Assert.Equal("Target", vm.AppliedFilter.Title); Assert.Equal("Later draft", vm.Title);
        Assert.True(vm.HasPendingFilters); Assert.Single(vm.Documents);
        vm.PropertyChanged -= EditDraft;
        vm.Title = "Target";
        Assert.False(vm.HasPendingFilters);
    }

    private static Task SelectSection(MainViewModel vm, string section) => section switch
    {
        "outgoing" => vm.OutgoingCommand.ExecuteAsync(null), "memo" => vm.MemosCommand.ExecuteAsync(null),
        "order" => vm.OrdersCommand.ExecuteAsync(null), "trip" => vm.TripOrdersCommand.ExecuteAsync(null),
        _ => Task.CompletedTask
    };
}
