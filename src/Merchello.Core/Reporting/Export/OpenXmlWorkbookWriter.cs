using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Merchello.Core.Reporting.Export;

/// <summary>
/// Dependency-free, standards-compliant OpenXML (.xlsx) workbook writer built on BCL ZipArchive + XmlWriter.
/// Uses inline strings (no shared string table buffering) and sanitizes formula-injection prefixes on text cells.
/// </summary>
internal static class OpenXmlWorkbookWriter
{
    private const string ContentTypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const string PackageRelsNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string OfficeDocRelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string SpreadsheetMainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    private static readonly char[] FormulaStartChars = ['=', '+', '-', '@', '\t', '\r', '\n'];
    private static readonly char[] InvalidSheetNameChars = [':', '\\', '/', '?', '*', '[', ']'];

    public static void WriteWorkbook(Stream targetStream, IReadOnlyList<OpenXmlWorksheetData> sheets)
    {
        if (sheets.Count == 0)
        {
            throw new ArgumentException("At least one worksheet is required.", nameof(sheets));
        }

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sanitizedSheets = new List<(string Name, OpenXmlWorksheetData Data)>(sheets.Count);
        foreach (var sheet in sheets)
        {
            sanitizedSheets.Add((MakeUniqueSheetName(sheet.Name, usedNames), sheet));
        }

        using var archive = new ZipArchive(targetStream, ZipArchiveMode.Create, leaveOpen: true);

        WriteContentTypes(archive, sanitizedSheets.Count);
        WriteRootRelationships(archive);
        WriteWorkbookXml(archive, sanitizedSheets);
        WriteWorkbookRelationships(archive, sanitizedSheets.Count);
        WriteStylesXml(archive);

        for (var i = 0; i < sanitizedSheets.Count; i++)
        {
            WriteWorksheetXml(archive, i + 1, sanitizedSheets[i].Data);
        }
    }

    private static XmlWriter CreateXmlWriter(Stream stream)
        => XmlWriter.Create(stream, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = false,
            CloseOutput = false
        });

    private static void WriteContentTypes(ZipArchive archive, int sheetCount)
    {
        var entry = archive.CreateEntry("[Content_Types].xml", CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = CreateXmlWriter(stream);

        writer.WriteStartDocument(standalone: true);
        writer.WriteStartElement("Types", ContentTypesNs);

        WriteDefaultContentType(writer, "rels", "application/vnd.openxmlformats-package.relationships+xml");
        WriteDefaultContentType(writer, "xml", "application/xml");

        WriteOverrideContentType(writer, "/xl/workbook.xml",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
        WriteOverrideContentType(writer, "/xl/styles.xml",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml");

        for (var i = 1; i <= sheetCount; i++)
        {
            WriteOverrideContentType(writer, $"/xl/worksheets/sheet{i}.xml",
                "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
        }

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteDefaultContentType(XmlWriter writer, string extension, string contentType)
    {
        writer.WriteStartElement("Default");
        writer.WriteAttributeString("Extension", extension);
        writer.WriteAttributeString("ContentType", contentType);
        writer.WriteEndElement();
    }

    private static void WriteOverrideContentType(XmlWriter writer, string partName, string contentType)
    {
        writer.WriteStartElement("Override");
        writer.WriteAttributeString("PartName", partName);
        writer.WriteAttributeString("ContentType", contentType);
        writer.WriteEndElement();
    }

    private static void WriteRootRelationships(ZipArchive archive)
    {
        var entry = archive.CreateEntry("_rels/.rels", CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = CreateXmlWriter(stream);

        writer.WriteStartDocument(standalone: true);
        writer.WriteStartElement("Relationships", PackageRelsNs);
        writer.WriteStartElement("Relationship");
        writer.WriteAttributeString("Id", "rId1");
        writer.WriteAttributeString("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument");
        writer.WriteAttributeString("Target", "xl/workbook.xml");
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteWorkbookXml(ZipArchive archive, List<(string Name, OpenXmlWorksheetData Data)> sheets)
    {
        var entry = archive.CreateEntry("xl/workbook.xml", CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = CreateXmlWriter(stream);

        writer.WriteStartDocument(standalone: true);
        writer.WriteStartElement("workbook", SpreadsheetMainNs);
        writer.WriteAttributeString("xmlns", "r", null, OfficeDocRelNs);

        writer.WriteStartElement("sheets");
        for (var i = 0; i < sheets.Count; i++)
        {
            writer.WriteStartElement("sheet");
            writer.WriteAttributeString("name", sheets[i].Name);
            writer.WriteAttributeString("sheetId", (i + 1).ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("id", OfficeDocRelNs, $"rId{i + 1}");
            writer.WriteEndElement();
        }
        writer.WriteEndElement();

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteWorkbookRelationships(ZipArchive archive, int sheetCount)
    {
        var entry = archive.CreateEntry("xl/_rels/workbook.xml.rels", CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = CreateXmlWriter(stream);

        writer.WriteStartDocument(standalone: true);
        writer.WriteStartElement("Relationships", PackageRelsNs);

        for (var i = 1; i <= sheetCount; i++)
        {
            writer.WriteStartElement("Relationship");
            writer.WriteAttributeString("Id", $"rId{i}");
            writer.WriteAttributeString("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet");
            writer.WriteAttributeString("Target", $"worksheets/sheet{i}.xml");
            writer.WriteEndElement();
        }

        writer.WriteStartElement("Relationship");
        writer.WriteAttributeString("Id", $"rId{sheetCount + 1}");
        writer.WriteAttributeString("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles");
        writer.WriteAttributeString("Target", "styles.xml");
        writer.WriteEndElement();

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteStylesXml(ZipArchive archive)
    {
        var entry = archive.CreateEntry("xl/styles.xml", CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = CreateXmlWriter(stream);

        writer.WriteStartDocument(standalone: true);
        writer.WriteStartElement("styleSheet", SpreadsheetMainNs);

        // Custom number formats
        writer.WriteStartElement("numFmts");
        writer.WriteAttributeString("count", "4");
        WriteNumFmt(writer, 164, "#,##0.00");
        WriteNumFmt(writer, 165, "#,##0");
        WriteNumFmt(writer, 166, "0.00\"%\"");
        WriteNumFmt(writer, 167, "0.0000");
        writer.WriteEndElement();

        // Fonts: 0=regular, 1=bold
        writer.WriteStartElement("fonts");
        writer.WriteAttributeString("count", "2");
        WriteFont(writer, bold: false);
        WriteFont(writer, bold: true);
        writer.WriteEndElement();

        // Fills: 0=none, 1=gray125 (required by OOXML spec), 2=header tint, 3=total tint
        writer.WriteStartElement("fills");
        writer.WriteAttributeString("count", "4");
        WritePatternFill(writer, "none", null);
        WritePatternFill(writer, "gray125", null);
        WritePatternFill(writer, "solid", "FFEEF2F7");
        WritePatternFill(writer, "solid", "FFF8FAFC");
        writer.WriteEndElement();

        // Borders: 0=none, 1=header bottom, 2=total top+bottom
        writer.WriteStartElement("borders");
        writer.WriteAttributeString("count", "3");
        WriteBorder(writer, topColor: null, bottomColor: null);
        WriteBorder(writer, topColor: null, bottomColor: "FFCBD5E1");
        WriteBorder(writer, topColor: "FF94A3B8", bottomColor: "FF94A3B8");
        writer.WriteEndElement();

        writer.WriteStartElement("cellStyleXfs");
        writer.WriteAttributeString("count", "1");
        WriteXf(writer, 0, 0, 0, 0, applyNumberFormat: false);
        writer.WriteEndElement();

        // Cell formats (indices match ResolveStyleIndex)
        // 0: text, 1: header, 2: currency, 3: integer, 4: percent, 5: decimal4
        // 6: total text, 7: total currency, 8: total integer, 9: total percent, 10: total decimal4
        writer.WriteStartElement("cellXfs");
        writer.WriteAttributeString("count", "11");
        WriteXf(writer, 0, 0, 0, 0, applyNumberFormat: false);
        WriteXf(writer, 0, 1, 2, 1, applyNumberFormat: false);
        WriteXf(writer, 164, 0, 0, 0, applyNumberFormat: true);
        WriteXf(writer, 165, 0, 0, 0, applyNumberFormat: true);
        WriteXf(writer, 166, 0, 0, 0, applyNumberFormat: true);
        WriteXf(writer, 167, 0, 0, 0, applyNumberFormat: true);
        WriteXf(writer, 0, 1, 3, 2, applyNumberFormat: false);
        WriteXf(writer, 164, 1, 3, 2, applyNumberFormat: true);
        WriteXf(writer, 165, 1, 3, 2, applyNumberFormat: true);
        WriteXf(writer, 166, 1, 3, 2, applyNumberFormat: true);
        WriteXf(writer, 167, 1, 3, 2, applyNumberFormat: true);
        writer.WriteEndElement();

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteNumFmt(XmlWriter writer, int id, string formatCode)
    {
        writer.WriteStartElement("numFmt");
        writer.WriteAttributeString("numFmtId", id.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("formatCode", formatCode);
        writer.WriteEndElement();
    }

    private static void WriteFont(XmlWriter writer, bool bold)
    {
        writer.WriteStartElement("font");
        if (bold)
        {
            writer.WriteElementString("b", string.Empty);
        }
        writer.WriteStartElement("sz");
        writer.WriteAttributeString("val", "11");
        writer.WriteEndElement();
        writer.WriteStartElement("name");
        writer.WriteAttributeString("val", "Calibri");
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WritePatternFill(XmlWriter writer, string patternType, string? rgb)
    {
        writer.WriteStartElement("fill");
        writer.WriteStartElement("patternFill");
        writer.WriteAttributeString("patternType", patternType);
        if (rgb != null)
        {
            writer.WriteStartElement("fgColor");
            writer.WriteAttributeString("rgb", rgb);
            writer.WriteEndElement();
            writer.WriteStartElement("bgColor");
            writer.WriteAttributeString("indexed", "64");
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WriteBorder(XmlWriter writer, string? topColor, string? bottomColor)
    {
        writer.WriteStartElement("border");
        writer.WriteElementString("left", string.Empty);
        writer.WriteElementString("right", string.Empty);

        writer.WriteStartElement("top");
        if (topColor != null)
        {
            writer.WriteAttributeString("style", "thin");
            writer.WriteStartElement("color");
            writer.WriteAttributeString("rgb", topColor);
            writer.WriteEndElement();
        }
        writer.WriteEndElement();

        writer.WriteStartElement("bottom");
        if (bottomColor != null)
        {
            writer.WriteAttributeString("style", "thin");
            writer.WriteStartElement("color");
            writer.WriteAttributeString("rgb", bottomColor);
            writer.WriteEndElement();
        }
        writer.WriteEndElement();

        writer.WriteElementString("diagonal", string.Empty);
        writer.WriteEndElement();
    }

    private static void WriteXf(XmlWriter writer, int numFmtId, int fontId, int fillId, int borderId, bool applyNumberFormat)
    {
        writer.WriteStartElement("xf");
        writer.WriteAttributeString("numFmtId", numFmtId.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("fontId", fontId.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("fillId", fillId.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("borderId", borderId.ToString(CultureInfo.InvariantCulture));
        if (applyNumberFormat)
        {
            writer.WriteAttributeString("applyNumberFormat", "1");
        }
        if (fontId > 0)
        {
            writer.WriteAttributeString("applyFont", "1");
        }
        if (fillId > 0)
        {
            writer.WriteAttributeString("applyFill", "1");
        }
        if (borderId > 0)
        {
            writer.WriteAttributeString("applyBorder", "1");
        }
        writer.WriteEndElement();
    }

    private static void WriteWorksheetXml(ZipArchive archive, int sheetIndex, OpenXmlWorksheetData sheet)
    {
        var entry = archive.CreateEntry($"xl/worksheets/sheet{sheetIndex}.xml", CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = CreateXmlWriter(stream);

        var colWidths = ComputeColumnWidths(sheet);

        writer.WriteStartDocument(standalone: true);
        writer.WriteStartElement("worksheet", SpreadsheetMainNs);

        // Freeze top header row
        writer.WriteStartElement("sheetViews");
        writer.WriteStartElement("sheetView");
        writer.WriteAttributeString("workbookViewId", "0");
        writer.WriteStartElement("pane");
        writer.WriteAttributeString("ySplit", "1");
        writer.WriteAttributeString("topLeftCell", "A2");
        writer.WriteAttributeString("activePane", "bottomLeft");
        writer.WriteAttributeString("state", "frozen");
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndElement();

        if (colWidths.Length > 0)
        {
            writer.WriteStartElement("cols");
            for (var col = 0; col < colWidths.Length; col++)
            {
                var idx = (col + 1).ToString(CultureInfo.InvariantCulture);
                writer.WriteStartElement("col");
                writer.WriteAttributeString("min", idx);
                writer.WriteAttributeString("max", idx);
                writer.WriteAttributeString("width", colWidths[col].ToString("0.0", CultureInfo.InvariantCulture));
                writer.WriteAttributeString("customWidth", "1");
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
        }

        writer.WriteStartElement("sheetData");

        // Header row (row 1)
        writer.WriteStartElement("row");
        writer.WriteAttributeString("r", "1");
        for (var col = 0; col < sheet.Headers.Count; col++)
        {
            WriteInlineStringCell(writer, GetColumnLetter(col) + "1", sheet.Headers[col], styleIndex: 1);
        }
        writer.WriteEndElement();

        // Data rows
        for (var rowIdx = 0; rowIdx < sheet.Rows.Count; rowIdx++)
        {
            var excelRowNum = (rowIdx + 2).ToString(CultureInfo.InvariantCulture);
            var row = sheet.Rows[rowIdx];

            writer.WriteStartElement("row");
            writer.WriteAttributeString("r", excelRowNum);

            for (var col = 0; col < row.Count; col++)
            {
                var cellRef = GetColumnLetter(col) + excelRowNum;
                var cell = row[col];
                var styleIndex = ResolveStyleIndex(cell);

                if (cell.NumericValue.HasValue)
                {
                    writer.WriteStartElement("c");
                    writer.WriteAttributeString("r", cellRef);
                    if (styleIndex > 0)
                    {
                        writer.WriteAttributeString("s", styleIndex.ToString(CultureInfo.InvariantCulture));
                    }
                    writer.WriteElementString("v", cell.NumericValue.Value.ToString(CultureInfo.InvariantCulture));
                    writer.WriteEndElement();
                }
                else
                {
                    WriteInlineStringCell(writer, cellRef, cell.TextValue ?? string.Empty, styleIndex);
                }
            }

            writer.WriteEndElement();
        }

        writer.WriteEndElement(); // sheetData
        writer.WriteEndElement(); // worksheet
        writer.WriteEndDocument();
    }

    private static void WriteInlineStringCell(XmlWriter writer, string cellRef, string rawValue, int styleIndex)
    {
        var sanitized = SanitizeExcelText(rawValue);
        writer.WriteStartElement("c");
        writer.WriteAttributeString("r", cellRef);
        writer.WriteAttributeString("t", "inlineStr");
        if (styleIndex > 0)
        {
            writer.WriteAttributeString("s", styleIndex.ToString(CultureInfo.InvariantCulture));
        }
        writer.WriteStartElement("is");
        writer.WriteStartElement("t");
        if (sanitized.Length > 0 && (char.IsWhiteSpace(sanitized[0]) || char.IsWhiteSpace(sanitized[^1])))
        {
            writer.WriteAttributeString("xml", "space", null, "preserve");
        }
        writer.WriteString(sanitized);
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static int ResolveStyleIndex(OpenXmlCellValue cell)
    {
        return (cell.Kind, cell.IsTotalRow) switch
        {
            (OpenXmlCellKind.Currency, false) => 2,
            (OpenXmlCellKind.Integer, false) => 3,
            (OpenXmlCellKind.Percentage, false) => 4,
            (OpenXmlCellKind.Decimal, false) => 5,
            (OpenXmlCellKind.Text or OpenXmlCellKind.Date, true) => 6,
            (OpenXmlCellKind.Currency, true) => 7,
            (OpenXmlCellKind.Integer, true) => 8,
            (OpenXmlCellKind.Percentage, true) => 9,
            (OpenXmlCellKind.Decimal, true) => 10,
            _ => 0
        };
    }

    private static double[] ComputeColumnWidths(OpenXmlWorksheetData sheet)
    {
        var colCount = sheet.Headers.Count;
        var widths = new double[colCount];
        for (var i = 0; i < colCount; i++)
        {
            widths[i] = Math.Max(10, sheet.Headers[i].Length + 3);
        }

        var sampleRows = Math.Min(sheet.Rows.Count, 200);
        for (var r = 0; r < sampleRows; r++)
        {
            var row = sheet.Rows[r];
            for (var c = 0; c < Math.Min(colCount, row.Count); c++)
            {
                var cell = row[c];
                var len = cell.NumericValue.HasValue
                    ? cell.NumericValue.Value.ToString("N2", CultureInfo.InvariantCulture).Length + 2
                    : (cell.TextValue?.Length ?? 0) + 2;
                if (len > widths[c])
                {
                    widths[c] = Math.Min(48, len);
                }
            }
        }

        return widths;
    }

    private static string GetColumnLetter(int zeroBasedIndex)
    {
        var sb = new StringBuilder(3);
        var current = zeroBasedIndex;
        while (current >= 0)
        {
            sb.Insert(0, (char)('A' + (current % 26)));
            current = (current / 26) - 1;
        }
        return sb.ToString();
    }

    private static string SanitizeExcelText(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length + 1);
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsHighSurrogate(ch))
            {
                // Preserve valid UTF-16 surrogate pairs (XML 1.0 supplementary chars U+10000..U+10FFFF)
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    sb.Append(ch);
                    sb.Append(value[i + 1]);
                    i++;
                }
                continue;
            }

            if (char.IsLowSurrogate(ch))
            {
                // Drop malformed lone low surrogates
                continue;
            }

            // Strip illegal XML 1.0 control characters
            if (ch == '\t' || ch == '\n' || ch == '\r' || (ch >= 0x20 && ch <= 0xD7FF) || (ch >= 0xE000 && ch <= 0xFFFD))
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString();
        if (cleaned.Length > 0)
        {
            var trimmedStart = cleaned.AsSpan().TrimStart();
            if (FormulaStartChars.Contains(cleaned[0]) ||
                (trimmedStart.Length > 0 && FormulaStartChars.Contains(trimmedStart[0])))
            {
                return "'" + cleaned;
            }
        }

        return cleaned;
    }

    private static string MakeUniqueSheetName(string rawName, HashSet<string> usedNames)
    {
        var cleaned = string.IsNullOrWhiteSpace(rawName) ? "Report" : rawName.Trim();
        foreach (var invalid in InvalidSheetNameChars)
        {
            cleaned = cleaned.Replace(invalid, ' ');
        }

        cleaned = cleaned.Trim('\'').Trim();
        if (cleaned.Length == 0)
        {
            cleaned = "Report";
        }

        if (cleaned.Length > 31)
        {
            cleaned = cleaned[..31].Trim();
        }

        var candidate = cleaned;
        var suffix = 2;
        while (!usedNames.Add(candidate))
        {
            var suffixText = $" {suffix++}";
            var maxBaseLen = Math.Max(1, 31 - suffixText.Length);
            candidate = (cleaned.Length > maxBaseLen ? cleaned[..maxBaseLen] : cleaned) + suffixText;
        }

        return candidate;
    }
}
