using System.IO;
using System.Text.Json;
using Journal.Client;
using Journal.Contracts;

namespace Journal.Client.Tests;

public sealed class SavedFilterTests
{
    [Fact]
    public async Task Saved_conditions_survive_reopening_and_do_not_apply_until_search()
    {
        using var data = new ClientDatabase();
        var journal = data.Journal;
        await journal.SaveEmployee(null, new("Исполнитель", true));
        var employee = Assert.Single(await journal.Employees());
        var date = new DateOnly(2025, 10, 5);
        var wanted = await journal.Save(null, new()
        {
            RegistrationDate = date, Title = "Смета", Sender = "Подрядчик",
            Employees = [new(employee.Id, date)]
        });
        await journal.Save(null, new() { RegistrationDate = date, Title = "Другой документ" });
        var directory = Path.Combine(Path.GetDirectoryName(journal.DatabasePath)!, "saved-filters");
        var model = new MainViewModel(journal);
        await model.Initialize();
        model.Text = "смета"; model.Year = "2025"; model.Sender = "Подрядчик";
        model.DateFrom = date.ToDateTime(TimeOnly.MinValue); model.Employee = model.EmployeeOptions.Single(e => e.Id == employee.Id);
        model.TransferTo = model.DateFrom; model.SharedCopy = "unconfirmed"; model.Sort = "sender";
        model.Descending = false; model.PageSize = 25;
        var written = new SavedFilters(directory).Save("  По сотруднику  ", model.BuildFilter());

        var reopened = new MainViewModel(journal);
        await reopened.Initialize();
        var applied = reopened.AppliedFilter;
        var loaded = Assert.Single(new SavedFilters(directory).Read());
        Assert.Equal("По сотруднику", loaded.Name);
        reopened.LoadFilterDraft(loaded.Filter);
        Assert.Equal(JsonSerializer.Serialize(written.Filter), JsonSerializer.Serialize(reopened.BuildFilter()));
        Assert.Same(applied, reopened.AppliedFilter);
        Assert.Equal(2, reopened.Documents.Count);
        Assert.True(reopened.HasPendingFilters);
        await reopened.SearchCommand.ExecuteAsync(null);
        Assert.Equal(wanted.Id, Assert.Single(reopened.Documents).Id);
        Assert.False(reopened.HasPendingFilters);

        await reopened.OutgoingCommand.ExecuteAsync(null);
        Assert.Throws<ArgumentException>(() => reopened.LoadFilterDraft(loaded.Filter));
        Assert.Empty(reopened.Text);
    }

    [Fact]
    public void Duplicate_names_do_not_replace_saved_conditions_and_delete_is_explicit()
    {
        using var data = new ClientDatabase();
        var directory = Path.Combine(Path.GetDirectoryName(data.Journal.DatabasePath)!, "saved-filters");
        var store = new SavedFilters(directory);
        Assert.Empty(store.Read());
        var original = new DocumentFilter { Text = "Первый", Page = 3 };
        var one = store.Save("Сметы", original);
        store.Save("Договоры", new());
        File.WriteAllText(Path.Combine(directory, "broken.json"), "{");
        Assert.Throws<IOException>(() => store.Save("СМЕТЫ", new() { Text = "Подмена" }));
        Assert.Throws<ArgumentException>(() => store.Save(" ", new()));
        Assert.Throws<ArgumentException>(() => store.Save("Ошибочный", new() { Year = 0 }));
        var loaded = Assert.Single(new SavedFilters(directory).Read(), f => f.Name == "Сметы");
        Assert.Equal("Первый", loaded.Filter.Text);
        Assert.Equal(1, loaded.Filter.Page);
        Assert.Equal(3, original.Page);
        Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));
        store.Delete(one);
        Assert.Equal("Договоры", Assert.Single(store.Read()).Name);

        var replacement = new SavedFilters(directory).Save("СМЕТЫ", new() { Text = "Новый набор" });
        store.Delete(loaded); // A stale selection in another instance must not remove the replacement.
        Assert.Equal("Новый набор", Assert.Single(store.Read(), f => f.Id == replacement.Id).Filter.Text);
    }

    [Fact]
    public void Database_keys_do_not_merge_case_distinct_paths()
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath("Journal.db"))!;
        Assert.NotEqual(SavedFilters.DatabaseKey(Path.Combine(directory, "Journal.db")),
            SavedFilters.DatabaseKey(Path.Combine(directory, "journal.db")));
    }
}
