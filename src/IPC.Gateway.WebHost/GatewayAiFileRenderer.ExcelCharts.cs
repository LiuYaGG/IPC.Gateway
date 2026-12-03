using System.Xml.Linq;

namespace IPC.Gateway.WebHost;

internal static partial class GatewayAiFileRenderer
{
    private static XElement Val(string element, object value) => new(C + element, new XAttribute("val", value));
    private static XElement ChartAnchor(int id)
    {
        var startRow = (id - 1) * 23;
        XElement Corner(string name, int col, int row) => new(D + name,
            new XElement(D + "col", col), new XElement(D + "colOff", 30000),
            new XElement(D + "row", row), new XElement(D + "rowOff", 30000));
        return new XElement(D + "twoCellAnchor", Corner("from", 0, startRow), Corner("to", 13, startRow + 22),
            new XElement(D + "graphicFrame", new XAttribute("macro", ""),
                new XElement(D + "nvGraphicFramePr",
                    new XElement(D + "cNvPr", new XAttribute("id", id), new XAttribute("name", $"Chart {id}")),
                    new XElement(D + "cNvGraphicFramePr")),
                new XElement(D + "xfrm", new XElement(A + "off", new XAttribute("x", 0), new XAttribute("y", 0)),
                    new XElement(A + "ext", new XAttribute("cx", 0), new XAttribute("cy", 0))),
                new XElement(A + "graphic", new XElement(A + "graphicData", new XAttribute("uri", C.NamespaceName),
                    new XElement(C + "chart", new XAttribute(XNamespace.Xmlns + "c", C), new XAttribute(XNamespace.Xmlns + "r", R),
                        new XAttribute(R + "id", $"rId{id}"))))), new XElement(D + "clientData"));
    }

    private static XElement BuildChart(AiFileChart chart, AiFileSheet sheet, string sheetName, CancellationToken ct)
    {
        bool pie = chart.Kind == "pie";
        bool scatter = chart.TimeColumns != null;
        var plot = new XElement(C + "plotArea", new XElement(C + "layout"));
        var graph = new XElement(C + (scatter ? "scatterChart" : chart.Kind + "Chart"));
        if (scatter) graph.Add(Val("scatterStyle", "lineMarker"));
        if (chart.Kind == "bar") graph.Add(Val("barDir", "col"));
        if (!pie && !scatter) graph.Add(Val("grouping", chart.Kind == "bar" ? "clustered" : "standard"));
        graph.Add(Val("varyColors", pie ? 1 : 0));
        int count = chart.RowCount ?? sheet.Rows.Count - chart.FirstRow;
        string Cell(int col, int row) => "$" + Column(col) + "$" + row.ToString(Invariant);
        string Formula(int col, int row) => $"'{sheetName.Replace("'", "''")}'!" + Cell(col, row);
        XElement Range(int column, bool numeric, int length, string formatCode = "General")
        {
            var reference = new XElement(C + (numeric ? "numRef" : "strRef"),
                new XElement(C + "f", Formula(column, chart.FirstRow + 2) + ":" + Cell(column, chart.FirstRow + length + 1)));
            // Excel recomputes uncached ranges when the workbook opens.
            if (length > 4096) return reference;
            var cache = new XElement(C + (numeric ? "numCache" : "strCache"));
            if (numeric) cache.Add(new XElement(C + "formatCode", formatCode));
            cache.Add(Val("ptCount", length));
            for (int offset = 0; offset < length; offset++)
            {
                ct.ThrowIfCancellationRequested();
                object? cell = sheet.Rows[chart.FirstRow + offset][column];
                if (numeric && Number(cell) == null) continue;
                cache.Add(new XElement(C + "pt", new XAttribute("idx", offset), new XElement(C + "v", SpreadsheetText(Text(cell)))));
            }
            reference.Add(cache);
            return reference;
        }
        double firstTime = double.PositiveInfinity, lastTime = double.NegativeInfinity;
        for (int i = 0; i < chart.Values.Count; i++)
        {
            int column = chart.Values[i];
            var series = new XElement(C + "ser", Val("idx", i), Val("order", i),
                new XElement(C + "tx", new XElement(C + "strRef", new XElement(C + "f", Formula(column, 1)),
                    new XElement(C + "strCache", Val("ptCount", 1), new XElement(C + "pt", new XAttribute("idx", 0),
                        new XElement(C + "v", SpreadsheetText(sheet.Headers[column])))))));
            if (chart.Kind == "line") series.Add(new XElement(C + "marker", Val("symbol", "circle"), Val("size", 3)));
            if (chart.TimeColumns is { } times)
            {
                int x = times[i], length = count;
                // A short series ends with empty X/Y pairs. An internal quality break has an X but no Y.
                while (length > 0 && Number(sheet.Rows[chart.FirstRow + length - 1][x]) == null) length--;
                if (length == 0) continue;
                for (int offset = 0; offset < length; offset++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Number(sheet.Rows[chart.FirstRow + offset][x]) is not { } timestamp) continue;
                    firstTime = Math.Min(firstTime, timestamp);
                    lastTime = Math.Max(lastTime, timestamp);
                }
                series.Add(new XElement(C + "xVal", Range(x, true, length, ExcelTimestampFormat)),
                    new XElement(C + "yVal", Range(column, true, length)), Val("smooth", 0));
            }
            else
                series.Add(new XElement(C + "cat", Range(chart.Category, false, count)), new XElement(C + "val", Range(column, true, count)));
            graph.Add(series);
        }
        if (pie)
            graph.Add(new XElement(C + "dLbls", Val("showLegendKey", 0), Val("showVal", 0), Val("showCatName", 0),
                Val("showSerName", 0), Val("showPercent", 1), Val("showBubbleSize", 0)));
        else
            graph.Add(Val("axId", 1), Val("axId", 2));
        plot.Add(graph);
        if (!pie)
        {
            string? timeFormat = null;
            if (scatter)
            {
                double spanDays = lastTime - firstTime;
                if (Math.Floor(firstTime) != Math.Floor(lastTime))
                    timeFormat = spanDays < 1 ? "mm-dd hh:mm:ss" : "mm-dd hh:mm";
                else
                    timeFormat = spanDays < 1.0 / 1440 ? "hh:mm:ss.000" : "hh:mm:ss";
            }
            var xAxis = Axis(scatter ? "valAx" : "catAx", 1, 2, "b", timeFormat);
            if (double.IsFinite(firstTime))
            {
                // Leave room for end markers, including a series with just one sample.
                double padding = Math.Max((lastTime - firstTime) * 0.01, 1.0 / TimeSpan.MillisecondsPerDay);
                xAxis.Element(C + "scaling")!.Add(Val("max", lastTime + padding), Val("min", firstTime - padding));
            }
            plot.Add(xAxis, Axis("valAx", 2, 1, "l"));
        }
        var title = new XElement(C + "title", new XElement(C + "tx", new XElement(C + "rich",
            new XElement(A + "bodyPr"), new XElement(A + "lstStyle"),
            new XElement(A + "p", new XElement(A + "r", new XElement(A + "t", SpreadsheetText(chart.Title)))))));
        return new XElement(C + "chartSpace", new XAttribute(XNamespace.Xmlns + "c", C),
            new XAttribute(XNamespace.Xmlns + "a", A), new XElement(C + "chart", title, plot,
                new XElement(C + "legend", Val("legendPos", pie ? "r" : "b"), Val("overlay", 0)),
                Val("plotVisOnly", 1), Val("dispBlanksAs", "gap")));
    }
    private static XElement Axis(string kind, int id, int cross, string pos, string? formatCode = null)
    {
        var axis = new XElement(C + kind, Val("axId", id), new XElement(C + "scaling", Val("orientation", "minMax")),
            Val("delete", 0), Val("axPos", pos));
        if (pos == "l") axis.Add(new XElement(C + "majorGridlines"));
        if (formatCode != null)
            axis.Add(new XElement(C + "numFmt", new XAttribute("formatCode", formatCode), new XAttribute("sourceLinked", 0)));
        axis.Add(Val("tickLblPos", "nextTo"), Val("crossAx", cross), Val("crosses", "autoZero"));
        return axis;
    }
}
