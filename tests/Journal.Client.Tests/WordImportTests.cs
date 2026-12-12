using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using Journal.Client;
using Journal.Contracts;
using OpenMcdf;

namespace Journal.Client.Tests;

public sealed class WordImportTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(".docx")]
    [InlineData(".doc")]
    public async Task Word_fills_only_blank_fields_and_saves_the_same_bytes(string extension)
    {
        using var data = new ClientDatabase();
        var path = InRun(data, "example" + extension);
        if (extension == ".doc") WriteDoc(path, secondTable: true);
        else WriteDocx(path,
            "<w:p><w:r><w:t>Отправ</w:t></w:r><w:r><w:t>итель: Организация</w:t></w:r></w:p>" + P("Тема: О согласовании проекта"));
        var original = await File.ReadAllBytesAsync(path);
        var editor = new DocumentEditorViewModel(data.Journal, null, []) { Sender = "Введён вручную" };
        try
        {
            await editor.AddNewCardFiles([path]);
            Assert.Equal("Введён вручную", editor.Sender);
            Assert.Equal("О согласовании проекта", editor.Title);
            Assert.Null(editor.IncomingDate);
            Assert.Empty(editor.IncomingNumber);
            Assert.Throws<IOException>(() => File.OpenWrite(path).Dispose());
            Assert.Equal(path, editor.StagedWordPath(Assert.Single(editor.Attachments)));
            var preview = await editor.ReadWordPreview(path);
            Assert.Contains("О согласовании проекта", preview.Text);
            Assert.Null(preview.Input);

            await editor.SaveCommand.ExecuteAsync(null);
            var saved = Assert.Single(editor.Current!.Attachments);
            var downloaded = InRun(data, "result" + extension);
            await data.Journal.Download(editor.Current.Id, saved.Id, downloaded);
            Assert.Equal(original, await File.ReadAllBytesAsync(downloaded));
            using var writable = File.OpenWrite(path);
        }
        finally { editor.ReleaseRecognizedFiles(); }
    }

    [Fact]
    public async Task Word_ignores_non_body_content_and_ambiguous_values()
    {
        using var data = new ClientDatabase();
        var path = InRun(data, "review.docx");
        WriteDocx(path, P("Отправитель: Первая организация") + P("Отправитель: Вторая организация") +
            "<w:p><w:r><w:rPr><w:vanish/></w:rPr><w:t>Тема: Скрытая</w:t></w:r></w:p>" +
            "<w:p><w:del><w:r><w:t>Тема: Удалённая</w:t></w:r></w:del></w:p>" +
            "<w:p><w:r><w:instrText>Тема: Поле</w:instrText></w:r></w:p>" + P("Тема: О согласовании проекта"),
            extraPart: true);
        var result = await WordImport.ReadAutomaticAsync(path, Budget);
        using var input = result.Input;
        Assert.Null(result.Sender);
        Assert.Equal("О согласовании проекта", result.Title);
    }

    [Theory]
    [InlineData("style", true)]
    [InlineData("style-default", true)]
    [InlineData("style-effects", true)]
    [InlineData("style-visible", false)]
    public async Task Word_does_not_use_paragraphs_hidden_through_styles(string kind, bool hidden)
    {
        using var data = new ClientDatabase();
        var path = InRun(data, "styled.docx");
        WriteDocx(path,
            """<w:p><w:pPr><w:pStyle w:val="Letter"/></w:pPr><w:r><w:t>Тема: Согласование</w:t></w:r></w:p>""", kind);
        var result = await WordImport.ReadAutomaticAsync(path, Budget);
        using var input = result.Input;
        Assert.Equal(hidden ? null : "Согласование", result.Title);
    }

    [Theory]
    [InlineData("external")]
    [InlineData("style-external")]
    [InlineData("macro")]
    [InlineData("duplicate")]
    [InlineData("dtd")]
    [InlineData("directory")]
    [InlineData("encrypted")]
    [InlineData("piece")]
    public async Task Unsupported_documents_remain_attachments_without_autofill(string kind)
    {
        using var data = new ClientDatabase();
        var binary = kind is "encrypted" or "piece";
        var path = InRun(data, binary ? "broken.doc" : "broken.docx");
        if (binary) WriteDoc(path, secondTable: false, kind);
        else WriteDocx(path, P("Отправитель: Не подставлять"), kind);
        if (kind == "dtd") await Assert.ThrowsAsync<InvalidDataException>(() => WordImport.ReadAutomaticAsync(path, Budget));
        var editor = new DocumentEditorViewModel(data.Journal, null, []);
        try
        {
            await editor.AddNewCardFiles([path]);
            Assert.Single(editor.Attachments);
            Assert.Empty(editor.Sender);
            Assert.Empty(editor.Title);
            Assert.StartsWith("Не удалось прочитать файл Word", editor.AutoFillNotice);
            using var writable = File.OpenWrite(path);
        }
        finally { editor.ReleaseRecognizedFiles(); }
    }

    [Theory]
    [InlineData("field")]
    [InlineData("table")]
    [InlineData("prose")]
    public async Task Word_does_not_infer_metadata_from_fields_tables_or_prose(string kind)
    {
        using var data = new ClientDatabase();
        var path = InRun(data, kind == "table" ? "example.doc" : "example.docx");
        if (kind == "table") WriteDoc(path, secondTable: true, kind);
        else WriteDocx(path, kind == "field"
            ? """<w:p><w:r><w:fldChar w:fldCharType="begin"/></w:r><w:r><w:fldChar w:fldCharType="separate"/></w:r></w:p>""" +
              P("Тема: Результат поля") + """<w:p><w:r><w:fldChar w:fldCharType="end"/></w:r></w:p>"""
            : P("О ходе работ мы сообщим отдельно."));
        var result = await WordImport.ReadAutomaticAsync(path, Budget);
        using var input = result.Input;
        Assert.Null(result.Sender);
        Assert.Null(result.Title);
    }

    [Fact]
    public async Task Expired_word_read_does_not_return_suggestions()
    {
        using var data = new ClientDatabase();
        var path = InRun(data, "example.docx");
        WriteDocx(path, P("Отправитель: Организация"));
        await Assert.ThrowsAsync<TimeoutException>(() => WordImport.ReadAutomaticAsync(path, TimeSpan.Zero));
        using var writable = File.OpenWrite(path);
    }

    [Fact]
    public async Task A_mixed_selection_does_not_pick_a_source_and_outgoing_is_excluded()
    {
        using var data = new ClientDatabase();
        var word = InRun(data, "letter.DOCX");
        WriteDocx(word, P("Отправитель: Организация") + P("Название: Согласование"));
        var pdf = InRun(data, "letter.pdf");
        await File.WriteAllTextAsync(pdf, "Not read from a mixed selection");
        var incoming = new DocumentEditorViewModel(data.Journal, null, []);
        var outgoing = new DocumentEditorViewModel(data.Journal, null, [], JournalKind.Outgoing);
        try
        {
            await incoming.AddNewCardFiles([word, pdf]);
            Assert.Equal(2, incoming.Attachments.Count);
            Assert.Empty(incoming.Sender);
            Assert.Empty(incoming.Title);
            await outgoing.AddNewCardFiles([word]);
            Assert.Single(outgoing.Attachments);
            Assert.Empty(outgoing.Recipient);
            Assert.Empty(outgoing.Title);
            await incoming.AddNewCardFiles([word]);
            Assert.Equal("Организация", incoming.Sender);
            Assert.Equal("Согласование", incoming.Title);
            Assert.True(incoming.SenderFromFile && incoming.TitleFromFile);
            incoming.Title = "Согласование договора";
            Assert.False(incoming.TitleFromFile); Assert.True(incoming.SenderFromFile);
            Assert.True(incoming.RemoveStagedFile(incoming.Attachments.Single(file => file.FileName == "letter.DOCX")));
            using var writable = File.OpenWrite(word);
        }
        finally { incoming.ReleaseRecognizedFiles(); outgoing.ReleaseRecognizedFiles(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Binary_word_reads_both_piece_encodings_and_only_the_main_story(bool secondTable)
    {
        using var data = new ClientDatabase();
        var path = InRun(data, "example.doc");
        WriteDoc(path, secondTable);
        var result = await WordImport.ReadAutomaticAsync(path, Budget);
        using var input = result.Input;
        Assert.Equal("Test — Bureau", result.Sender);
        Assert.Equal("О согласовании проекта", result.Title);
    }

    [Theory]
    [InlineData(".doc")]
    [InlineData(".docx")]
    public async Task Manual_preview_reads_body_and_static_cells_without_retaining_the_source(string extension)
    {
        using var data = new ClientDatabase();
        var path = InRun(data, "preview" + extension);
        if (extension == ".doc") WriteDoc(path, secondTable: true, "table");
        else WriteDocx(path, P("О согласовании проекта") +
            $"<w:tbl><w:tr><w:tc>{P("Последний абзац ячейки")}</w:tc></w:tr>" +
            $"<w:tr><w:trPr><w:del/></w:trPr><w:tc>{P("Удалённая строка")}</w:tc></w:tr>" +
            $"<w:tr><w:tc><w:tcPr><w:cellDel/></w:tcPr>{P("Удалённая ячейка")}</w:tc></w:tr></w:tbl>" +
            "<w:p><w:r><w:rPr><w:vanish/></w:rPr><w:t>Скрытая строка</w:t></w:r></w:p>", extraPart: true);

        var text = await PreviewText(path);
        Assert.Contains("О согласовании проекта", text);
        Assert.Contains("Последний абзац ячейки", text);
        Assert.DoesNotContain("Колонтитул", text);
        Assert.DoesNotContain("Другая", text);
        Assert.DoesNotContain("Скрытая строка", text);
        Assert.DoesNotContain("Удалённая", text);
        using var writable = File.OpenWrite(path);
    }

    [Fact]
    public async Task Manual_preview_limits_output_and_does_not_read_field_results()
    {
        using var data = new ClientDatabase();
        var longPath = InRun(data, "long.docx");
        WriteDocx(longPath, P("Первый абзац") + P(new string('а', 17_000)));
        Assert.Equal("Первый абзац", await PreviewText(longPath));

        var longBinary = InRun(data, "long.doc");
        WriteDoc(longBinary, secondTable: true, "long");
        var opening = await PreviewText(longBinary);
        Assert.Contains("О согласовании проекта", opening);
        Assert.DoesNotContain("ааа", opening);
        var auto = await WordImport.ReadAutomaticAsync(longBinary, Budget);
        using var autoInput = auto.Input;
        Assert.Null(auto.Title);

        var fieldPath = InRun(data, "field.docx");
        WriteDocx(fieldPath, """<w:p><w:r><w:fldChar w:fldCharType="begin"/></w:r></w:p>""" +
            P("Результат поля") + """<w:p><w:r><w:fldChar w:fldCharType="end"/></w:r></w:p>""");
        Assert.Empty(await PreviewText(fieldPath));
    }

    [Fact]
    public async Task Pinned_preview_uses_the_open_file_not_the_path_and_leaves_the_upload_position_unchanged()
    {
        using var data = new ClientDatabase();
        var original = InRun(data, "first.docx");
        var other = InRun(data, "other.docx");
        WriteDocx(original, P("Исходный текст"));
        WriteDocx(other, P("Другой текст"));
        var auto = await WordImport.ReadAutomaticAsync(original, Budget);
        using var pinned = auto.Input;
        pinned.Position = 7;
        var (preview, worker) = WordImport.OpenPreview(other, Budget, pinned.SafeFileHandle);
        var (text, input) = await preview;
        await worker;
        Assert.Null(input);
        Assert.Equal("Исходный текст", text);
        Assert.Equal(7, pinned.Position);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Accepted_preview_pins_the_file_without_duplicating_the_attachment(bool alreadyStaged)
    {
        using var data = new ClientDatabase();
        var path = InRun(data, "selected.docx");
        WriteDocx(path, P("О согласовании проекта"));
        var original = await File.ReadAllBytesAsync(path);
        var editor = new DocumentEditorViewModel(data.Journal, null, []);
        try
        {
            if (alreadyStaged) editor.StageFile(path);
            var before = editor.Attachments.SingleOrDefault();
            var preview = await editor.ReadWordPreview(path);
            using var input = Assert.IsType<FileStream>(preview.Input);
            if (!alreadyStaged)
            {
                Assert.False(editor.KeepWordPreviewFile(path, input, attach: false));
                Assert.Empty(editor.Attachments);
            }
            Assert.True(editor.KeepWordPreviewFile(path, input, attach: !alreadyStaged));
            var staged = Assert.Single(editor.Attachments);
            if (before is not null) Assert.Same(before, staged);
            Assert.Equal(path, editor.StagedWordPath(staged));
            Assert.Throws<IOException>(() => File.OpenWrite(path).Dispose());
            editor.ApplyWordSuggestions("Организация", preview.Text, replaceFilled: false);
            List<AttachmentInfo> restoredRows = [];
            editor.Attachments.CollectionChanged += (_, e) =>
            {
                if (e.NewItems is not null) restoredRows.AddRange(e.NewItems.Cast<AttachmentInfo>());
            };
            await editor.SaveCommand.ExecuteAsync(null);
            Assert.Same(staged, Assert.Single(restoredRows, row => row.Id == staged.Id));
            var saved = Assert.Single(editor.Current!.Attachments);
            var downloaded = InRun(data, "saved.docx");
            await data.Journal.Download(editor.Current.Id, saved.Id, downloaded);
            Assert.Equal(original, await File.ReadAllBytesAsync(downloaded));
            using var writable = File.OpenWrite(path);
        }
        finally { editor.ReleaseRecognizedFiles(); }
    }

    [Fact]
    public void Manual_apply_updates_only_selected_requisites_without_attaching_a_file()
    {
        using var data = new ClientDatabase();
        var editor = new DocumentEditorViewModel(data.Journal, null, []) { Sender = "Исходный" };
        editor.ApplyWordSuggestions("Замена", "Название письма", replaceFilled: false);
        Assert.Equal("Исходный", editor.Sender);
        Assert.Equal("Название письма", editor.Title);
        editor.ApplyWordSuggestions("Замена", "", replaceFilled: true);
        Assert.Equal("Замена", editor.Sender);
        Assert.Equal("Название письма", editor.Title);
        Assert.Empty(editor.Attachments);
        Assert.Empty(editor.IncomingNumber);
        Assert.Null(editor.IncomingDate);

        var outgoing = new DocumentEditorViewModel(data.Journal, null, [], JournalKind.Outgoing);
        outgoing.ApplyWordSuggestions("Замена", "Название письма", replaceFilled: true);
        Assert.Empty(outgoing.Title);
    }

    private static async Task<string> PreviewText(string path)
    {
        var (text, input) = await WordImport.OpenPreview(path, Budget).Result;
        using var source = input;
        return text;
    }

    private static string InRun(ClientDatabase data, string name) => Path.Combine(Path.GetDirectoryName(data.Source.DatabasePath)!, name);
    private static string P(string text) => $"<w:p><w:r><w:t>{text}</w:t></w:r></w:p>";

    private static void WriteDocx(string path, string body, string kind = "", bool extraPart = false)
    {
        using var file = new FileStream(path, FileMode.CreateNew);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        void Write(string name, string text)
        {
            using var output = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
            output.Write(text);
        }
        var relation = kind == "external" ? """Target="https://example.invalid/document.xml" TargetMode="External" """ : """Target="main/body.xml" """;
        Write("_rels/.rels", $"""
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" {relation}/>
            </Relationships>
            """);
        var contentType = kind == "macro" ? "application/vnd.ms-word.document.macroEnabled.main+xml" :
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";
        var styled = kind.StartsWith("style-", StringComparison.Ordinal) || kind == "style";
        var effects = kind == "style-effects";
        var styleType = effects ? "application/vnd.ms-word.stylesWithEffects+xml" :
            "application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml";
        Write("[Content_Types].xml", $"""
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Override PartName="/main/body.xml" ContentType="{contentType}"/>
              {(styled ? $"""<Override PartName="/main/styles.xml" ContentType="{styleType}"/>""" : "")}
            </Types>
            """);
        var dtd = kind == "dtd" ? "<!DOCTYPE w:document>" : "";
        Write("main/body.xml", $"""
            {dtd}<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>{body}</w:body></w:document>
            """.TrimStart());
        if (kind == "duplicate") Write("MAIN/BODY.XML", "");
        if (kind == "directory")
            for (var i = 0; i < 1024; i++) zip.CreateEntry($"unused/{i}");
        if (extraPart) Write("main/header.xml", P("Тема: Другая"));
        if (styled)
        {
            var role = effects ? "http://schemas.microsoft.com/office/2007/relationships/stylesWithEffects" :
                "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles";
            var styleTarget = kind == "style-external" ? """Target="https://example.invalid/styles.xml" TargetMode="External" """ : """Target="styles.xml" """;
            Write("main/_rels/body.xml.rels", $"""
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="styles" Type="{role}" {styleTarget}/>
                </Relationships>
                """);
            var defaults = kind == "style-default" ? "<w:docDefaults><w:rPrDefault><w:rPr><w:vanish/></w:rPr></w:rPrDefault></w:docDefaults>" : "";
            var properties = kind is "style" or "style-effects" ? "<w:rPr><w:webHidden/></w:rPr>" : "";
            Write("main/styles.xml", $"""
                <w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  {defaults}
                  <w:style w:type="paragraph" w:styleId="Letter"><w:basedOn w:val="Base"/></w:style>
                  <w:style w:type="paragraph" w:styleId="Base">{properties}</w:style>
                </w:styles>
                """);
        }
    }

    private static void WriteDoc(string path, bool secondTable, string kind = "")
    {
        using var file = new FileStream(path, FileMode.CreateNew);
        using var root = RootStorage.Create(file, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen);
        using var doc = root.CreateStream("WordDocument");
        using var table = root.CreateStream(secondTable ? "1Table" : "0Table");
        const int first = 512;
        var unicode = "Отправитель: Test ";
        byte[] compact = [0x97, (byte)' ', (byte)'B', (byte)'u', (byte)'r', (byte)'e', (byte)'a', (byte)'u', 13];
        var body = "Тема: О согласовании проекта\r" + (kind == "table" ? "Последний абзац ячейки\a" :
            kind == "long" ? new string('а', 17_000) + "\r" : "");
        var tail = body + "Тема: Колонтитул\r";
        var second = first + unicode.Length * 2;
        var third = second + compact.Length;
        var fib = new byte[first];
        Set16(fib, 0, 0xA5EC); Set16(fib, 2, 0xC1);
        Set16(fib, 10, (ushort)((secondTable ? 0x0200 : 0) | (kind == "encrypted" ? 0x0100 : 0)));
        Set16(fib, 32, 14); Set16(fib, 62, 22); Set16(fib, 152, 93);
        Set32(fib, 76, unicode.Length + compact.Length + body.Length);
        var clx = new byte[5 + 4 + 12 * 3];
        Set32(fib, 422, clx.Length);
        clx[0] = 2;
        Set32(clx, 1, clx.Length - 5);
        Set32(clx, 9, unicode.Length);
        Set32(clx, 13, unicode.Length + compact.Length);
        Set32(clx, 17, unicode.Length + compact.Length + tail.Length);
        Set32(clx, 23, kind == "piece" ? 0x3FFFFFFF : first);
        Set32(clx, 31, 0x40000000 | second * 2);
        Set32(clx, 39, third);
        doc.Write(fib); doc.Write(Encoding.Unicode.GetBytes(unicode)); doc.Write(compact); doc.Write(Encoding.Unicode.GetBytes(tail));
        table.Write(clx);

        static void Set16(byte[] bytes, int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), value);
        static void Set32(byte[] bytes, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);
    }
}
