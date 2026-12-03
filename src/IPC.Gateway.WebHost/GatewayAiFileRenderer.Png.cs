using System.Globalization;
using SkiaSharp;

namespace IPC.Gateway.WebHost;

internal static partial class GatewayAiFileRenderer
{
    private static readonly SKColor[] Palette = new[] { "#2869AB", "#CC651E", "#178365", "#9353A5", "#C94C67", "#457776",
        "#776B11", "#4D5CA6", "#A04B32", "#58843C", "#927448", "#266F88" }.Select(SKColor.Parse).ToArray();

    private static void WriteChartImage(AiFileDocument document, Stream output, CancellationToken ct)
    {
        if (document.Charts.Count != 1) throw new InvalidDataException("A PNG needs exactly one chart.");
        var chart = document.Charts[0];
        var sheet = document.Sheets[chart.Sheet];
        int count = chart.RowCount ?? sheet.Rows.Count - chart.FirstRow;
        bool pie = chart.Kind == "pie";
        if (count > 32768 || pie && count > 128)
            throw new InvalidDataException("Reduce the number of categories or time buckets for this chart.");
        const int width = 1280, plotTop = 90, plotBottom = 535;
        int legendCount = pie ? count : chart.Values.Count;
        int height = 604 + 30 * ((legendCount + 2) / 3);
        using var bmp = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.White);
        // Match a system CJK typeface to keep actual field names legible on Windows and Linux.
        using var face = SKFontManager.Default.MatchCharacter('数') ?? SKFontManager.Default.MatchCharacter('A');
        if (face == null) throw new InvalidDataException("No system font is available for chart rendering.");
        using var font = new SKFont(face, 18);
        using var paint = new SKPaint { IsAntialias = true };
        void Label(string value, float x, float y, float size, float available, SKTextAlign align = SKTextAlign.Left)
        {
            font.Size = size;
            paint.Style = SKPaintStyle.Fill;
            paint.Color = new SKColor(43, 60, 76);
            if (font.MeasureText(value) > available)
            {
                // Keep labels inside their allocated cells, including surrogate pairs.
                var runes = System.Globalization.StringInfo.ParseCombiningCharacters(value);
                int low = 0, high = runes.Length;
                while (low < high)
                {
                    int mid = low + (high - low) / 2;
                    if (font.MeasureText(value[..runes[mid]] + "…") <= available) low = mid + 1;
                    else high = mid;
                }
                value = value[..runes[Math.Max(0, low - 1)]] + "…";
            }
            canvas.DrawText(value, x, y, align, font, paint);
        }
        void Line(float x1, float y1, float x2, float y2, SKColor color, float stroke)
        {
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = stroke;
            paint.Color = color;
            canvas.DrawLine(x1, y1, x2, y2, paint);
        }
        void Fill(SKColor color) { paint.Color = color; paint.Style = SKPaintStyle.Fill; }
        string Category(int i) => Text(sheet.Rows[chart.FirstRow + i][chart.Category]);
        double? Value(int i, int column) => Number(sheet.Rows[chart.FirstRow + i][column]);
        Label(string.IsNullOrWhiteSpace(chart.Title) ? document.Title : chart.Title, 44, 52, 29, width - 88);
        if (chart.AxisNote is { Length: > 0 } note) Label(note, 44, 78, 17, width - 88);
        string[] legends;
        if (pie)
        {
            var values = Enumerable.Range(0, count).Select(i => Value(i, chart.Values[0]) ?? 0).ToArray();
            double max = values.Max();
            if (max <= 0 || values.Any(n => n < 0))
                throw new InvalidDataException("A pie chart needs non-negative values with a positive total.");
            double total = values.Sum(n => n / max);
            float start = -90;
            var bounds = new SKRect(438, plotTop, 842, plotTop + 404);
            legends = new string[count];
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var share = values[i] / max / total;
                legends[i] = $"{Category(i)}  {share.ToString("P1", Invariant)}";
                float sweep = (float)(360 * share);
                Fill(Palette[i % Palette.Length]);
                if (sweep >= 360) canvas.DrawOval(bounds, paint);
                else if (sweep > 0) canvas.DrawArc(bounds, start, sweep, true, paint);
                start += sweep;
            }
        }
        else
        {
            legends = chart.Values.Select(col =>
            {
                string name = sheet.Headers[col];
                if (chart.AxisNote == null) return name;
                string suffix = name.EndsWith('）') ? $"（{chart.AxisNote}）" : $" ({chart.AxisNote})";
                return name.EndsWith(suffix, StringComparison.Ordinal) ? name[..^suffix.Length] : name;
            }).ToArray();
            const float left = 130, right = 1220;
            bool bar = chart.Kind == "bar";
            double min = double.PositiveInfinity, max = double.NegativeInfinity;
            foreach (int col in chart.Values)
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                if (Value(i, col) is not { } n) continue;
                min = Math.Min(min, n); max = Math.Max(max, n);
            }
            if (min > max) throw new InvalidDataException("This chart has no numeric samples in the requested interval.");
            if (bar) { min = Math.Min(min, 0); max = Math.Max(max, 0); }
            double scale = Math.Max(Math.Abs(min), Math.Abs(max));
            if (scale == 0) scale = 1;
            double low = min / scale, high = max / scale;
            if (high == low) { low = Math.Max(-1, low - .05); high = Math.Min(1, high + .05); }
            float Y(double n) => plotBottom - (float)((n / scale - low) / (high - low)) * (plotBottom - plotTop);
            var timeColumns = chart.TimeColumns;
            double firstDate = double.PositiveInfinity, lastDate = double.NegativeInfinity;
            if (timeColumns != null)
            {
                foreach (int col in timeColumns)
                for (int i = 0; i < count; i++)
                {
                    if (Value(i, col) is not { } date) continue;
                    firstDate = Math.Min(firstDate, date);
                    lastDate = Math.Max(lastDate, date);
                }
                if (firstDate > lastDate) throw new InvalidDataException("Missing date values for the chart.");
            }
            float DateX(double date) => firstDate == lastDate ? (left + right) / 2 :
                left + (float)((date - firstDate) / (lastDate - firstDate)) * (right - left);
            var time = new long[count];
            bool timeAxis = timeColumns == null && !bar && count > 1;
            for (int i = 0; timeAxis && i < count; i++)
            {
                if (DateTimeOffset.TryParse(Category(i), Invariant, DateTimeStyles.AssumeUniversal, out var stamp) &&
                    (i == 0 || stamp.UtcTicks >= time[i - 1])) time[i] = stamp.UtcTicks;
                else timeAxis = false;
            }
            timeAxis &= time[^1] > time[0];
            float X(int i)
            {
                double fraction = bar ? (i + .5) / count : timeAxis ? (double)(time[i] - time[0]) / (time[^1] - time[0]) :
                    count == 1 ? .5 : (double)i / (count - 1);
                return left + (float)fraction * (right - left);
            }
            for (int tick = 0; tick <= 5; tick++)
            {
                float y = plotBottom - tick * (plotBottom - plotTop) / 5f;
                Line(left, y, right, y, new SKColor(219, 227, 234), 1);
                double v = Math.Clamp(low + (high - low) * tick / 5, low, high) * scale;
                Label(v.ToString("G6", Invariant), left - 9, y + 5, 15, left - 20, SKTextAlign.Right);
            }
            int ticks = timeColumns == null ? Math.Min(count, 5) : lastDate > firstDate ? 5 : 1;
            float previousLabelX = float.NegativeInfinity;
            for (int i = 0; i < ticks; i++)
            {
                int row = ticks == 1 ? 0 : i * (count - 1) / (ticks - 1);
                float x;
                string label;
                if (timeColumns != null)
                {
                    double date = ticks == 1 ? firstDate : firstDate + (lastDate - firstDate) * i / (ticks - 1);
                    x = DateX(date);
                    label = DateTime.FromOADate(date).ToString("MM-dd HH:mm:ss.fff", Invariant);
                }
                else
                {
                    x = X(row);
                    label = Category(row);
                }
                if (i > 0 && i < ticks - 1 && (x - previousLabelX < 225 || right - x < 225)) continue;
                Label(label, x, plotBottom + 28, 15, 220,
                    i == 0 && ticks > 1 ? SKTextAlign.Left : i == ticks - 1 && ticks > 1 ? SKTextAlign.Right : SKTextAlign.Center);
                previousLabelX = x;
            }
            float groupWidth = (right - left) / count * .82f;
            for (int s = 0; s < chart.Values.Count; s++)
            {
                var color = Palette[s % Palette.Length];
                SKPoint? previous = null;
                for (int i = 0; i < count; i++)
                {
                    if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                    if (Value(i, chart.Values[s]) is not { } n) { previous = null; continue; }
                    float x;
                    if (timeColumns != null)
                    {
                        if (Value(i, timeColumns[s]) is not { } date) { previous = null; continue; }
                        x = DateX(date);
                    }
                    else x = X(i);
                    float y = Y(n);
                    Fill(color);
                    if (bar)
                    {
                        float barWidth = groupWidth / chart.Values.Count;
                        float x0 = x - groupWidth / 2 + s * barWidth;
                        canvas.DrawRect(new SKRect(x0, Math.Min(Y(0), y), x0 + barWidth, Math.Max(Y(0), y)), paint);
                    }
                    else
                    {
                        if (previous is { } p) Line(p.X, p.Y, x, y, color, 2);
                        Fill(color); canvas.DrawCircle(x, y, 2.2f, paint);
                        previous = new SKPoint(x, y);
                    }
                }
            }
        }
        for (int i = 0; i < legends.Length; i++)
        {
            float x = 40 + i % 3 * 410, y = 597 + i / 3 * 30;
            Fill(Palette[i % Palette.Length]); canvas.DrawCircle(x + 6, y - 6, 5, paint);
            Label(legends[i], x + 19, y, 17, 380);
        }
        ct.ThrowIfCancellationRequested();
        using var image = SKImage.FromBitmap(bmp);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        png.SaveTo(output);
    }
}
