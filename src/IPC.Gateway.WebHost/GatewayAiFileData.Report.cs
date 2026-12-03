using System.Globalization;
using IPC.EdgeGateway;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiFileData
{
    internal static readonly string[] HistoryColumns = ["timestamp", "path", "value", "rawValue", "quality", "dataType", "unit", "error", "processing"];
    internal static readonly string[] AlarmColumns = ["timestamp", "path", "rule", "state", "value", "threshold", "message", "eventType", "source", "alarmStatus", "processingStatus", "recoveredAt"];

    internal static AiFileReport Build(AiFileDataset data, string source, string format, string title, string[] charts,
        string groupBy, TimeZoneInfo zone, bool english, CancellationToken ct = default, IReadOnlyList<string>? columns = null,
        string aggregation = "count", bool separateSheets = false)
    {
        ct.ThrowIfCancellationRequested();
        bool history = source == "history";
        if (!history && source != "alarms") throw InvalidReport();
        string[] available = history ? HistoryColumns : AlarmColumns;
        var selected = columns is not { Count: > 0 } ? available : columns.ToArray();
        if (selected.Length > available.Length || selected.Distinct(StringComparer.Ordinal).Count() != selected.Length ||
            selected.Except(available, StringComparer.Ordinal).Any()) throw InvalidReport();
        if (string.IsNullOrEmpty(groupBy)) groupBy = history ? "tag" : "rule";
        if (history ? groupBy is not ("tag" or "quality") : groupBy is not ("tag" or "rule" or "state")) throw InvalidReport();
        if (aggregation is not ("count" or "latest" or "sum" or "average") ||
            aggregation != "count" && !history || aggregation == "latest" && groupBy != "tag") throw InvalidReport();
        if (charts.Length == 0 && format == "png") charts = [history ? "line" : "bar"];
        if (charts.Length > 3 || charts.Distinct().Count() != charts.Length ||
            charts.Any(kind => kind is not ("pie" or "bar" or "line") || kind == "line" && !history) ||
            format == "csv" && charts.Length != 0 || format == "png" && charts.Length != 1) throw InvalidReport();
        var sheets = new List<AiFileSheet>();
        var figures = new List<AiFileChart>();
        if (format != "png")
        {
            var headers = selected.Select(c => Label(c, english) + (c is "timestamp" or "recoveredAt" ? $" ({zone.Id})" : "")).ToArray();
            if (history)
            {
                if (separateSheets)
                {
                    var byPath = data.History.ToLookup(value => value.Path, StringComparer.Ordinal);
                    foreach (string path in data.Paths)
                        AddHistorySheet(ParseNames(path).Tag, byPath[path]);
                }
                else AddHistorySheet(english ? "History" : "点位历史", data.History);
            }
            else
            {
                var rows = new List<IReadOnlyList<object?>>(data.Alarms.Count);
                foreach (var row in data.Alarms)
                {
                    ct.ThrowIfCancellationRequested();
                    rows.Add(selected.Select(c => AlarmCell(c, row, zone, english)).ToArray());
                }
                sheets.Add(new(english ? "Alarms" : "报警明细", headers, rows));
            }

            void AddHistorySheet(string name, IEnumerable<HistoryValueRow> historyRows)
            {
                var rows = new List<IReadOnlyList<object?>>();
                var overflow = new List<IReadOnlyList<object?>>();
                foreach (var row in historyRows)
                {
                    ct.ThrowIfCancellationRequested();
                    var cells = selected.Select(c => HistoryCell(c, row, zone, english)).ToArray();
                    if (format == "xlsx") SplitOversizedCells(cells, selected, rows.Count + 2, overflow, english);
                    rows.Add(cells);
                }
                sheets.Add(new(name, headers, rows));
                if (overflow.Count == 0) return;
                string overflowName = english ? "Long values" : "超长字段";
                if (separateSheets) overflowName += $" · {name}";
                sheets.Add(new(overflowName,
                    english ? ["Source row", "Field", "Part", "Text"] : ["原表行号", "字段", "分段序号", "完整内容分段"], overflow));
            }
        }
        object? preview = null;
        AiFileSheet? summary = null;
        foreach (string kind in charts)
        {
            if (kind == "line")
            {
                var trend = BuildTrend(data, zone, english, ct, includePreview: format == "png");
                if (trend.Sheet == null) continue;
                var valueColumns = trend.TimeColumns?.Select(t => t + 1).ToArray() ??
                    Enumerable.Range(1, trend.Sheet.Headers.Count - 1).ToArray();
                figures.Add(new(kind, title, sheets.Count, 0, valueColumns, AxisNote: trend.AxisNote, TimeColumns: trend.TimeColumns));
                sheets.Add(trend.Sheet);
                preview = trend.Preview;
                continue;
            }
            if (summary == null)
            {
                summary = Summarize(data, history, groupBy, aggregation, english, ct);
                sheets.Add(summary);
            }
            if (kind == "pie" && (summary.Rows.Any(r => Convert.ToDouble(r[1], CultureInfo.InvariantCulture) < 0) ||
                !summary.Rows.Any(r => Convert.ToDouble(r[1], CultureInfo.InvariantCulture) > 0)))
                throw new GatewayAiException("AI_FILE_PIE_VALUES", "饼图需要非负数据和至少一个大于零的值。", 422);
            if (summary.Rows.Count == 0 || summary.Rows.Count > 128)
                throw new GatewayAiException("AI_FILE_CHART_GROUPS", "绘制分类图表需要 1 至 128 个有数据的分类，请调整点位或分组条件。", 422);
            figures.Add(new(kind, $"{title} · {summary.Headers[1]}", sheets.IndexOf(summary), 0, [1]));
        }
        return new(new(title, sheets, figures), preview);
    }

    private static AiFileSheet Summarize(AiFileDataset data, bool history, string by, string aggregation, bool english,
        CancellationToken ct)
    {
        string Key(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
        var bins = new Dictionary<string, (double Value, int Count)>(StringComparer.Ordinal);
        var units = new HashSet<string>(StringComparer.Ordinal);
        void Add(string key, double value)
        {
            ct.ThrowIfCancellationRequested();
            var (sum, count) = bins.GetValueOrDefault(key);
            bins[key] = (aggregation == "latest" ? value : sum + value, count + 1);
        }
        if (history)
        {
            foreach (var r in data.History)
            {
                ct.ThrowIfCancellationRequested();
                string key = by == "tag" ? r.Path : Key(AlarmHistoryWorkbook.Label(r.Quality, english));
                if (aggregation == "count") Add(key, 1);
                else if (TryMeasurement(r, out double number))
                {
                    units.Add(r.Unit?.Trim() ?? "");
                    Add(key, number);
                }
            }
        }
        else
            foreach (var r in data.Alarms)
                Add(Key(by switch { "tag" => AlarmPath(r), "rule" => r.RuleName, _ => r.DisplayState }), 1);
        if (units.Count > 1)
            throw new GatewayAiException("AI_FILE_CHART_UNIT", "数值汇总图包含不同单位，请选择同一单位的点位。", 422);
        if (bins.Values.Any(v => !double.IsFinite(v.Value))) throw InvalidReport();
        string metric = Label(aggregation, english);
        if (units.SingleOrDefault() is { Length: > 0 } unit) metric += $" ({unit})";
        var rows = bins.OrderBy(v => v.Key, StringComparer.Ordinal)
            .Select(v => (IReadOnlyList<object?>)[v.Key, aggregation == "average" ? v.Value.Value / v.Value.Count : v.Value.Value]).ToArray();
        return new(english ? "Summary" : "分类统计", [Label(by, english), metric], rows);
    }

    private static string? AlarmPath(GatewayAlarmRecord row) => string.IsNullOrWhiteSpace(row.TagName) ? null :
        HistoryValuePath.Build(row.ChannelName, row.DeviceName, string.IsNullOrEmpty(row.GroupId) ? null : row.GroupName, row.TagName);

    private static object? HistoryCell(string column, HistoryValueRow row, TimeZoneInfo zone, bool english) => column switch
    {
        "timestamp" => WorkbookTimeZone.Format(row.Timestamp, zone), "path" => row.Path,
        "value" => MeasuredCell(row.ValueText, row.DataType), "rawValue" => row.RawValueText,
        "quality" => AlarmHistoryWorkbook.Label(row.Quality, english), "dataType" => row.DataType, "unit" => row.Unit,
        "error" => row.ErrorMessage, "processing" => row.EdgeProcessingType, _ => throw InvalidReport()
    };

    private static object? MeasuredCell(string? text, string? type)
    {
        // Excel preserves at most fifteen significant digits in numeric cells. Keep larger readings as text.
        if (HistoryValueIndex.IsNumericTrendType(type) && text != null && text.TakeWhile(c => c is not ('E' or 'e')).Count(char.IsAsciiDigit) <= 15 &&
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) &&
            double.IsFinite(n) && !double.IsSubnormal(n)) return n;
        return text;
    }

    private static void SplitOversizedCells(object?[] cells, string[] columns, int row,
        List<IReadOnlyList<object?>> overflow, bool english)
    {
        for (int column = 0; column < cells.Length; column++)
        {
            if (cells[column] is not string { Length: > HistoryPageWorkbook.CellLimit } text) continue;
            int part = 0;
            foreach (var chunk in HistoryPageWorkbook.SplitCellText(text))
                overflow.Add([row, Label(columns[column], english), ++part, chunk]);
            cells[column] = english ? "See Long values sheet" : "见「超长字段」工作表";
        }
    }

    private static object? AlarmCell(string column, GatewayAlarmRecord row, TimeZoneInfo zone, bool english) => column switch
    {
        "timestamp" => WorkbookTimeZone.Format(row.Timestamp.ToUniversalTime(), zone), "path" => AlarmPath(row), "rule" => row.RuleName,
        "state" => row.DisplayState, "value" => row.Value, "threshold" => row.Threshold, "message" => row.Message,
        "eventType" => AlarmHistoryWorkbook.Label(row.EventType, english), "source" => row.Source, "alarmStatus" => row.AlarmStatus,
        "processingStatus" => row.ProcessingStatus, "recoveredAt" => row.RecoveredAtUtc is { } time ? WorkbookTimeZone.Format(time.ToUniversalTime(), zone) : null,
        _ => throw InvalidReport()
    };

    private static string Label(string key, bool english) => key switch
    {
        "timestamp" => english ? "Timestamp" : "时间", "tag" or "path" => english ? "Tag path" : "点位路径",
        "value" => english ? "Value" : "数值", "rawValue" => english ? "Raw value" : "原始值",
        "quality" => english ? "Quality" : "质量", "dataType" => english ? "Data type" : "数据类型",
        "unit" => english ? "Unit" : "单位", "error" => english ? "Error" : "读取错误",
        "processing" => english ? "Processing" : "数据处理", "rule" => english ? "Rule" : "规则",
        "state" => english ? "State" : "状态", "threshold" => english ? "Threshold" : "阈值",
        "message" => english ? "Message" : "消息", "eventType" => english ? "Event" : "事件",
        "source" => english ? "Source" : "来源", "alarmStatus" => english ? "Alarm status" : "报警状态",
        "processingStatus" => english ? "Processing status" : "处理状态", "recoveredAt" => english ? "Recovered at" : "恢复时间",
        "count" => english ? "Record count" : "记录数", "sum" => english ? "Sum" : "合计",
        "average" => english ? "Mean" : "平均值", "latest" => english ? "Latest valid value" : "最近有效值",
        _ => throw InvalidReport()
    };

    private static GatewayAiException InvalidReport() =>
        new("AI_FILE_REPORT", "文件报表的列、图表类型或汇总参数不适合所选数据。", 422);
}
