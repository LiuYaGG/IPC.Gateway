using System.Globalization;
using System.Text;
using System.Text.Json;

namespace IPC.Gateway.WebHost;

internal sealed record AiFileDocument(string Title, IReadOnlyList<AiFileSheet> Sheets, IReadOnlyList<AiFileChart> Charts);
internal sealed record AiFileSheet(string Name, IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<object?>> Rows);
// Worksheet, column and first data row indices start at zero. RowCount excludes the header.
internal sealed record AiFileChart(string Kind, string Title, int Sheet, int Category, IReadOnlyList<int> Values,
    int FirstRow = 0, int? RowCount = null, string? AxisNote = null, IReadOnlyList<int>? TimeColumns = null);

internal static partial class GatewayAiFileRenderer
{
    internal static void Render(string format, AiFileDocument document, Stream output, CancellationToken ct)
    {
        Validate(document, ct);
        switch (format.ToLowerInvariant())
        {
            case "xlsx": WriteWorkbook(document, output, ct); break;
            case "csv": WriteCsv(document.Sheets[0], output, ct); break;
            case "png": WriteChartImage(document, output, ct); break;
            default: throw new InvalidDataException("Unsupported built-in file format.");
        }
    }

    private static void Validate(AiFileDocument document, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (document.Sheets is not { Count: > 0 and <= 64 } || document.Charts is not { Count: <= 32 })
            throw new InvalidDataException("The report must have 1–64 sheets and at most 32 charts.");
        foreach (var sheet in document.Sheets)
        {
            if (sheet.Headers.Count is < 1 or > 256 || sheet.Rows.Count > 1048575)
                throw new InvalidDataException("Worksheet dimensions exceed supported limits.");
            foreach (var row in sheet.Rows)
            {
                ct.ThrowIfCancellationRequested();
                if (row.Count != sheet.Headers.Count) throw new InvalidDataException("Inconsistent worksheet column count.");
            }
        }
        foreach (var chart in document.Charts)
        {
            if (chart.Kind is not ("line" or "bar" or "pie") || chart.Sheet < 0 || chart.Sheet >= document.Sheets.Count)
                throw new InvalidDataException("Unknown chart type or sheet.");
            var sheet = document.Sheets[chart.Sheet];
            if (chart.FirstRow < 0 || chart.FirstRow >= sheet.Rows.Count || chart.RowCount is <= 0 ||
                chart.RowCount > sheet.Rows.Count - chart.FirstRow || chart.Category < 0 || chart.Category >= sheet.Headers.Count ||
                chart.Values is not { Count: > 0 and <= 32 } || chart.Values.Distinct().Count() != chart.Values.Count ||
                chart.Values.Any(col => col < 0 || col >= sheet.Headers.Count || col == chart.Category) ||
                chart.Kind == "pie" && chart.Values.Count != 1)
                throw new InvalidDataException("Invalid chart range or series.");
            if (chart.TimeColumns is { } times && (chart.Kind != "line" || times.Count != chart.Values.Count ||
                times.Distinct().Count() != times.Count || times.Any(col => col < 0 || col >= sheet.Headers.Count) ||
                times.Intersect(chart.Values).Any()))
                throw new InvalidDataException("Invalid time columns for the chart series.");
        }
    }

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static string Text(object? value) => value switch
    {
        null or JsonElement { ValueKind: JsonValueKind.Null } => "",
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString() ?? "",
        JsonElement e => e.GetRawText(),
        DateTimeOffset t => t.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", Invariant),
        DateTime t => t.ToString("yyyy-MM-dd HH:mm:ss.fff", Invariant),
        IFormattable f => f.ToString(null, Invariant),
        _ => value.ToString() ?? ""
    };

    private static bool IsNumeric(object? value) => value is byte or sbyte or short or ushort or int or uint or long or ulong or
        float or double or decimal or JsonElement { ValueKind: JsonValueKind.Number };
    private static double? Number(object? value) => IsNumeric(value) &&
        double.TryParse(Text(value), NumberStyles.Float, Invariant, out var number) && double.IsFinite(number) ? number : null;
    private static bool NumericCell(object? value, string text) =>
        IsNumeric(value) && double.TryParse(text, NumberStyles.Float, Invariant, out var n) && double.IsFinite(n) &&
        // Excel preserves only 15 significant digits. Store large integer IDs/readings verbatim.
        !(text.TrimStart('-').Length > 15 && text.TrimStart('-').All(char.IsAsciiDigit));

    private static void WriteCsv(AiFileSheet sheet, Stream output, CancellationToken ct)
    {
        using var writer = new StreamWriter(output, new UTF8Encoding(true), 8192, leaveOpen: true);
        void Row(IEnumerable<object?> cells)
        {
            bool first = true;
            foreach (var cell in cells)
            {
                if (!first) writer.Write(',');
                first = false;
                var text = Text(cell);
                // Quoting alone does not prevent a spreadsheet from executing a CSV formula.
                var trimmed = text.AsSpan().TrimStart();
                if (!IsNumeric(cell) && (text.StartsWith('\t') || text.StartsWith('\r') || text.StartsWith('\n') ||
                    !trimmed.IsEmpty && trimmed[0] is '=' or '+' or '-' or '@')) text = "'" + text;
                writer.Write('"');
                writer.Write(text.Replace("\"", "\"\""));
                writer.Write('"');
            }
            writer.Write("\r\n");
        }
        Row(sheet.Headers);
        foreach (var row in sheet.Rows) { ct.ThrowIfCancellationRequested(); Row(row); }
    }
}
