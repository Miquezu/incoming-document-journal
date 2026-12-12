using System.IO.Compression;
using System.Text.Json;
using Journal.Contracts;
using Journal.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Journal.Tests;

[Collection("SQLite")]
public sealed class TripOrderTests(SqliteFixture f)
{
    private async Task<(LocalJournal Journal, Db Source, string Root, IConfiguration Config)> NewData()
    {
        var root = Path.Combine(f.RunRoot, "trip_orders_" + Guid.NewGuid().ToString("N"));
        var source = new Db("Data Source=journal.db", root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Database"] = source.ConnectionString, ["Storage:Root"] = Path.Combine(root, "files") }).Build();
        var journal = new LocalJournal(config); await journal.OpenLocal();
        return (journal, source, root, config);
    }

    private static DocumentWrite Draft(params BusinessTrip[] trips) => new()
        { Kind = JournalKind.TripOrder, RegistrationDate = new(2026, 1, 1), Title = TripOrder.DefaultTitle, Trips = trips.ToList() };

    [Fact] public async Task Incomplete_rows_can_be_completed_cleared_and_reopened_with_employee_or_free_name_and_history()
    {
        var data = await NewData(); using var journal = data.Journal;
        var draft = Draft(new(), new(City: "Москва"), new(FullName: "Внешний  Сотрудник", To: new(2026, 3, 1)));
        var d = await journal.Save(null, draft);
        Assert.True(d.IsTripOrder); Assert.False(d.IsOrder); Assert.Equal("1-л", d.DisplayNumber); Assert.Equal("1-л", d.FolderName);
        Assert.Equal(3, d.Trips.Count); Assert.Equal("Внешний Сотрудник", d.Trips[2].FullName);
        await journal.SaveEmployee(null, new("Командируемый Ёлкин", true)); var employee = Assert.Single(await journal.Employees());
        draft.Trips[0] = new(employee.Id, From: new(2026, 2, 1), To: new(2026, 2, 1), City: "Тверь", Organization: "Организация");
        draft.Title = "Изменённое название"; draft.Version = d.Version; d = await journal.Save(d.Id, draft);
        await journal.SaveEmployee(employee.Id, new(employee.FullName, false));
        draft.Version = d.Version; d = await journal.Save(d.Id, draft);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(null, draft))).Status);
        using var reopened = new LocalJournal(data.Config); await reopened.OpenLocal();
        Assert.Equal(d.Trips, (await reopened.GetDocument(d.Id)).Trips);
        var history = (await journal.History(new() { DocumentId = d.Id })).Items;
        Assert.All(history, row => { Assert.True(row.IsTripOrder); Assert.Equal(TripOrder.Folder, row.Section); Assert.Equal("1-л", row.DisplayNumber); });
        using (var json = JsonDocument.Parse(history.First().Data))
            Assert.Equal(employee.Id.ToString(), json.RootElement.GetProperty("After").GetProperty("Trips")[0].GetProperty("EmployeeId").GetString());
        await using var db = data.Source.CreateDbContext();
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM employees WHERE id={employee.Id}"));
        draft.Trips = [new(FullName: "Свободное ФИО")]; draft.Version = d.Version; draft.Title = ""; d = await journal.Save(d.Id, draft);
        Assert.Null(Assert.Single(d.Trips).EmployeeId); Assert.Empty(d.Title);
        draft.Trips = []; draft.Version = d.Version; d = await journal.Save(d.Id, draft);
        Assert.Empty(d.Trips); Assert.Single(await journal.Rows(new() { Kind = JournalKind.TripOrder }));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact] public async Task Duplicate_people_invalid_dates_and_foreign_section_fields_fail_without_consuming_numbers_or_losing_rows()
    {
        var data = await NewData(); using var journal = data.Journal;
        await journal.SaveEmployee(null, new("Иванов Иван Иванович", true)); var employee = Assert.Single(await journal.Employees());
        var d = await journal.Save(null, Draft(new BusinessTrip(employee.Id)));
        BusinessTrip[][] invalid = [
            [new(employee.Id), new(employee.Id)],
            [new(FullName: " Иванов   Иван Иванович "), new(FullName: "иванов Иван Иванович")],
            [new(employee.Id), new(FullName: " иВаНоВ   Иван Иванович ")],
            [new(employee.Id, "Два значения")], [new(Guid.NewGuid())], [new(Guid.Empty)],
            [new(From: new(2026, 2, 2), To: new(2026, 2, 1))],
            [new(FullName: new string('Я', 201))], [new(City: "\0")], [new(Organization: new string('Я', 501))],
            [new(FullName: null!)]
        ];
        foreach (var trips in invalid)
        {
            var draft = Draft(trips); draft.Version = d.Version;
            Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(d.Id, draft))).Status);
            Assert.Equal(d.Version, (await journal.GetDocument(d.Id)).Version);
            Assert.Equal(2, await journal.NextRegistrationNumber(2026, JournalKind.TripOrder));
        }
        DocumentWrite[] wrongSection = [
            new() { Kind = JournalKind.TripOrder, NomenclatureCode = "01" },
            new() { Kind = JournalKind.TripOrder, MemoType = "report" }, new() { Trips = [new()] },
            new() { Kind = JournalKind.TripOrder, Developer = "Не разработчик" }, new() { Kind = JournalKind.TripOrder, Content = "Скрыто" },
            new() { Kind = JournalKind.TripOrder, Employees = [new(employee.Id, null)] }, new() { Kind = JournalKind.TripOrder, Trips = null! }
        ];
        Assert.All(wrongSection, write => Assert.NotNull(Rules.Validate(write)));
        Assert.NotNull(Rules.Validate(Draft(Enumerable.Repeat(new BusinessTrip(), 501).ToArray())));
        var changedSection = Draft(); changedSection.Kind = JournalKind.Incoming; changedSection.Version = d.Version;
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(d.Id, changedSection))).Status);
        await using var db = data.Source.CreateDbContext();
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE documents SET is_trip_order=0 WHERE id={d.Id}"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE document_trips SET trip_from='2026-03-01',trip_to='2026-02-01' WHERE document_id={d.Id}"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO document_trips(document_id,position,full_name) VALUES({d.Id},1,'Иванов Иван Иванович')"));
        foreach (var sql in new[] { "DELETE FROM trip_order_annual_counters", "UPDATE trip_order_annual_counters SET last_number=0",
            "UPDATE trip_order_annual_counters SET year=2027", "DELETE FROM trip_order_registration_reservations", "UPDATE trip_order_registration_reservations SET number=2" })
            await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(sql));
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_trip_edit_audit BEFORE INSERT ON audit BEGIN SELECT RAISE(ABORT,'Synthetic audit failure'); END");
        var edit = Draft(new BusinessTrip(FullName: "Не сохранять")); edit.Version = d.Version;
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.Save(d.Id, edit))).Status);
        var unchanged = await journal.GetDocument(d.Id); Assert.Equal(d.Version, unchanged.Version); Assert.Equal(d.Trips, unchanged.Trips);
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_trip_edit_audit");
    }

    [Theory]
    [InlineData(false, false)][InlineData(false, true)][InlineData(true, false)][InlineData(true, true)]
    public async Task Employee_rename_cannot_duplicate_a_free_or_linked_person_even_in_an_archived_order(bool otherEmployee, bool archived)
    {
        var data = await NewData(); using var journal = data.Journal;
        await journal.SaveEmployee(null, new("Иванов Иван", true)); var employee = Assert.Single(await journal.Employees());
        Guid? otherId = null;
        if (otherEmployee)
        {
            await journal.SaveEmployee(null, new("Петров  Пётр", true));
            otherId = (await journal.Employees()).Single(e => e.Id != employee.Id).Id;
        }
        var draft = Draft(new(employee.Id), new(otherId, otherId.HasValue ? "" : "Петров Пётр"));
        var d = await journal.Save(null, draft);
        if (archived) { await journal.Archive(d.Id, d.Version, true); d = await journal.GetDocument(d.Id); }
        var history = (await journal.History(new())).Total;
        var error = await Assert.ThrowsAsync<ApiError>(() => journal.SaveEmployee(employee.Id, new(" пЕтРоВ\u00a0\u00a0ПЁТР ", false)));
        Assert.Equal(409, error.Status); Assert.Contains("№ " + d.DisplayNumber, error.Message); Assert.Contains("2026", error.Message);
        Assert.Equal(employee, (await journal.Employees()).Single(e => e.Id == employee.Id));
        Assert.Equal(history, (await journal.History(new())).Total);
        Assert.Equal(d.Version, (await journal.GetDocument(d.Id)).Version);
        Assert.Equal(d.Trips, (await journal.GetDocument(d.Id)).Trips);
        if (archived) { await journal.Archive(d.Id, d.Version, false); d = await journal.GetDocument(d.Id); }
        draft.Version = d.Version; d = await journal.Save(d.Id, draft);
        await journal.Save(null, Draft(new BusinessTrip(FullName: "Сидоров")));
        await journal.SaveEmployee(employee.Id, new("Сидоров", true)); // The same name in a different order is not a collision.
        var names = await journal.Rows(new() { Kind = JournalKind.TripOrder, Number = d.Number });
        Assert.Contains(names, row => row.TripEmployee == "Сидоров");
        await journal.CreateBackup(Path.Combine(data.Root, "renamed.journalbackup"));
    }

    [Fact] public async Task Previously_created_duplicate_can_be_repaired_by_employee_rename_without_rewriting_trip_rows()
    {
        var data = await NewData(); using var journal = data.Journal;
        await journal.SaveEmployee(null, new("Иванов Иван", true)); var employee = Assert.Single(await journal.Employees());
        var draft = Draft(new(employee.Id), new(FullName: "Петров Пётр"));
        var d = await journal.Save(null, draft);
        await using (var db = data.Source.CreateDbContext())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE employees SET full_name={"Петров Пётр"} WHERE id={employee.Id}");
        var badBackup = Path.Combine(data.Root, "duplicate.journalbackup");
        await Assert.ThrowsAsync<InvalidDataException>(() => journal.CreateBackup(badBackup));
        Assert.False(File.Exists(badBackup)); Assert.Null(journal.LastBackup);
        await journal.SaveEmployee(employee.Id, new("Петров  Пётр", false)); // A status/formatting edit does not introduce a new collision.
        await journal.SaveEmployee(employee.Id, new("Иванов Исправленный", false));
        Assert.Equal(d.Version, (await journal.GetDocument(d.Id)).Version);
        Assert.Equal(d.Trips, (await journal.GetDocument(d.Id)).Trips);
        draft.Version = d.Version; d = await journal.Save(d.Id, draft);
        var archive = Path.Combine(data.Root, "repaired.journalbackup");
        await journal.CreateBackup(archive); await journal.RestoreBackup(archive, Path.Combine(data.Root, "repaired-copy"));
        Assert.Equal(2, (await journal.Rows(new() { Kind = JournalKind.TripOrder })).Count);
        Assert.Equal(d.Trips, (await journal.GetDocument(d.Id)).Trips);
    }

    [Fact] public async Task Concurrent_employee_renames_in_one_order_cannot_commit_the_same_person_name()
    {
        var data = await NewData(); using var journal = data.Journal;
        await journal.SaveEmployee(null, new("Иванов", true)); await journal.SaveEmployee(null, new("Петров", true));
        var employees = await journal.Employees();
        await journal.Save(null, Draft(employees.Select(e => new BusinessTrip(e.Id)).ToArray()));
        async Task<bool> Rename(Guid id)
        {
            try { await journal.SaveEmployee(id, new("Сидоров", true)); return true; }
            catch (ApiError ex) when (ex.Status == 409) { return false; }
        }
        Assert.Single(await Task.WhenAll(employees.Select(e => Task.Run(() => Rename(e.Id)))), success => success);
        Assert.Equal(2, (await journal.Employees()).Select(e => TripOrder.PersonKey(e.FullName)).Distinct().Count());
        await journal.CreateBackup(Path.Combine(data.Root, "concurrent-renames.journalbackup"));
    }

    [Fact] public async Task Search_filters_flat_rows_before_paging_matches_overlap_inclusively_and_never_combines_different_people()
    {
        var data = await NewData(); using var journal = data.Journal;
        await journal.SaveEmployee(null, new("Ёлкин Пётр", true)); var employee = Assert.Single(await journal.Employees());
        var d = await journal.Save(null, Draft(
            new(employee.Id, From: new(2026, 2, 1), To: new(2026, 2, 10), City: "Тверь", Organization: "ООО 100%_"),
            new(FullName: "Сидоров", From: new(2026, 3, 1), To: new(2026, 3, 5), City: "Казань"),
            new(FullName: "Неполный", From: new(2026, 4, 1)),
            new(FullName: "Без начала", To: new(2026, 1, 31))));
        var empty = await journal.Save(null, Draft());
        await journal.Save(null, new() { Kind = JournalKind.Order, RegistrationDate = d.RegistrationDate, Title = d.Title });
        Assert.Single(await journal.Rows(new() { Kind = JournalKind.Order })); Assert.Empty(await journal.Rows(new()));
        Assert.Equal(5, (await journal.Search(new() { Kind = JournalKind.TripOrder })).Total);
        var page = await journal.Search(new() { Kind = JournalKind.TripOrder, Page = 2, PageSize = 2 });
        Assert.Equal(5, page.Total); Assert.Equal(2, page.Items.Count);
        var all = await journal.Rows(new() { Kind = JournalKind.TripOrder, Page = 99, PageSize = 1 });
        Assert.Equal(5, all.Count); Assert.Equal(empty.Id, all[0].Id);
        Assert.Equal(5, all.Select(r => (r.Id, r.TripEmployee)).Distinct().Count());
        foreach (var text in new[] { "ёлкин", "ТВЕРЬ", "100%_", "2026-02-10" })
            Assert.Equal(employee.FullName, Assert.Single(await journal.Rows(new() { Kind = JournalKind.TripOrder, Text = text })).TripEmployee);
        Assert.Empty(await journal.Rows(new() { Kind = JournalKind.TripOrder, Text = "100__" }));
        Assert.Equal(4, (await journal.Rows(new() { Kind = JournalKind.TripOrder, Text = "1-л" })).Count);
        Assert.Equal(5, (await journal.Rows(new() { Kind = JournalKind.TripOrder, Text = "командировании" })).Count);
        Assert.Single(await journal.Rows(new() { Kind = JournalKind.TripOrder, TripFrom = new(2026, 2, 10), TripTo = new(2026, 2, 10) }));
        Assert.Empty(await journal.Rows(new() { Kind = JournalKind.TripOrder, TripFrom = new(2026, 2, 11), TripTo = new(2026, 2, 28) }));
        Assert.Equal("Неполный", Assert.Single(await journal.Rows(new() { Kind = JournalKind.TripOrder, TripFrom = new(2026, 12, 1) })).TripEmployee);
        Assert.Equal("Без начала", Assert.Single(await journal.Rows(new() { Kind = JournalKind.TripOrder, TripTo = new(1900, 1, 1) })).TripEmployee);
        Assert.Empty(await journal.Rows(new() { Kind = JournalKind.TripOrder, EmployeeId = employee.Id, TripCity = "Казань" }));
        Assert.Empty(await journal.Rows(new() { Kind = JournalKind.TripOrder, TripEmployee = "Сидоров", TripOrganization = "100%_" }));
        Assert.Equal(d.Id, Assert.Single(await journal.Rows(new() { Kind = JournalKind.TripOrder, EmployeeId = employee.Id, TripEmployee = "пЁтр", TripCity = "ТВЕРЬ", TripOrganization = "100%_" })).Id);
        Assert.NotNull(Rules.Validate(new DocumentFilter { Kind = JournalKind.TripOrder, TripFrom = new(2026, 2, 2), TripTo = new(2026, 2, 1) }));
        Assert.NotNull(Rules.Validate(new DocumentFilter { TripCity = "Тверь" }));
        Assert.Empty((await journal.Search(new() { Kind = JournalKind.TripOrder, Page = int.MaxValue })).Items);
        var path = Path.Combine(data.Root, "Командировки.xlsx"); await journal.Export(new() { Kind = JournalKind.TripOrder, PageSize = 1, Page = 99 }, path);
        using var zip = ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var xml = await reader.ReadToEndAsync();
        foreach (var text in new[] { "Командируемый", "Поездка с", "Поездка по", "Город", "Организация", "1-л", "2-л", "A1:K6" }) Assert.Contains(text, xml);
        Assert.DoesNotContain("Разработчик", xml);
        await journal.Archive(d.Id, d.Version, true);
        Assert.Single(await journal.Rows(new() { Kind = JournalKind.TripOrder }));
        Assert.Equal(4, (await journal.Rows(new() { Kind = JournalKind.TripOrder, Archive = "archived" })).Count);
        await journal.Delete(d.Id, d.Version + 1); Assert.Empty((await journal.GetDocument(empty.Id)).Trips);
        Assert.Equal(3, (await journal.History(new() { DocumentId = d.Id })).Total);
        await using var db = data.Source.CreateDbContext(); Assert.Empty(await db.DocumentTrips.ToListAsync());
    }

    [Fact] public async Task Confirmed_sibling_copy_keeps_its_own_marker_and_identity_through_correction_move_and_archive()
    {
        var data = await NewData(); using var journal = data.Journal;
        var parent = Path.Combine(data.Root, "Почта");
        await journal.SetRegisteredMailRoot(parent); var root = await journal.RegisteredMailRoot(JournalKind.TripOrder);
        Assert.Equal(Path.Combine(parent, TripOrder.Folder), root);
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => journal.SetRegisteredMailRoot(root))).Status);
        var foreign = await journal.Save(null, Draft()); var foreignPath = Path.Combine(root, "2026", "1-л");
        Assert.False(Directory.Exists(parent)); Directory.CreateDirectory(foreignPath);
        var canary = Path.Combine(foreignPath, "Чужое.txt"); await File.WriteAllTextAsync(canary, "Не менять");
        Assert.NotNull(await journal.ConfirmSharedCopy(foreign.Id, foreign.Version, root));
        Assert.NotNull(await journal.RetrySharedCopy(foreign.Id));
        Assert.Equal(new[] { canary }, Directory.GetFiles(foreignPath));
        await using (var db = data.Source.CreateDbContext())
        {
            var binding = (await db.RegisteredMailFolders.FindAsync(foreign.Id))!;
            var wrong = $"DocumentJournal/order/1\n{binding.Token}\n{foreign.Id:D}\n2026/1\n";
            await File.WriteAllTextAsync(Path.Combine(foreignPath, RegisteredMailStore.OwnerFile), wrong);
            Assert.NotNull(await journal.RetrySharedCopy(foreign.Id));
            Assert.Equal(wrong, await File.ReadAllTextAsync(Path.Combine(foreignPath, RegisteredMailStore.OwnerFile)));
        }
        var d = await journal.Save(null, Draft(new BusinessTrip(FullName: "Командируемый")));
        var original = Path.Combine(data.Root, "Приказ.bin"); await File.WriteAllBytesAsync(original, [1, 2, 255]);
        await journal.Upload(d.Id, d.Version, original); d = await journal.GetDocument(d.Id);
        Assert.Single(await journal.Rows(new() { Kind = JournalKind.TripOrder, SharedCopy = "unconfirmed" }));
        Assert.Null(await journal.ConfirmSharedCopy(d.Id, d.Version, root)); d = await journal.GetDocument(d.Id);
        Assert.Equal(d.Id, Assert.Single(await journal.Rows(new() { Kind = JournalKind.TripOrder, SharedCopy = "completed" })).Id);
        var previous = d.SharedCopy!.Folder;
        Assert.Equal(Path.Combine(root, "2026", "2-л"), previous);
        var marker = await File.ReadAllBytesAsync(Path.Combine(previous, RegisteredMailStore.OwnerFile));
        Assert.StartsWith("DocumentJournal/trip-order/1\n", System.Text.Encoding.UTF8.GetString(marker));
        d = await journal.CorrectRegistration(d.Id, new(new(2027, 1, 1), 2027, 8, "Исправление", d.Version, true));
        Assert.NotNull(await journal.RetrySharedCopy(d.Id)); Assert.True(d.SharedCopy!.RegistrationMismatch);
        Assert.Equal(2, (await journal.Rows(new() { Kind = JournalKind.TripOrder, SharedCopy = "attention" })).Count);
        var target = d.SharedCopy.MoveTargetFolder!; Assert.Equal(Path.Combine(root, "2027", "8-л"), target);
        Assert.Null(await journal.MoveSharedFolder(d.Id, new(d.Version, previous, target)));
        Assert.Equal(marker, await File.ReadAllBytesAsync(Path.Combine(target, RegisteredMailStore.OwnerFile)));
        await journal.Archive(d.Id, d.Version, true);
        Assert.Null(await journal.RetrySharedCopy(d.Id));
        Assert.Equal(new byte[] { 1, 2, 255 }, await File.ReadAllBytesAsync(Path.Combine(target, "Приказ.bin")));
        Assert.Equal(new byte[] { 1, 2, 255 }, await File.ReadAllBytesAsync(original)); Assert.Equal("Не менять", await File.ReadAllTextAsync(canary));
    }
}
