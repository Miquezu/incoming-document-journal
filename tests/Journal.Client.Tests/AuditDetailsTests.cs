using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using Journal.Client;
using Journal.Contracts;

namespace Journal.Client.Tests;

public class AuditDetailsTests
{
    [Theory]
    [InlineData("incoming")] [InlineData("outgoing")] [InlineData("payment")]
    [InlineData("report")] [InlineData("order")] [InlineData("trip")]
    public void Document_snapshots_compare_only_recorded_changes_and_format_fields_and_nested_lists(string kind)
    {
        var employee = Guid.NewGuid(); var file = Guid.NewGuid();
        var before = new DocumentDetail
        {
            Id = Guid.NewGuid(), Number = 7, Year = 2026, RegistrationDate = new(2026, 11, 1), Title = "Было",
            IsOutgoing = kind == "outgoing", IsMemo = kind is "payment" or "report", MemoType = kind is "payment" or "report" ? kind : "",
            IsOrder = kind == "order", IsTripOrder = kind == "trip", AmountKopecks = kind == "payment" ? 100 : null,
            Employees = [new(employee, new(2026, 11, 2))], Trips = [new(employee, "Историческое ФИО", new(2026, 11, 3), new(2026, 11, 4), "Тверь", "Архивное название")],
            Attachments = [new(file, "old.txt", 100, new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero))],
            SharedCopy = new("old", true, 1, 1, null, null)
        };
        var after = JsonSerializer.Deserialize<DocumentDetail>(JsonSerializer.Serialize(before))!;
        after.Title = "Стало"; after.IsArchived = true; after.RegistrationDate = new(2026, 11, 5);
        after.Employees = []; after.Trips[0] = after.Trips[0] with { City = "Москва" };
        after.Attachments = []; after.SharedCopy = after.SharedCopy! with { Folder = "new" };
        if (kind == "payment") after.AmountKopecks = 12345;
        var json = JsonSerializer.Serialize(new { Before = before, After = after });
        var details = AuditDetails.Parse(json);
        Assert.Equal(new("Название / тема", "«Было»", "«Стало»"), Field(details, "Название / тема"));
        Assert.Equal(new("Архив", "Нет", "Да"), Field(details, "Архив"));
        Assert.Equal(new("Дата регистрации", "01.11.2026", "05.11.2026"), Field(details, "Дата регистрации"));
        Assert.Equal(new("Общая копия / Папка", "«old»", "«new»"), Field(details, "Общая копия / Папка"));
        Assert.DoesNotContain(details.Changes, c => c.Field is "ID" or "Версия" or "Год" or "Общая копия / Всего файлов");
        var assignments = Field(details, "Передача сотрудникам");
        Assert.Contains(employee.ToString(), assignments.Before); Assert.Contains("02.11.2026", assignments.Before);
        Assert.Equal("[] (пустой список)", assignments.After);
        var trips = Field(details, "Командировки");
        Assert.Contains("Историческое ФИО", trips.Before); Assert.Contains("Архивное название", trips.After);
        Assert.Contains("Тверь", trips.Before); Assert.Contains("Москва", trips.After);
        Assert.Contains("03.11.2026", trips.After);
        var attachments = Field(details, "Вложения");
        Assert.Contains("old.txt", attachments.Before); Assert.Contains("100 байт", attachments.Before);
        Assert.Equal("[] (пустой список)", attachments.After);
        if (kind == "payment") Assert.Equal(new("Сумма", "1,00 руб.", "123,45 руб."), Field(details, "Сумма"));
        Assert.Equal(json, JsonSerializer.Serialize(new { Before = before, After = after }));
    }

    [Theory]
    [InlineData("""{"Before":null,"After":{"Title":"Новый","IsArchived":false}}""", "Нет данных", "«Новый»")]
    [InlineData("""{"Before":{"Title":"Удалён","IsArchived":true}}""", "«Удалён»", "Нет данных")]
    [InlineData("""{"After":{"Title":"Старый формат"}}""", "Нет данных", "«Старый формат»")]
    public void Creation_deletion_and_legacy_missing_snapshots_do_not_invent_values(string json, string before, string after)
    {
        var details = AuditDetails.Parse(json);
        Assert.Equal(new("Название / тема", before, after), Field(details, "Название / тема"));
        Assert.Contains("это не означает удаление значения", details.Description);
    }

    [Fact]
    public void Missing_null_empty_and_removed_fields_remain_distinct_and_unknown_fields_survive()
    {
        var details = AuditDetails.Parse("""
            {"Before":{"A":null,"B":"","C":[],"D":{},"Unknown":{"Old":7},"Type":1},
             "After":{"A":"","B":null,"C":null,"D":[],"Unknown":{"New":true},"Type":{"v":"text"}}}
            """);
        Assert.Equal(new("A", "Не задано (null)", "«» (пустая строка)"), Field(details, "A"));
        Assert.Equal(new("B", "«» (пустая строка)", "Не задано (null)"), Field(details, "B"));
        Assert.Equal(new("C", "[] (пустой список)", "Не задано (null)"), Field(details, "C"));
        Assert.Equal(new("D", "{} (пустой объект)", "[] (пустой список)"), Field(details, "D"));
        Assert.Equal(new("Unknown / Old", "7", "Нет данных"), Field(details, "Unknown / Old"));
        Assert.Equal(new("Unknown / New", "Нет данных", "Да"), Field(details, "Unknown / New"));
        Assert.Contains("v: «text»", Field(details, "Type").After);
    }

    [Fact]
    public void Scalar_roots_employee_snapshots_and_event_metadata_are_supported()
    {
        var root = AuditDetails.Parse("""{"Before":"old path","After":"new path"}""");
        Assert.Equal(new("Значение", "«old path»", "«new path»"), Assert.Single(root.Changes));
        var staff = AuditDetails.Parse("""{"Before":{"FullName":"Старое ФИО","IsActive":true},"After":{"FullName":"Новое ФИО","IsActive":false}}""");
        Assert.Equal(new("ФИО", "«Старое ФИО»", "«Новое ФИО»"), Field(staff, "ФИО"));
        Assert.Equal(new("Активен", "Да", "Нет"), Field(staff, "Активен"));
        var correction = AuditDetails.Parse("""{"Before":{"Number":1},"After":{"Number":2},"Reason":"Опечатка","KeepExistingFolder":true}""");
        Assert.Equal(new("Регистрационный номер", "1", "2"), Assert.Single(correction.Changes));
        Assert.Contains("Причина: «Опечатка»", correction.Description);
        Assert.Contains("Сохранить прежнюю папку: Да", correction.Description);
        var upload = AuditDetails.Parse("""{"Before":{"Attachments":[]},"After":{"Attachments":[{"FileName":"test.txt","Size":12}]},"FileId":"file-id","FileName":"test.txt","Size":12}""");
        Assert.Contains("test.txt", Assert.Single(upload.Changes).After);
        Assert.Contains("ID файла: «file-id»", upload.Description); Assert.Contains("Размер: 12 байт", upload.Description);
        var deletion = AuditDetails.Parse("""{"Before":{"Attachments":[{"FileName":"test.txt"}]},"After":{"Attachments":[]},"FileId":"file-id"}""");
        Assert.Contains("test.txt", Assert.Single(deletion.Changes).Before);
        Assert.Contains("ID файла: «file-id»", deletion.Description);
    }

    [Theory]
    [InlineData("""{"Folder":"path"}""", "Папка: «path»")]
    [InlineData("""{"Source":"old","Target":"new"}""", "Исходная папка: «old»")]
    [InlineData("""{"Source":"old","Target":"new","DirectoryId":"id","Recovered":true}""", "Перенос завершён после сбоя: Да")]
    [InlineData("""{"Future":{"extra":[1,null,true,"<Button/>"]}}""", "«<Button/>»")]
    [InlineData("""[{"Future":123},null]""", "Future: 123")]
    [InlineData("123", "123")]
    [InlineData("null", "Не задано (null)")]
    [InlineData("{}", "Снимков «Было» и «Стало» нет")]
    public void Events_without_snapshots_and_unknown_formats_show_recorded_facts_not_a_fake_diff(string json, string expected)
    {
        var details = AuditDetails.Parse(json);
        Assert.Empty(details.Changes); Assert.Contains(expected, details.Description);
    }

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData(" \r\n")]
    public void Missing_data_has_an_explanation(string? json)
    {
        var details = AuditDetails.Parse(json);
        Assert.Empty(details.Changes); Assert.Contains("отсутствуют", details.Description);
    }

    [Theory]
    [InlineData("{")] [InlineData("not json")] [InlineData("""{"Before":{},"After":""")]
    [InlineData("""{"Before":1,"Before":2,"After":3}""")]
    [InlineData("""{"After":{"A":1,"A":2}}""")]
    [InlineData("""{"Before":{"Title":"\uD800"},"After":{"Title":"ok"}}""")]
    [InlineData("""{"Before":{"\uD800":1},"After":{}}""")]
    public void Invalid_or_ambiguous_json_falls_back_to_raw_data_without_throwing(string json)
    {
        var details = AuditDetails.Parse(json);
        Assert.Empty(details.Changes); Assert.Contains("Сравнение недоступно", details.Description);
    }

    [Fact]
    public void Deep_or_large_json_is_not_partially_compared()
    {
        var deep = new string('[', 65) + "0" + new string(']', 65);
        Assert.Empty(AuditDetails.Parse(deep).Changes);
        Assert.Contains("Сравнение недоступно", AuditDetails.Parse(deep).Description);
        var large = JsonSerializer.Serialize(new { Before = "", After = new string('x', 1_000_001) });
        Assert.Empty(AuditDetails.Parse(large).Changes);
        Assert.Contains("слишком велики", AuditDetails.Parse(large).Description);
    }

    [Fact]
    public void Equal_objects_ignore_property_order_but_array_order_and_unknown_enum_values_are_preserved()
    {
        Assert.Empty(AuditDetails.Parse("""{"Before":{"A":1,"B":true},"After":{"B":true,"A":1}}""").Changes);
        var details = AuditDetails.Parse("""{"Before":{"List":[1,2],"MemoType":"payment"},"After":{"List":[2,1],"MemoType":"future"}}""");
        Assert.Contains("1,\n  2", Field(details, "List").Before);
        Assert.Contains("2,\n  1", Field(details, "List").After);
        Assert.Equal(new("Тип записки", "«Служебная на оплату»", "«future»"), Field(details, "Тип записки"));
    }

    [Fact]
    public void Only_known_iso_dates_and_integer_amounts_are_formatted_without_guessing_unknown_values()
    {
        var details = AuditDetails.Parse("""
            {"Before":{"CreatedAt":"2026-11-01T12:00:00.1234567+03:00","AddedAt":"2026-11-01T09:00:00Z","AmountKopecks":12345,"RegistrationDate":"2026-11-01"},
             "After":{"CreatedAt":"12:30","AddedAt":"unknown","AmountKopecks":123.456,"RegistrationDate":"yesterday"}}
            """);
        Assert.Equal(new("Создан", "01.11.2026 12:00:00.1234567 +03:00", "«12:30»"), Field(details, "Создан"));
        Assert.Equal(new("Добавлен", "01.11.2026 09:00:00 +00:00", "«unknown»"), Field(details, "Добавлен"));
        Assert.Equal(new("Сумма", "123,45 руб.", "123.456"), Field(details, "Сумма"));
        Assert.Equal(new("Дата регистрации", "01.11.2026", "«yesterday»"), Field(details, "Дата регистрации"));
    }

    [Fact]
    public async Task Selecting_and_refreshing_history_updates_details_and_never_changes_stored_json()
    {
        using var data = new ClientDatabase();
        await data.Journal.Save(null, new() { Title = "Синтетический документ" });
        var vm = new MainViewModel(data.Journal);
        Assert.Contains("Выберите", vm.SelectedAuditDetails.Description);
        await vm.AuditSearchCommand.ExecuteAsync(null);
        var entry = Assert.Single(vm.History); var original = entry.Data;
        vm.SelectedAudit = entry;
        Assert.NotEmpty(vm.SelectedAuditDetails.Changes); Assert.Equal(original, vm.SelectedAudit.Data);
        vm.SelectedAudit = entry with { Data = "broken" };
        Assert.Empty(vm.SelectedAuditDetails.Changes); Assert.Contains("недоступно", vm.SelectedAuditDetails.Description);
        await vm.AuditSearchCommand.ExecuteAsync(null);
        Assert.Null(vm.SelectedAudit); Assert.Contains("Выберите", vm.SelectedAuditDetails.Description);
        Assert.Equal(original, Assert.Single(vm.History).Data);
    }

    internal static void VerifyWindow(MainWindow main)
    {
        var vm = (MainViewModel)main.DataContext;
        var tabs = (TabControl)main.FindName("Tabs"); var previousTab = tabs.SelectedItem;
        var previousSize = new Size(main.Width, main.Height);
        var scroll = (ScrollViewer)main.FindName("MainScroll"); var previousOffset = scroll.VerticalOffset;
        var previous = vm.SelectedAudit;
        tabs.SelectedItem = main.FindName("HistoryTab");
        var detailsTabs = (TabControl)main.FindName("AuditDetailsTabs");
        var grid = (DataGrid)main.FindName("AuditChangesGrid");
        var description = (TextBox)main.FindName("AuditDescription");
        var raw = (TextBox)main.FindName("AuditRawJson");
        var json = """{"Before":{"Title":"<Button Content=\"old\"/>"},"After":{"Title":"{Binding Secret}"},"Reason":"Синтетическое событие"}""";
        try
        {
            vm.SelectedAudit = new(999, null, null, null, DateTimeOffset.UtcNow, "Тест", "Проверка", json);
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(2, detailsTabs.Items.Count); Assert.Equal(0, detailsTabs.SelectedIndex);
            Assert.Equal(new[] { "Поле", "Было", "Стало" }, grid.Columns.Select(c => c.Header));
            Assert.True(grid.IsReadOnly); Assert.Single(grid.Items);
            var change = Assert.IsType<AuditChange>(grid.Items[0]);
            grid.ScrollIntoView(change);
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal("«{Binding Secret}»", ((TextBlock)grid.Columns[2].GetCellContent(change)).Text);
            Assert.True(description.IsReadOnly); Assert.Contains("Синтетическое событие", description.Text);
            Assert.NotEmpty(new TextBoxAutomationPeer(description).GetName());
            foreach (var size in new[] { new Size(1360, 780), new Size(760, 520) })
            {
                main.Width = size.Width; main.Height = size.Height;
                main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(grid.ActualHeight >= 82, $"Audit comparison at {size}: table height {grid.ActualHeight}.");
                grid.BringIntoView();
                main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var bounds = grid.TransformToAncestor(scroll).TransformBounds(new Rect(grid.RenderSize));
                Assert.True(bounds.Bottom > 0 && bounds.Top < scroll.ActualHeight);
            }
            detailsTabs.SelectedItem = main.FindName("AuditJsonTab");
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(raw.IsVisible && raw.IsReadOnly); Assert.Equal(json, raw.Text);
            Assert.NotEmpty(new TextBoxAutomationPeer(raw).GetName());
            Assert.True(raw.Focus()); raw.SelectAll(); Assert.Equal(json, raw.SelectedText);
            vm.SelectedAudit = vm.SelectedAudit with { Data = "broken <Window/>" };
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal("broken <Window/>", raw.Text); Assert.Empty(grid.Items);
            Assert.Contains("недоступно", description.Text);
            detailsTabs.SelectedIndex = 0;
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(description.IsVisible);
            vm.SelectedAudit = null;
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Empty(raw.Text); Assert.Empty(grid.Items); Assert.Contains("Выберите", description.Text);
        }
        finally
        {
            vm.SelectedAudit = previous; detailsTabs.SelectedIndex = 0; tabs.SelectedItem = previousTab;
            main.Width = previousSize.Width; main.Height = previousSize.Height;
            scroll.ScrollToVerticalOffset(previousOffset);
        }
    }

    private static AuditChange Field(AuditDetails details, string field) => Assert.Single(details.Changes, c => c.Field == field);
}
