using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace IPC.Gateway.WebHost;

internal static partial class GatewayAiFileRenderer
{
    private const string ExcelTimestampFormat = "yyyy-mm-dd hh:mm:ss.000";
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Types = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace C = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace D = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
    private static readonly XmlWriterSettings XmlSettings = new()
    {
        Encoding = new UTF8Encoding(false), CloseOutput = true, NewLineHandling = NewLineHandling.Entitize
    };

    private static void Part(ZipArchive zip, string path, XElement root)
    {
        using var xml = XmlWriter.Create(zip.CreateEntry(path, CompressionLevel.Fastest).Open(), XmlSettings);
        root.WriteTo(xml);
    }

    private static XElement Relation(int id, string kind, string target) => new(Rel + "Relationship",
        new XAttribute("Id", $"rId{id}"), new XAttribute("Type", $"{R}/{kind}"), new XAttribute("Target", target));
    private static XElement Override(string path, string type) => new(Types + "Override", new XAttribute("PartName", "/" + path),
        new XAttribute("ContentType", $"application/vnd.openxmlformats-officedocument.{type}+xml"));

    private static void WriteWorkbook(AiFileDocument document, Stream output, CancellationToken ct)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, true);
        var types = new XElement(Types + "Types",
            new XElement(Types + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(Types + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            Override("xl/workbook.xml", "spreadsheetml.sheet.main"), Override("xl/styles.xml", "spreadsheetml.styles"));
        Part(zip, "_rels/.rels", new XElement(Rel + "Relationships", Relation(1, "officeDocument", "xl/workbook.xml")));
        var sheets = new XElement(S + "sheets");
        var workbookRels = new XElement(Rel + "Relationships");
        var names = new List<string>();
        int AddSheet(string requested)
        {
            var name = SheetName(requested, names);
            names.Add(name);
            int n = names.Count;
            sheets.Add(new XElement(S + "sheet", new XAttribute("name", name), new XAttribute("sheetId", n), new XAttribute(R + "id", $"rId{n}")));
            workbookRels.Add(Relation(n, "worksheet", $"worksheets/sheet{n}.xml"));
            types.Add(Override($"xl/worksheets/sheet{n}.xml", "spreadsheetml.worksheet"));
            return n;
        }
        foreach (var sheet in document.Sheets)
        {
            int n = AddSheet(sheet.Name);
            var sheetCharts = document.Charts.Where(c => c.Sheet == n - 1).ToArray();
            var chartColumns = sheetCharts.SelectMany(c => c.Values).ToHashSet();
            var timeColumns = sheetCharts.SelectMany(c => c.TimeColumns ?? []).ToHashSet();
            WriteWorksheet(zip, n, sheet, chartColumns, timeColumns, ct);
        }
        if (document.Charts.Count != 0)
        {
            int n = AddSheet(document.Sheets.Any(s => s.Name.Any(ch => ch >= '\u3400')) ? "图表" : "Charts");
            Part(zip, $"xl/worksheets/sheet{n}.xml", new XElement(S + "worksheet", new XAttribute(XNamespace.Xmlns + "r", R),
                new XElement(S + "sheetData"), new XElement(S + "drawing", new XAttribute(R + "id", "rId1"))));
            Part(zip, $"xl/worksheets/_rels/sheet{n}.xml.rels", new XElement(Rel + "Relationships", Relation(1, "drawing", "../drawings/drawing1.xml")));
            var drawing = new XElement(D + "wsDr", new XAttribute(XNamespace.Xmlns + "xdr", D), new XAttribute(XNamespace.Xmlns + "a", A));
            var drawingRels = new XElement(Rel + "Relationships");
            types.Add(Override("xl/drawings/drawing1.xml", "drawing"));
            for (var index = 0; index < document.Charts.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var chart = document.Charts[index];
                int id = index + 1;
                drawing.Add(ChartAnchor(id));
                drawingRels.Add(Relation(id, "chart", $"../charts/chart{id}.xml"));
                types.Add(Override($"xl/charts/chart{id}.xml", "drawingml.chart"));
                Part(zip, $"xl/charts/chart{id}.xml", BuildChart(chart, document.Sheets[chart.Sheet], names[chart.Sheet], ct));
            }
            Part(zip, "xl/drawings/drawing1.xml", drawing);
            Part(zip, "xl/drawings/_rels/drawing1.xml.rels", drawingRels);
        }
        workbookRels.Add(Relation(names.Count + 1, "styles", "styles.xml"));
        Part(zip, "xl/styles.xml", XElement.Parse($$"""
            <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <numFmts count="1"><numFmt numFmtId="164" formatCode="{{ExcelTimestampFormat}}"/></numFmts>
              <fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><color rgb="FFFFFFFF"/><name val="Calibri"/></font></fonts>
              <fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF345574"/><bgColor indexed="64"/></patternFill></fill></fills>
              <borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>
              <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
              <cellXfs count="3"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1"/><xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/></cellXfs>
              <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
            </styleSheet>
            """));
        Part(zip, "xl/workbook.xml", new XElement(S + "workbook", new XAttribute(XNamespace.Xmlns + "r", R), sheets));
        Part(zip, "xl/_rels/workbook.xml.rels", workbookRels);
        Part(zip, "[Content_Types].xml", types);
    }

    internal static string SheetName(string requested, List<string> existing)
    {
        var clean = string.Concat((requested ?? "").Select(c => char.IsControl(c) || "[]:*?/\\".Contains(c) ? '_' : c)).Trim().Trim('\'');
        if (string.IsNullOrWhiteSpace(clean) || clean.Equals("History", StringComparison.OrdinalIgnoreCase)) clean = "Data";
        for (int i = 1; ; i++)
        {
            string suffix = i == 1 ? "" : $" ({i})";
            int length = Math.Min(clean.Length, 31 - suffix.Length);
            if (char.IsHighSurrogate(clean[length - 1])) length--;
            string name = clean[..length].TrimEnd('\'') + suffix;
            if (!existing.Contains(name, StringComparer.OrdinalIgnoreCase)) return name;
        }
    }

    internal static string Column(int zeroBased)
    {
        string letters = "";
        for (int n = zeroBased + 1; n > 0; n = (n - 1) / 26) letters = (char)('A' + (n - 1) % 26) + letters;
        return letters;
    }

    private static void WriteWorksheet(ZipArchive zip, int id, AiFileSheet sheet, HashSet<int> chartColumns,
        HashSet<int> timeColumns, CancellationToken ct)
    {
        using var w = XmlWriter.Create(zip.CreateEntry($"xl/worksheets/sheet{id}.xml", CompressionLevel.Fastest).Open(), XmlSettings);
        w.WriteStartElement("worksheet", S.NamespaceName);
        new XElement(S + "sheetViews", new XElement(S + "sheetView", new XAttribute("workbookViewId", "0"),
            new XElement(S + "pane", new XAttribute("ySplit", 1), new XAttribute("topLeftCell", "A2"),
                new XAttribute("activePane", "bottomLeft"), new XAttribute("state", "frozen")))).WriteTo(w);
        var letters = Enumerable.Range(0, sheet.Headers.Count).Select(Column).ToArray();
        new XElement(S + "cols", sheet.Headers.Select((h, i) => new XElement(S + "col", new XAttribute("min", i + 1),
            new XAttribute("max", i + 1), new XAttribute("width", Math.Clamp(Math.Max(h.Length * 2,
                sheet.Rows.Take(32).Select(r => Text(r[i]).Length).DefaultIfEmpty().Max()) + 2, timeColumns.Contains(i) ? 25 : 14, 56)),
            new XAttribute("customWidth", "1")))).WriteTo(w);
        w.WriteStartElement("sheetData", S.NamespaceName);
        int rowIndex = 0;
        void Row(IReadOnlyList<object?> row)
        {
            ct.ThrowIfCancellationRequested();
            string rowNumber = (++rowIndex).ToString(Invariant);
            w.WriteStartElement("row", S.NamespaceName);
            w.WriteAttributeString("r", rowNumber);
            for (int col = 0; col < row.Count; col++)
            {
                var value = row[col];
                if (value is null or JsonElement { ValueKind: JsonValueKind.Null }) continue;
                string text = Text(value);
                if (text.Length > 32767) throw new InvalidDataException("An Excel cell exceeds the 32,767 character limit.");
                w.WriteStartElement("c", S.NamespaceName);
                w.WriteAttributeString("r", letters[col] + rowNumber);
                if (rowIndex == 1) w.WriteAttributeString("s", "1");
                else if (timeColumns.Contains(col)) w.WriteAttributeString("s", "2");
                if (NumericCell(value, text) || (chartColumns.Contains(col) || timeColumns.Contains(col)) && Number(value) != null)
                    w.WriteElementString("v", S.NamespaceName, text);
                else if (value is bool or JsonElement { ValueKind: JsonValueKind.True or JsonValueKind.False })
                {
                    w.WriteAttributeString("t", "b");
                    w.WriteElementString("v", S.NamespaceName, bool.Parse(text) ? "1" : "0");
                }
                else
                {
                    w.WriteAttributeString("t", "inlineStr");
                    w.WriteStartElement("is", S.NamespaceName);
                    w.WriteStartElement("t", S.NamespaceName);
                    w.WriteAttributeString("xml", "space", XNamespace.Xml.NamespaceName, "preserve");
                    w.WriteString(SpreadsheetText(text));
                    w.WriteEndElement();
                    w.WriteEndElement();
                }
                w.WriteEndElement();
            }
            w.WriteEndElement();
        }
        Row(sheet.Headers);
        foreach (var row in sheet.Rows) Row(row);
        w.WriteEndElement();
        new XElement(S + "autoFilter", new XAttribute("ref", $"A1:{letters[^1]}{rowIndex}")).WriteTo(w);
        w.WriteEndElement();
    }

    internal static string SpreadsheetText(string text)
    {
        // Escape the literal prefix first so user-provided "_x000D_" remains literal.
        return ExcelEscape().Replace(text, m => m.Length == 7 ? "_x005F_" + m.Value[1..] : $"_x{(int)m.Value[0]:X4}_");
    }
    [System.Text.RegularExpressions.GeneratedRegex(@"_x[0-9a-fA-F]{4}_|[\u0000-\u0008\u000B\u000C\u000E-\u001F\uFFFE\uFFFF]")]
    private static partial System.Text.RegularExpressions.Regex ExcelEscape();
}
