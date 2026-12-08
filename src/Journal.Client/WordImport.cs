using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;
using OpenMcdf;

namespace Journal.Client;

internal static class WordImport
{
    private const int MaxFile = 16 * 1024 * 1024, MaxXml = 4 * 1024 * 1024, MaxText = 16 * 1024, MaxParagraphs = 32;
    private static readonly SemaphoreSlim reading = new(1, 1);
    private static readonly XNamespace relationships = "http://schemas.openxmlformats.org/package/2006/relationships",
        contentTypes = "http://schemas.openxmlformats.org/package/2006/content-types",
        transitional = "http://schemas.openxmlformats.org/wordprocessingml/2006/main",
        strict = "http://purl.oclc.org/ooxml/wordprocessingml/main";

    internal static async Task<(string? Sender, string? Title, FileStream Input)> ReadAutomaticAsync(string path, TimeSpan timeout)
    {
        var (suggestions, input) = await Read(path, timeout, Suggest).Result;
        return (suggestions.Sender, suggestions.Title, input!);
    }

    internal static (Task<(string Text, FileStream? Input)> Result, Task Worker) OpenPreview(
        string path, TimeSpan timeout, SafeFileHandle? pinned = null) =>
        Read(path, timeout, paragraphs => string.Join(Environment.NewLine,
            paragraphs.Select(p => new string(p.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim())), preview: true, pinned);

    private static (Task<(T Value, FileStream? Input)> Result, Task Worker) Read<T>(
        string path, TimeSpan timeout, Func<string[], T> project, bool preview = false, SafeFileHandle? pinned = null)
    {
        var started = Stopwatch.GetTimestamp();
        void Check()
        {
            if (Stopwatch.GetElapsedTime(started) >= timeout) throw new TimeoutException();
        }

        var operation = Task.Run(async () =>
        {
            if (!reading.Wait(0)) throw new InvalidOperationException("Чтение другого файла Word ещё не завершилось.");
            FileStream? input = null;
            try
            {
                Check();
                if (pinned is null) input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                var length = pinned is null ? input!.Length : RandomAccess.GetLength(pinned);
                Require(length is > 0 and <= MaxFile);
                Check();
                var bytes = new byte[(int)length];
                var readBudget = timeout - Stopwatch.GetElapsedTime(started);
                using var cancellation = new CancellationTokenSource(readBudget > TimeSpan.Zero ? readBudget : TimeSpan.Zero);
                try
                {
                    if (pinned is null) await input!.ReadExactlyAsync(bytes, cancellation.Token);
                    else
                    {
                        for (var offset = 0; offset < bytes.Length;)
                        {
                            var count = await RandomAccess.ReadAsync(pinned, bytes.AsMemory(offset), offset, cancellation.Token);
                            if (count == 0) throw InvalidWord();
                            offset += count;
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw new TimeoutException(); }
                using var content = new MemoryStream(bytes, writable: false);
                var paragraphs = Path.GetExtension(path).ToLowerInvariant() switch
                {
                    ".docx" => ReadDocx(content, bytes, Check, preview),
                    ".doc" => ReadDoc(content, Check, preview),
                    _ => throw new ArgumentException("Для подсказок выберите файл DOC или DOCX.")
                };
                var value = project(paragraphs);
                Check();
                var retained = input;
                input = null;
                return (value, retained);
            }
            catch (Exception ex) when (ex is not (TimeoutException or OutOfMemoryException))
            {
                // Parser errors can include document data; report a safe message instead.
                throw InvalidWord();
            }
            finally
            {
                try { input?.Dispose(); }
                finally { reading.Release(); }
            }
        });
        return (Wait(), operation);

        async Task<(T, FileStream?)> Wait()
        {
            try
            {
                var remaining = timeout - Stopwatch.GetElapsedTime(started);
                return await operation.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            }
            catch (TimeoutException)
            {
                _ = operation.ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully) t.Result.retained?.Dispose();
                    else _ = t.Exception;
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
        }
    }

    private static string[] ReadDocx(Stream input, byte[] bytes, Action check, bool preview)
    {
        CheckZipDirectory(bytes, check);
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        Require(zip.Entries.Count is > 0 and <= 1024);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries) Require(entries.TryAdd(entry.FullName, entry));

        XElement ReadPart(string name, int maximum)
        {
            check();
            Require(entries.TryGetValue(name, out var part) && part.FullName == name && part.Length > 0 && part.Length <= maximum);
            using var stream = part!.Open();
            var payload = new byte[(int)part.Length];
            stream.ReadExactly(payload);
            Require(stream.ReadByte() == -1);
            using var buffer = new MemoryStream(payload, writable: false);
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = maximum };
            using (var validator = XmlReader.Create(buffer, settings))
                while (validator.Read()) { check(); Require(validator.Depth <= 64); }
            buffer.Position = 0;
            using var reader = XmlReader.Create(buffer, settings);
            return XDocument.Load(reader).Root ?? throw InvalidWord();
        }

        var rels = ReadPart("_rels/.rels", 64 * 1024);
        Require(rels.Name == relationships + "Relationships");
        var main = rels.Elements(relationships + "Relationship").Where(r => (string?)r.Attribute("Type") is
            "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" or
            "http://purl.oclc.org/ooxml/officeDocument/relationships/officeDocument").ToArray();
        Require(main is [_]);
        var name = PartName(main[0], "");
        var types = ReadPart("[Content_Types].xml", 128 * 1024);
        Require(types.Name == contentTypes + "Types");
        void CheckContentType(string part, string expected)
        {
            var matches = types.Elements(contentTypes + "Override").Where(e =>
                string.Equals((string?)e.Attribute("PartName"), "/" + part, StringComparison.OrdinalIgnoreCase)).ToArray();
            Require(matches is [_] && (string?)matches[0].Attribute("PartName") == "/" + part &&
                (string?)matches[0].Attribute("ContentType") == expected);
        }

        CheckContentType(name, "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml");
        var document = ReadPart(name, MaxXml);
        var w = document.Name.Namespace;
        Require((w == transitional || w == strict) && document.Name == w + "document");
        bool IsHidden(XElement e) => e.Name == w + "vanish" || e.Name == w + "webHidden" || e.Name == w + "specVanish";
        var fileStart = name.LastIndexOf('/') + 1;
        var prefix = name[..fileStart];
        var mainRelationships = prefix + "_rels/" + name[fileStart..] + ".rels";
        if (entries.ContainsKey(mainRelationships))
        {
            var related = ReadPart(mainRelationships, 64 * 1024);
            Require(related.Name == relationships + "Relationships");
            var styleParts = related.Elements(relationships + "Relationship")
                .Select(r => (Relation: r, Type: (string?)r.Attribute("Type") switch
                {
                    "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" or
                    "http://purl.oclc.org/ooxml/officeDocument/relationships/styles" =>
                        "application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml",
                    "http://schemas.microsoft.com/office/2007/relationships/stylesWithEffects" =>
                        "application/vnd.ms-word.stylesWithEffects+xml",
                    _ => null
                })).Where(p => p.Type is not null).ToArray();
            Require(styleParts.Select(p => p.Type).Distinct().Count() == styleParts.Length);
            foreach (var (relationship, type) in styleParts)
            {
                var part = PartName(relationship, prefix);
                CheckContentType(part, type!);
                var styles = ReadPart(part, MaxXml);
                Require(styles.Name == w + "styles");
                // shortcut: don't evaluate the style cascade; a hiding toggle in any style suppresses autofill.
                if (styles.Descendants().Any(IsHidden)) return [];
            }
        }
        var body = document.Elements(w + "body").ToArray();
        Require(body is [_]);
        var blocks = body[0].Elements().Take(MaxParagraphs).ToArray();
        // A complex field can start in one paragraph and emit a result in another.
        if (blocks.Any(block => block.Descendants(w + "fldChar").Any())) return [];
        var paragraphs = new List<string>();
        var remaining = MaxText;
        var source = preview ? blocks.SelectMany(PreviewParagraphs).Take(MaxParagraphs) : blocks.AsEnumerable();
        foreach (var paragraph in source)
        {
            check();
            // Only ordinary body paragraphs and plain runs, not fields, tracked revisions or embedded content.
            if (paragraph.Name != w + "p" || paragraph.Elements().Any(e => e.Name != w + "r" && e.Name != w + "pPr") ||
                preview && HasRevision(paragraph.Elements(w + "pPr").Descendants()))
                continue;
            var line = new StringBuilder();
            var usable = true;
            foreach (var run in paragraph.Elements(w + "r"))
            {
                if (run.Elements(w + "rPr").Elements().Any(e => IsHidden(e) || e.Name == w + "rStyle" || e.Name == w + "rPrChange") ||
                    run.Elements().Any(e => e.Name != w + "rPr" && e.Name != w + "t" && e.Name != w + "tab"))
                { usable = false; break; }
                foreach (var token in run.Elements().Where(e => e.Name != w + "rPr"))
                {
                    if (token.HasElements) throw InvalidWord();
                    var value = token.Name == w + "tab" ? " " : token.Value;
                    if (value.Length > remaining) return preview ? paragraphs.ToArray() : [];
                    remaining -= value.Length;
                    line.Append(value);
                }
            }
            if (usable) paragraphs.Add(line.ToString());
        }
        return paragraphs.ToArray();

        IEnumerable<XElement> PreviewParagraphs(XElement block) => block.Name == w + "tbl"
            ? block.Elements(w + "tr").Where(row => !HasRevision(row.Elements(w + "trPr").Descendants()))
                .SelectMany(row => row.Elements(w + "tc")).Where(cell => !HasRevision(cell.Elements(w + "tcPr").Descendants()))
                .SelectMany(cell => cell.Elements(w + "p"))
            : [block];
        bool HasRevision(IEnumerable<XElement> properties) => properties.Any(e => e.Name.Namespace == w &&
            e.Name.LocalName is "del" or "ins" or "moveFrom" or "moveTo" or "cellDel" or "cellIns" or "cellMerge" or
                "pPrChange" or "trPrChange" or "tcPrChange");
    }

    private static string PartName(XElement relationship, string prefix)
    {
        Require((string?)relationship.Attribute("TargetMode") is null or "Internal");
        var target = (string?)relationship.Attribute("Target") ?? "";
        var name = target.StartsWith('/') ? target[1..] : prefix + target;
        // shortcut: only simple internal part paths; encoded/nonstandard paths can be attached without autofill.
        Require(name.Split('/').All(segment => segment.Length > 0 && segment is not ("." or "..") &&
            segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')));
        return name;
    }

    private static void CheckZipDirectory(ReadOnlySpan<byte> zip, Action check)
    {
        // shortcut: single-disk classic ZIP only; bound actual directory records before ZipArchive allocates them.
        const int endLength = 22, directoryHeader = 46, maxEntries = 1024;
        var end = zip.Length - endLength;
        var earliest = Math.Max(0, end - ushort.MaxValue);
        while (end >= earliest && U32(zip, end) != 0x06054B50) end--;
        Require(end >= earliest && end + endLength + U16(zip, end + 20) == zip.Length &&
            U16(zip, end + 4) == 0 && U16(zip, end + 6) == 0);
        var count = U16(zip, end + 10);
        var size = U32(zip, end + 12);
        var offset = U32(zip, end + 16);
        Require(count is > 0 and <= maxEntries && count == U16(zip, end + 8) &&
            size <= 512 * 1024 && (long)offset + size == end);
        var cursor = (int)offset;
        for (var i = 0; i < count; i++)
        {
            check();
            Require(cursor + directoryHeader <= end && U32(zip, cursor) == 0x02014B50 && U16(zip, cursor + 34) == 0);
            cursor += directoryHeader + U16(zip, cursor + 28) + U16(zip, cursor + 30) + U16(zip, cursor + 32);
        }
        Require(cursor == end);
    }

    private static string[] ReadDoc(Stream input, Action check, bool preview)
    {
        using var root = RootStorage.Open(input, StorageModeFlags.LeaveOpen | StorageModeFlags.StrictValidation);
        using var word = root.TryOpenStream("WordDocument", out var document) ? document! : throw InvalidWord();
        // MS-DOC FibBase, FibRgLw97 and FibRgFcLcb97: only the main story and the CLX.
        var fib = new byte[426];
        word.ReadExactly(fib);
        var flags = U16(fib, 10);
        Require(U16(fib, 0) == 0xA5EC && U16(fib, 2) is 0xC1 or 0xD9 or 0x101 or 0x10C or 0x112 &&
            (flags & 0x8103) == 0 && U16(fib, 32) == 14 && U16(fib, 62) == 22 && U16(fib, 152) >= 34);
        var length = U32(fib, 76);
        if (!preview && length > MaxText) return [];
        var prefixLength = Math.Min(length, MaxText);
        var tableName = (flags & 0x0200) != 0 ? "1Table" : "0Table";
        using var table = root.TryOpenStream(tableName, out var stream) ? stream! : throw InvalidWord();
        var offset = U32(fib, 418);
        var size = U32(fib, 422);
        Require(size is >= 21 and <= 256 * 1024 && (long)offset + size <= table.Length);
        var bytes = new byte[(int)size];
        table.Position = offset;
        table.ReadExactly(bytes);
        var index = 0;
        while (index + 3 <= bytes.Length && bytes[index] == 1) index += 3 + U16(bytes, index + 1);
        Require(index + 5 <= bytes.Length && bytes[index] == 2 && U32(bytes, index + 1) == bytes.Length - index - 5);
        var pieces = bytes.AsSpan(index + 5);
        Require(pieces.Length >= 16 && (pieces.Length - 4) % 12 == 0 && U32(pieces, 0) == 0);
        var count = (pieces.Length - 4) / 12;
        Require(length <= U32(pieces, count * 4));
        var text = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            check();
            var begin = U32(pieces, i * 4);
            var end = U32(pieces, (i + 1) * 4);
            var fc = U32(pieces, (count + 1) * 4 + i * 8 + 2);
            var compressed = (fc & 0x40000000) != 0;
            var start = fc & 0x3FFFFFFF;
            Require(begin < end && end <= int.MaxValue && (fc & 0x80000000) == 0 && (!compressed || start % 2 == 0));
            if (compressed) start /= 2;
            var stride = compressed ? 1 : 2;
            Require(start >= fib.Length && start + ((long)end - begin) * stride <= word.Length);
            if (begin >= prefixLength) continue;
            var part = new byte[(int)(Math.Min(end, prefixLength) - begin) * stride];
            word.Position = start;
            word.ReadExactly(part);
            if (compressed)
                foreach (var b in part) text.Append(b is >= 0x82 and <= 0x9F ? "\u201a\u0192\u201e\u2026\u2020\u2021\u02c6\u2030\u0160\u2039\u0152\u008d\u008e\u008f\u0090\u2018\u2019\u201c\u201d\u2022\u2013\u2014\u02dc\u2122\u0161\u203a\u0153\u009d\u009e\u0178"[b - 0x82] : (char)b);
            else text.Append(Encoding.Unicode.GetString(part));
        }
        // shortcut: binary preview is raw main-story text; it cannot tell which runs Word hides.
        var value = text.ToString();
        if (value.IndexOfAny(['\u0013', '\u0014', '\u0015']) >= 0 || !preview && value.Contains('\a')) return [];
        return (preview ? value.Replace('\a', '\r') : value).Split('\r').SkipLast(1).Take(MaxParagraphs).ToArray();
    }

    private static (string? Sender, string? Title) Suggest(string[] paragraphs)
    {
        var lines = paragraphs.Where(p => p.All(c => !char.IsControl(c) || c == '\t')).Select(p => p.Trim()).ToArray();
        static string? Unique(IEnumerable<string> candidates) =>
            candidates.Take(2).ToArray() is [var value] && value.Length is > 0 and <= 500 && value.Any(char.IsLetter) ? value : null;
        static IEnumerable<string> Labeled(string[] items, string prefix) =>
            items.Where(s => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Select(s => s[prefix.Length..].Trim());
        var explicitTitles = Labeled(lines, "Тема:").Concat(Labeled(lines, "Название:")).ToArray();
        return (Unique(Labeled(lines, "Отправитель:")), Unique(explicitTitles));
    }

    private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static InvalidDataException InvalidWord() => new("Не удалось прочитать текст файла Word.");
    private static void Require(bool condition) { if (!condition) throw InvalidWord(); }
}
