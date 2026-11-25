using System.IO.Compression;
using System.Xml.Linq;
using Journal.Contracts;
using Journal.Data;
using Microsoft.EntityFrameworkCore;

namespace Journal.Tests;

public class RulesTests
{
    [Fact] public void Registration_date_defaults_to_today() => Assert.Equal(DateOnly.FromDateTime(DateTime.Today), new DocumentWrite().RegistrationDate);
    [Fact] public void Required_date_is_validated() => Assert.NotNull(Rules.Validate(new DocumentWrite { RegistrationDate = default }));
    [Fact] public void Only_registration_requisites_are_required() => Assert.Null(Rules.Validate(new DocumentWrite()));
    [Theory][InlineData(null)][InlineData("")][InlineData("   ")]
    public void Title_is_optional(string? title) => Assert.Null(Rules.Validate(new DocumentWrite { Title = title }));
    [Fact] public void All_optional_text_and_dates_can_be_empty()
    {
        Assert.Null(Rules.Validate(new DocumentWrite { Title = null, Sender = null, IncomingNumber = null, Content = null, IncomingDate = null }));
        Assert.Null(Rules.Validate(new DocumentWrite { Employees = [new Assignment(Guid.NewGuid(), null)] }));
    }
    [Fact] public void Optional_text_still_has_length_limits()
    {
        DocumentWrite[] invalid = [new() { Title = new string('Я', 501) }, new() { Sender = new string('Я', 501) },
            new() { IncomingNumber = new string('1', 101) }, new() { Content = new string('Я', 100001) }];
        Assert.All(invalid, value => Assert.NotNull(Rules.Validate(value)));
    }
    [Fact] public void Year_is_immutable_but_day_is_editable()
    {
        var document = new DocumentWrite { Title = "Документ", RegistrationDate = new DateOnly(2026, 11, 10) };
        Assert.Null(Rules.Validate(document, 2026)); Assert.NotNull(Rules.Validate(document, 2025));
    }
    [Fact] public void Duplicate_assignments_are_rejected()
    {
        var id = Guid.NewGuid();
        Assert.NotNull(Rules.Validate(new DocumentWrite { Title = "Тест", Employees = [new(id, null), new(id, null)] }));
    }
    [Fact] public void Null_lists_are_rejected_not_dereferenced()
    {
        Assert.NotNull(Rules.Validate(new DocumentWrite { Employees = null! }));
        Assert.NotNull(Rules.Validate(new DocumentWrite { Employees = [null!] }));
    }
    [Fact] public void Unrepresentable_database_text_is_rejected_at_the_boundary()
    {
        Assert.NotNull(Rules.Validate(new DocumentWrite { Title = "Документ", Content = "нулевой\0символ" }));
        Assert.NotNull(Rules.Validate(new DocumentFilter { Text = "bad\0text" }));
    }
    [Fact] public void Search_strings_are_parameters_and_percent_is_literal()
    {
        const string injection = "%' OR 1=1; DROP TABLE documents;--";
        using var db = new JournalDbContext(new DbContextOptionsBuilder<JournalDbContext>().UseSqlite("Data Source=:memory:").Options);
        var sql = DocumentQuery.Build(db.Documents, new DocumentFilter { Text = injection }).ToQueryString();
        Assert.Contains(".param set", sql);
        Assert.DoesNotContain(injection, sql[sql.IndexOf("SELECT", StringComparison.Ordinal)..]);
        Assert.Contains("instr", sql); Assert.DoesNotContain("document_users", sql);
    }
    [Fact] public void Sort_is_whitelisted() => Assert.Throws<ApiError>(() => DocumentQuery.Build(Array.Empty<Document>().AsQueryable(), new DocumentFilter { Sort = "title; DROP TABLE users" }));
    [Theory][InlineData(0, 50)][InlineData(1, 201)][InlineData(-1, 0)]
    public void Invalid_pagination_is_rejected(int page, int size) => Assert.NotNull(Rules.Validate(new DocumentFilter { Page = page, PageSize = size }));
    [Fact] public void Transfer_range_and_employee_apply_to_same_assignment()
    {
        using var db = new JournalDbContext(new DbContextOptionsBuilder<JournalDbContext>().UseSqlite("Data Source=:memory:").Options);
        var sql = DocumentQuery.Build(db.Documents, new DocumentFilter { EmployeeId = Guid.NewGuid(), TransferFrom = new DateOnly(2026, 1, 1) }).ToQueryString();
        Assert.Equal(1, sql.Split("FROM \"document_employees\"", StringSplitOptions.None).Length - 1);
        Assert.Contains("\"employee_id\" = @", sql); Assert.Contains("\"transfer_date\" >= @", sql);
    }
    [Theory]
    [InlineData("../secret")][InlineData("C:\\password.txt")][InlineData("CON.txt")][InlineData("a/b.txt")]
    [InlineData("com¹.txt")][InlineData("COM²")][InlineData("COM³.txt")][InlineData("LPT¹")][InlineData("lpt².txt")][InlineData("LPT³")]
    [InlineData("bad\nname")][InlineData("file.")][InlineData("..")][InlineData("a:stream")]
    public void Unsafe_file_names_are_rejected(string name) => Assert.Throws<ApiError>(() => FileStore.ValidateName(name));
    [Theory][InlineData("Письмо № 1.pdf")][InlineData("archive.tar.gz")][InlineData("без расширения")]
    public void Arbitrary_file_formats_are_allowed(string name) => Assert.Equal(name, FileStore.ValidateName(name));

    [Theory]
    [InlineData("Host=localhost;Database=journal;Username=test")]
    [InlineData("Data Source=:memory:")][InlineData("Data Source=file:journal.db")]
    [InlineData("Data Source=journal.db;Cache=Shared")][InlineData("Data Source=journal.db;Mode=ReadOnly")]
    [InlineData("Data Source=\\\\server\\share\\journal.db")]
    public void Nonlocal_or_nonpersistent_database_settings_are_rejected_before_opening(string connection) =>
        Assert.Throws<InvalidOperationException>(() => Db.Parse(connection, AppContext.BaseDirectory));

    [Fact] public void Excel_is_valid_xml_and_never_interprets_formulas()
    {
        var content = new string('Ж', 32765) + "😀" + new string('A', 67233);
        var row = new DocumentRow(Guid.NewGuid(), 1, 2026, new DateOnly(2026, 1, 1), null, "=1+1", "Отправитель", "<>&\u0001", content, "Иванов", false, 1);
        var bytes = ExcelExport.Create([row]);
        using var zip = new ZipArchive(new MemoryStream(bytes));
        Assert.Equal(5, zip.Entries.Count);
        foreach (var entry in zip.Entries) { using var stream = entry.Open(); _ = XDocument.Load(stream); }
        using var sheet = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var xml = XDocument.Load(sheet); XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        Assert.Empty(xml.Descendants(ns + "f"));
        var cells = xml.Descendants(ns + "row").Skip(1).Single().Elements(ns + "c").ToArray();
        Assert.Equal("=1+1", cells[4].Value); Assert.Equal("<>&", cells[6].Value);
        Assert.Equal(content, string.Concat(cells.Skip(7).Take(4).Select(c => c.Value)));
        Assert.All(cells, c => Assert.Equal("inlineStr", (string?)c.Attribute("t")));
    }

    [Theory][InlineData(0)][InlineData(32766)][InlineData(32767)][InlineData(107500)]
    public void Excel_splits_long_employee_lists_without_truncation(int length)
    {
        var employees = new string('И', length);
        var row = new DocumentRow(Guid.NewGuid(), 1, 2026, new DateOnly(2026, 1, 1), null, "", "", "Название", "Текст", employees, false, 1);
        AssertEmployeeCells(row);
    }

    [Fact] public void Excel_exports_a_document_with_only_registration_requisites()
    {
        var row = new DocumentRow(Guid.NewGuid(), 1, 2026, new DateOnly(2026, 5, 1), null, "", "", "", "", "", false, 1);
        using var zip = new ZipArchive(new MemoryStream(ExcelExport.Create([row])));
        using var sheet = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var cells = XDocument.Load(sheet).Descendants(ns + "row").Skip(1).Single().Elements(ns + "c").ToArray();
        Assert.Equal("2026", cells[0].Value); Assert.Equal("1", cells[1].Value); Assert.Equal("01.05.2026", cells[2].Value);
        Assert.All(cells.Skip(3).Take(12), cell => Assert.Empty(cell.Value));
    }

    [Fact] public void Excel_does_not_split_employee_surrogate_pairs()
    {
        var employees = new string('И', 32765) + "😀" + new string('Я', 74733);
        var row = new DocumentRow(Guid.NewGuid(), 1, 2026, new DateOnly(2026, 1, 1), null, "", "", "Название", "Текст", employees, false, 1);
        AssertEmployeeCells(row);
    }

    private static void AssertEmployeeCells(DocumentRow row)
    {
        using var zip = new ZipArchive(new MemoryStream(ExcelExport.Create([row])));
        using var sheet = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var xml = XDocument.Load(sheet); XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var cells = xml.Descendants(ns + "row").Skip(1).Single().Elements(ns + "c").ToArray();
        Assert.Equal(17, cells.Length);
        Assert.All(cells, c => Assert.InRange(c.Value.Length, 0, 32767));
        Assert.Equal(row.Employees, string.Concat(cells.Skip(11).Take(4).Select(c => c.Value)));
        Assert.Equal("Текст", string.Concat(cells.Skip(7).Take(4).Select(c => c.Value)));
        Assert.Equal("A1:Q2", (string?)xml.Descendants(ns + "autoFilter").Single().Attribute("ref"));
    }

    [Theory][InlineData(false)][InlineData(true)]
    public void Excel_rejects_unrepresentably_long_fields_instead_of_silently_losing_data(bool employees)
    {
        var text = new string('Я', 140000);
        var row = new DocumentRow(Guid.NewGuid(), 1, 2026, new DateOnly(2026, 1, 1), null, "", "", "Название", employees ? "" : text, employees ? text : "", false, 1);
        Assert.Equal(422, Assert.Throws<ApiError>(() => ExcelExport.Create([row])).Status);
    }
}
