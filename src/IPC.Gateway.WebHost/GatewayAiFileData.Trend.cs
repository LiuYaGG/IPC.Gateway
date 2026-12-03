using System.Globalization;
using IPC.EdgeGateway;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiFileData
{
    private static readonly string[] TrendColors = ["#3275b9", "#d56a24", "#32815c", "#805baa", "#b64e74", "#438f9a"];
    private const int MaxTrendSamples = 280;

    private static (AiFileSheet? Sheet, object? Preview, string? AxisNote, int[]? TimeColumns) BuildTrend(AiFileDataset data, TimeZoneInfo zone, bool english,
        CancellationToken ct, bool includePreview)
    {
        var allGroups = data.History.GroupBy(r => r.Path, StringComparer.Ordinal).ToArray();
        if (allGroups.Length != data.Paths.Count)
            throw new GatewayAiException("AI_FILE_NO_HISTORY", "至少一个所选点位在指定时段没有历史记录。", 422);
        // Keep boolean, text and array records in the detail sheet of a mixed export.
        var groups = allGroups.Where(g => g.Any(r => HistoryValueIndex.IsNumericTrendType(r.DataType))).ToArray();
        if (groups.Length == 0)
        {
            if (!includePreview) return (null, null, null, null);
            throw new GatewayAiException("AI_FILE_NONNUMERIC_TYPE", "所选点位没有可绘制曲线的数值类型，可导出 Excel 或 CSV 明细。", 422);
        }
        foreach (var group in groups)
        {
            if (group.Any(r => TryMeasurement(r, out _))) continue;
            if (!group.Any(IsUsableObservation))
                throw new GatewayAiException("AI_FILE_NO_OBSERVATION", "所选点位有历史记录，但至少一个点位在该时段没有质量正常或已过滤的非填充值。", 422);
            if (!group.Any(r => IsUsableObservation(r) && HistoryValueIndex.IsNumericTrendType(r.DataType)))
                throw new GatewayAiException("AI_FILE_NONNUMERIC_TYPE", "至少一个所选点位在该时段的有效记录不是支持绘图的数值类型。", 422);
            throw new GatewayAiException("AI_FILE_NONNUMERIC_VALUE", "至少一个所选点位在该时段的数值记录没有可绘制的有限标量值。", 422);
        }

        var series = new List<(string Title, TrendVertex[] Vertices)>();
        var lines = new List<object>();
        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            string name = ParseNames(group.Key).Tag;
            string display = groups.Count(g => ParseNames(g.Key).Tag == name) > 1 ? group.Key : name;
            string[] units = group.Where(r => TryMeasurement(r, out _)).Select(r => r.Unit?.Trim() ?? "")
                .Distinct(StringComparer.Ordinal).ToArray();
            if (units.Length > 8 || series.Count + units.Length > 16)
                throw new GatewayAiException("AI_FILE_TREND_UNITS", "绘图区间内的点位单位变化过多，请缩短时间范围。", 422);
            foreach (string unit in units)
            {
                var observations = new List<TrendObservation>();
                bool inSegment = false;
                int segment = 0;
                foreach (var row in group)
                {
                    ct.ThrowIfCancellationRequested();
                    if ((row.Unit?.Trim() ?? "") != unit || !TryMeasurement(row, out double number))
                    {
                        inSegment = false;
                        continue;
                    }
                    if (!inSegment) segment++;
                    inSegment = true;
                    observations.Add(new(row, number, segment));
                }
                var vertices = new List<TrendVertex>();
                var samples = new List<HistoryTrendSample>();
                int previousSegment = 0;
                foreach (var sample in SelectTrendObservations(observations, ct))
                {
                    var row = sample.Row;
                    if (previousSegment != 0 && sample.Segment != previousSegment)
                        vertices.Add(new(row.Timestamp, null));
                    previousSegment = sample.Segment;
                    vertices.Add(new(row.Timestamp, ChartValue(sample)));
                    if (includePreview)
                        samples.Add(new(row.Timestamp, sample.Number, row.ValueText!, row.Quality, unit, sample.Segment, row.Path, row.EdgeProcessingType));
                }
                int index = series.Count;
                if (includePreview)
                    lines.Add(new { key = index.ToString(CultureInfo.InvariantCulture), name, path = group.Key, unit,
                        color = TrendColors[index % TrendColors.Length], samples });
                series.Add((unit.Length == 0 ? display : $"{display} ({unit})", vertices.ToArray()));
            }
        }

        var first = series[0].Vertices;
        bool sharedTimes = series.Skip(1).All(s => s.Vertices.Select(v => v.Time).SequenceEqual(first.Select(v => v.Time)));
        int rowCount = series.Max(s => s.Vertices.Length);
        var valueRows = new List<object?>[rowCount];
        for (int i = 0; i < rowCount; i++)
        {
            // The normalizers operate only on measurement columns, never on timestamps.
            var row = new List<object?>(series.Count + 1) { null };
            foreach (var s in series) row.Add(i < s.Vertices.Length ? s.Vertices[i].Value : null);
            valueRows[i] = row;
        }
        string? axisNote = ApplyCounterBaseline(valueRows, english) ?? ScaleExtremeValues(valueRows, english);
        string ValueTitle(string title) => axisNote == null ? title : english ? $"{title} ({axisNote})" : $"{title}（{axisNote}）";
        var headers = new List<string>();
        var rows = new List<IReadOnlyList<object?>>(rowCount);
        int[]? timeColumns = null;
        if (sharedTimes)
        {
            headers.Add($"{Label("timestamp", english)} ({zone.Id})");
            headers.AddRange(series.Select(s => ValueTitle(s.Title)));
            for (int i = 0; i < rowCount; i++)
            {
                valueRows[i][0] = WorkbookTimeZone.Format(first[i].Time, zone);
                rows.Add(valueRows[i]);
            }
        }
        else
        {
            // Excel dates have no zone. Use one offset for the whole axis to keep elapsed time
            // accurate, including when a query spans a daylight-saving transition.
            var offset = zone.GetUtcOffset(first[0].Time);
            if (series.Any(s => s.Vertices.Any(v => zone.GetUtcOffset(v.Time) != offset))) offset = TimeSpan.Zero;
            string offsetLabel = first[0].Time.ToOffset(offset).ToString("zzz", CultureInfo.InvariantCulture);
            timeColumns = Enumerable.Range(0, series.Count).Select(i => i * 2).ToArray();
            foreach (var s in series)
            {
                headers.Add($"{s.Title} · {Label("timestamp", english)} (UTC{offsetLabel})");
                headers.Add(ValueTitle(s.Title));
            }
            long epoch = new DateTime(1899, 12, 30).Ticks;
            for (int i = 0; i < rowCount; i++)
            {
                var row = new object?[headers.Count];
                for (int s = 0; s < series.Count; s++)
                {
                    if (i >= series[s].Vertices.Length) continue;
                    row[2 * s] = (series[s].Vertices[i].Time.UtcTicks - epoch + offset.Ticks) / (double)TimeSpan.TicksPerDay;
                    row[2 * s + 1] = valueRows[i][s + 1];
                }
                rows.Add(row);
            }
        }
        return (new(english ? "Trend data" : "趋势图数据", headers, rows),
            includePreview ? new { from = data.From, to = data.To, lines } : null, axisNote, timeColumns);
    }

    private readonly record struct TrendVertex(DateTimeOffset Time, object? Value);
    private readonly record struct TrendObservation(HistoryValueRow Row, double Number, int Segment);

    private static object ChartValue(TrendObservation sample)
    {
        if (Math.Abs(sample.Number) >= 1e15 && decimal.TryParse(sample.Row.ValueText, NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var integer) && integer >= long.MinValue && integer <= ulong.MaxValue)
            return integer;
        return sample.Number;
    }

    private static int CompareMeasurement(TrendObservation left, TrendObservation right)
    {
        int comparison = left.Number.CompareTo(right.Number);
        if (comparison == 0 && Math.Abs(left.Number) >= 1e15 && ChartValue(left) is decimal a && ChartValue(right) is decimal b)
            return a.CompareTo(b);
        return comparison;
    }

    private static IEnumerable<TrendObservation> SelectTrendObservations(List<TrendObservation> observations, CancellationToken ct)
    {
        if (observations.Count <= MaxTrendSamples)
        {
            foreach (var item in observations) yield return item;
            yield break;
        }

        // Divide actual observations, not the requested wall-clock interval. Keep both ends
        // and each bucket's extrema in time order, independent of every other tag's cadence.
        yield return observations[0];
        const int buckets = (MaxTrendSamples - 2) / 2;
        int interior = observations.Count - 2;
        for (int bucket = 0; bucket < buckets; bucket++)
        {
            ct.ThrowIfCancellationRequested();
            int start = 1 + bucket * interior / buckets;
            int end = 1 + (bucket + 1) * interior / buckets;
            int min = start, max = start;
            for (int i = start + 1; i < end; i++)
            {
                if (CompareMeasurement(observations[i], observations[min]) < 0) min = i;
                if (CompareMeasurement(observations[i], observations[max]) >= 0) max = i;
            }
            yield return observations[Math.Min(min, max)];
            if (min != max) yield return observations[Math.Max(min, max)];
        }
        yield return observations[^1];
    }

    private static string? ApplyCounterBaseline(List<object?>[] rows, bool english)
    {
        // Excel retains 15 significant digits. A common baseline keeps one-count changes visible
        // on a narrow range while leaving the full recorded values in the detail sheet and preview.
        var values = rows.SelectMany(r => r.Skip(1));
        if (!values.Any(cell => cell is decimal)) return null;
        decimal min = decimal.MaxValue, max = decimal.MinValue;
        foreach (var cell in values)
        {
            if (cell == null) continue;
            if (cell is double d && (Math.Abs(d) >= 1e15 || double.Truncate(d) != d)) return null;
            decimal value = Convert.ToDecimal(cell, CultureInfo.InvariantCulture);
            min = Math.Min(min, value);
            max = Math.Max(max, value);
            if (max - min >= 1_000_000_000_000_000m) return null;
        }
        string origin = min.ToString(CultureInfo.InvariantCulture);
        foreach (var row in rows)
            for (int col = 1; col < row.Count; col++)
                if (row[col] != null) row[col] = Convert.ToDecimal(row[col], CultureInfo.InvariantCulture) - min;
        return english ? $"value minus {origin}" : $"值减去 {origin}";
    }

    private static string? ScaleExtremeValues(List<object?>[] rows, bool english)
    {
        // Excel's chart axis cannot span both ends of the Double range or plot subnormal cell values.
        double magnitude = rows.SelectMany(row => row.Skip(1)).Where(value => value != null)
            .Max(value => Math.Abs(Convert.ToDouble(value, CultureInfo.InvariantCulture)));
        if (magnitude == 0 || magnitude is >= 1e-290 and <= 1e290) return null;
        int exponent = Math.Clamp((int)Math.Floor(Math.Log10(magnitude)), -308, 308);
        double factor = Math.Pow(10, exponent);
        foreach (var row in rows)
            for (int col = 1; col < row.Count; col++)
                if (row[col] != null) row[col] = Convert.ToDouble(row[col], CultureInfo.InvariantCulture) / factor;
        return english ? $"axis unit ×10^{exponent}" : $"纵轴单位 ×10^{exponent}";
    }

    private static bool TryMeasurement(HistoryValueRow r, out double number)
    {
        number = 0;
        return IsUsableObservation(r) && HistoryValueIndex.IsNumericTrendType(r.DataType) &&
            double.TryParse(r.ValueText, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);
    }

    private static bool IsUsableObservation(HistoryValueRow r) =>
        (string.Equals(r.Quality, "Good", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(r.Quality, "Filtered", StringComparison.OrdinalIgnoreCase)) &&
        !string.Equals(r.EdgeProcessingType, "fill", StringComparison.OrdinalIgnoreCase);
}
