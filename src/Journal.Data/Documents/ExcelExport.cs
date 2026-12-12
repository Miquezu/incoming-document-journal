using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Journal.Contracts;

namespace Journal.Data;

public static class ExcelExport
{
    private const string Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    public static byte[] Create(IReadOnlyList<DocumentRow> rows, JournalKind kind = JournalKind.Incoming)
    {
        if (!Enum.IsDefined(kind)) throw new ApiError(400, "Неизвестный раздел журнала.");
        var tripOrder = kind == JournalKind.TripOrder;
        var order = kind == JournalKind.Order;
        var memo = kind == JournalKind.Memo;
        var outgoing = kind == JournalKind.Outgoing;
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            Text(zip, "[Content_Types].xml", """
                <?xml version="1.0" encoding="UTF-8"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                 <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                 <Default Extension="xml" ContentType="application/xml"/>
                 <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                 <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                </Types>
                """);
            Text(zip, "_rels/.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                 <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);
            Text(zip, "xl/workbook.xml", $"""
                <workbook xmlns="{Ns}" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                 <sheets><sheet name="Журнал" sheetId="1" r:id="rId1"/></sheets>
                </workbook>
                """);
            Text(zip, "xl/_rels/workbook.xml.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                 <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                </Relationships>
                """);
            using var stream = zip.CreateEntry("xl/worksheets/sheet1.xml", CompressionLevel.Fastest).Open();
            using var xml = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
            xml.WriteStartDocument();
            xml.WriteStartElement("worksheet", Ns);
            xml.WriteStartElement("sheetViews", Ns);
            xml.WriteStartElement("sheetView", Ns); xml.WriteAttributeString("workbookViewId", "0");
            xml.WriteStartElement("pane", Ns); xml.WriteAttributeString("ySplit", "1"); xml.WriteAttributeString("topLeftCell", "A2"); xml.WriteAttributeString("state", "frozen"); xml.WriteEndElement();
            xml.WriteEndElement(); xml.WriteEndElement();
            xml.WriteStartElement("sheetData", Ns);
            WriteRow(xml, 1, tripOrder
                ? ["Год", "№ приказа", "Дата приказа", "Название", "Командируемый", "Поездка с", "Поездка по", "Город", "Организация", "Архив", "ID"]
                : order
                ? ["Год", "№ регистрации", "Дата регистрации", "Тема приказа", "Разработчик", "Архив", "ID"]
                : memo
                ? ["Год", "№ регистрации", "Дата регистрации", "Тип", "Автор", "Кому передана", "Получатели платежа", "Общая сумма, руб.", "Тема", "Архив", "ID"]
                : outgoing
                ? ["Год", "№ регистрации", "Дата", "Код номенклатуры", "ФИО исполнителя", "Кому", "Тема",
                    "Содержание (1)", "Содержание (2)", "Содержание (3)", "Содержание (4)", "Сотрудники / передача (1)",
                    "Сотрудники / передача (2)", "Сотрудники / передача (3)", "Сотрудники / передача (4)", "Архив", "ID"]
                : ["Год", "№ регистрации", "Дата регистрации", "Дата входящего", "№ входящего", "Отправитель", "Название",
                "Содержание (1)", "Содержание (2)", "Содержание (3)", "Содержание (4)", "Сотрудники / передача (1)",
                "Сотрудники / передача (2)", "Сотрудники / передача (3)", "Сотрудники / передача (4)", "Архив", "ID"]);
            var index = 2;
            foreach (var row in rows)
            {
                if (tripOrder)
                {
                    WriteRow(xml, index++, [row.Year.ToString(CultureInfo.InvariantCulture), row.DisplayNumber, row.RegistrationDate.ToString("dd.MM.yyyy"),
                        row.Title, row.TripEmployee, row.TripFrom?.ToString("dd.MM.yyyy") ?? "", row.TripTo?.ToString("dd.MM.yyyy") ?? "",
                        row.TripCity, row.TripOrganization, row.IsArchived ? "Да" : "Нет", row.Id.ToString()]);
                    continue;
                }
                if (order)
                {
                    WriteRow(xml, index++, [row.Year.ToString(CultureInfo.InvariantCulture), row.DisplayNumber, row.RegistrationDate.ToString("dd.MM.yyyy"),
                        row.Title, row.Developer, row.IsArchived ? "Да" : "Нет", row.Id.ToString()]);
                    continue;
                }
                if (memo)
                {
                    WriteRow(xml, index++, [row.Year.ToString(CultureInfo.InvariantCulture), row.DisplayNumber, row.RegistrationDate.ToString("dd.MM.yyyy"),
                        row.MemoTypeName, row.Author, row.TransferredTo, row.PaymentRecipient, row.AmountRubles, row.Title,
                        row.IsArchived ? "Да" : "Нет", row.Id.ToString()]);
                    continue;
                }
                var chunks = CellChunks(row.Content);
                var employees = CellChunks(row.Employees);
                WriteRow(xml, index++, [row.Year.ToString(CultureInfo.InvariantCulture), row.DisplayNumber,
                    row.RegistrationDate.ToString("dd.MM.yyyy"), outgoing ? row.NomenclatureCode : row.IncomingDate?.ToString("dd.MM.yyyy") ?? "", outgoing ? row.Executor : row.IncomingNumber,
                    outgoing ? row.Recipient : row.Sender, row.Title, chunks[0], chunks[1], chunks[2], chunks[3], employees[0], employees[1], employees[2], employees[3],
                    row.IsArchived ? "Да" : "Нет", row.Id.ToString()]);
            }
            xml.WriteEndElement();
            xml.WriteStartElement("autoFilter", Ns); xml.WriteAttributeString("ref", $"A1:{(tripOrder ? "K" : order ? "G" : memo ? "K" : "Q")}{rows.Count + 1}"); xml.WriteEndElement();
            xml.WriteEndElement(); xml.WriteEndDocument();
        }
        return output.ToArray();
    }

    private static string[] CellChunks(string content)
    {
        var chunks = new string[4];
        var offset = 0;
        for (var i = 0; i < chunks.Length; i++)
        {
            var length = Math.Min(32766, content.Length - offset);
            if (length > 0 && char.IsHighSurrogate(content[offset + length - 1])) length--;
            chunks[i] = content.Substring(offset, length);
            offset += length;
        }
        if (offset != content.Length) throw new ApiError(422, "Содержание или список сотрудников слишком длинны для четырёх колонок Excel.");
        return chunks;
    }

    private static void WriteRow(XmlWriter xml, int index, string[] values)
    {
        xml.WriteStartElement("row", Ns); xml.WriteAttributeString("r", index.ToString(CultureInfo.InvariantCulture));
        foreach (var value in values)
        {
            xml.WriteStartElement("c", Ns); xml.WriteAttributeString("t", "inlineStr");
            xml.WriteStartElement("is", Ns); xml.WriteStartElement("t", Ns);
            xml.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
            var safe = new StringBuilder(value.Length);
            foreach (var rune in value.EnumerateRunes())
                if (rune.Value is 9 or 10 or 13 or >= 0x20 and <= 0xD7FF or >= 0xE000 and <= 0xFFFD or >= 0x10000 and <= 0x10FFFF)
                    safe.Append(rune.ToString());
            // Escape the leading underscore only, including overlapping literals and _x005F_ itself.
            xml.WriteString(Regex.Replace(safe.ToString(), "_(?=x[0-9A-Fa-f]{4}_)", "_x005F_"));
            xml.WriteEndElement(); xml.WriteEndElement(); xml.WriteEndElement();
        }
        xml.WriteEndElement();
    }

    private static void Text(ZipArchive zip, string path, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
        writer.Write(text);
    }
}
