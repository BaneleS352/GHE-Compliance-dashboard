using System.IO.Compression;
using System.Text;
using Backend.Contracts;

namespace Backend.Services;

/// <summary>
/// Minimal OOXML (XLSX) writer for bounded report exports. Produces a single
/// worksheet with a header row and typed cells, without adding a spreadsheet
/// dependency. The 5,000-row cap is enforced by the caller.
/// </summary>
public static class ExcelExportService
{
    public static byte[] BuildDeclarationWorkbook(IReadOnlyList<ReportListRow> rows)
    {
        var columns = new[]
        {
            "Declaration ID", "Employee", "Department", "Type",
            "Counterparty", "Value", "Event Date", "Submitted Date", "Status",
        };

        var sheetXml = new StringBuilder();
        sheetXml.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sheetXml.Append("""<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""");
        sheetXml.Append("<cols>");
        for (var index = 0; index < columns.Length; index++)
        {
            sheetXml.Append($"""<col min="{index + 1}" max="{index + 1}" width="18" customWidth="1"/>""");
        }

        sheetXml.Append("</cols>");
        sheetXml.Append($"<sheetData>{RowXml(1, columns.Select(XmlCell))}");
        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var row = rows[rowIndex];
            sheetXml.Append(RowXml(rowIndex + 2,
            [
                XmlCell(row.Id),
                XmlCell(row.Employee),
                XmlCell(row.Department),
                XmlCell(row.Type),
                XmlCell(row.Counterparty),
                NumberXmlCell(row.Value),
                XmlCell(row.EventDate),
                XmlCell(row.SubmittedDate),
                XmlCell(row.Status),
            ]));
        }

        sheetXml.Append("</sheetData></worksheet>");

        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(archive, "[Content_Types].xml",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""" +
                """<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">""" +
                """<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>""" +
                """<Default Extension="xml" ContentType="application/xml"/>""" +
                """<Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>""" +
                """<Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>""" +
                """</Types>""");
            WriteEntry(archive, "_rels/.rels",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""" +
                """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""" +
                """<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>""" +
                """</Relationships>""");
            WriteEntry(archive, "xl/workbook.xml",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""" +
                """<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">""" +
                """<sheets><sheet name="Declarations" sheetId="1" r:id="rId1"/></sheets></workbook>""");
            WriteEntry(archive, "xl/_rels/workbook.xml.rels",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""" +
                """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""" +
                """<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>""" +
                """</Relationships>""");
            WriteEntry(archive, "xl/worksheets/sheet1.xml", sheetXml.ToString());
        }

        return buffer.ToArray();
    }

    private static void WriteEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string RowXml(int number, IEnumerable<string> cells) =>
        $"""<row r="{number}">{string.Concat(cells.Select((cell, index) => $"<c r=\"{ColumnLetter(index + 1)}{number}\"{CellAttributes(cell)}>{cell}</c>"))}</row>""";

    private static string CellAttributes(string cell) =>
        cell.StartsWith('n') ? " t=\"n\"" : " t=\"inlineStr\"";

    private static string XmlCell(string value) =>
        $"""<is><t>{System.Security.SecurityElement.Escape(value ?? "")}</t></is>""";

    private static string NumberXmlCell(decimal value) =>
        $"n{value.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    private static string ColumnLetter(int index)
    {
        var letter = string.Empty;
        while (index > 0)
        {
            index--;
            letter = (char)('A' + index % 26) + letter;
            index /= 26;
        }

        return letter;
    }
}
