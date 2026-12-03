using System.IO.Compression;
using System.Text.Json;
using IPC.Gateway.Core.Infrastructure.Persistence;

namespace IPC.Gateway.WebHost;

internal sealed class GatewayAiMcpExcel(GatewayAiMcpPackages packages, GatewayAiMcpClient client, ILogger<GatewayAiMcpExcel> log)
{
    private const string Workbook = "report.xlsx";
    private const string TimestampFormat = "yyyy-mm-dd hh:mm:ss.000";

    public async Task RenderAsync(AiFileDocument document, Stream output, CancellationToken token)
    {
        string jobs = Path.Combine(packages.Root, "reports");
        Directory.CreateDirectory(jobs);
        string jobId = Guid.NewGuid().ToString("N");
        string job = Path.Combine(jobs, jobId);
        Directory.CreateDirectory(job);
        try
        {
            await using var session = await client.OpenAsync(packages.ExcelTarget(job), token);
            var names = new List<string>();
            foreach (var sheet in document.Sheets)
                names.Add(GatewayAiFileRenderer.SheetName(sheet.Name, names));
            string? chartsSheet = document.Charts.Count == 0 ? null :
                GatewayAiFileRenderer.SheetName(names.Any(name => name.Any(c => c >= '\u3400')) ? "图表" : "Charts", names);
            if (chartsSheet != null) names.Add(chartsSheet);
            await Tool("create_workbook", new { path = Workbook, sheets = names });
            for (int i = 0; i < document.Sheets.Count; i++)
            {
                var sheet = document.Sheets[i];
                string sheetName = names[i];
                await WriteRows(sheetName, 1, [sheet.Headers]);
                var pending = new List<IReadOnlyList<object?>>();
                int rowsWritten = 0, characters = 0;
                foreach (var row in sheet.Rows)
                {
                    token.ThrowIfCancellationRequested();
                    var cells = row.Select(WorkbookCell).ToArray();
                    int size = cells.Sum(value => value is string text ? text.Length + 6 : 32);
                    if (pending.Count > 0 && (characters + size > 420_000 || pending.Count * sheet.Headers.Count >= 8000))
                    {
                        await WriteRows(sheetName, rowsWritten + 2, pending);
                        rowsWritten += pending.Count;
                        pending.Clear();
                        characters = 0;
                    }
                    pending.Add(cells);
                    characters += size;
                }
                if (pending.Count > 0) await WriteRows(sheetName, rowsWritten + 2, pending);
            }
            for (int i = 0; i < document.Charts.Count; i++)
            {
                var chart = document.Charts[i];
                var sheet = document.Sheets[chart.Sheet];
                string sourceName = names[chart.Sheet];
                int first = chart.FirstRow + 2, count = chart.RowCount ?? sheet.Rows.Count - chart.FirstRow;
                string Qualified(string range) => $"'{sourceName.Replace("'", "''")}'!{range}";
                string Range(int column, int length) => Qualified($"{GatewayAiFileRenderer.Column(column)}{first}:{GatewayAiFileRenderer.Column(column)}{first + length - 1}");
                string kind = chart.TimeColumns != null ? "scatter" : chart.Kind == "bar" ? "column" : chart.Kind;
                var series = new List<object>();
                for (int column = 0; column < chart.Values.Count; column++)
                {
                    int values = chart.Values[column];
                    int category = chart.TimeColumns?[column] ?? chart.Category;
                    int length = count;
                    if (chart.TimeColumns != null)
                    {
                        while (length > 0 && sheet.Rows[chart.FirstRow + length - 1][category] == null) length--;
                        if (length == 0) continue;
                        string axis = GatewayAiFileRenderer.Column(category);
                        await Tool("format_range", new { path = Workbook, sheet = sourceName,
                            range = $"{axis}{first}:{axis}{first + length - 1}", style = new { number_format = TimestampFormat } });
                    }
                    series.Add(new { values = Range(values, length), categories = Range(category, length),
                        name = Qualified($"{GatewayAiFileRenderer.Column(values)}1") });
                }
                object options = kind == "scatter" ? new { title = chart.Title, scatter_style = "lines_markers",
                    x_axis = new { number_format = "mm-dd hh:mm:ss" } } :
                    kind == "line" ? new { title = chart.Title, markers = true } : new { title = chart.Title };
                await Tool("create_chart", new { path = Workbook, sheet = chartsSheet, chart_type = kind,
                    at = $"A{1 + i * 25}", options, series });
            }
            string file = Path.Combine(job, Workbook);
            await using var content = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
            if (content.Length == 0 || content.Length > GatewayAiArchive.MaxFileBytes)
                throw new InvalidDataException("AI_FILE_SIZE");
            using (var zip = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true))
                if (zip.GetEntry("xl/workbook.xml") == null) throw new InvalidDataException("The MCP tool did not return a workbook.");
            content.Position = 0;
            await content.CopyToAsync(output, token);

            Task WriteRows(string sheet, int row, IReadOnlyList<IReadOnlyList<object?>> rows) =>
                Tool("write_range", new { path = Workbook, sheet, at = $"A{row}", rows });

            async Task Tool(string name, object arguments)
            {
                var result = await session.CallAsync(name, JsonSerializer.SerializeToElement(arguments, GatewayAiFileGenerators.Json), token);
                if (result.TryGetProperty("isError", out var failed) && failed.ValueKind == JsonValueKind.True)
                {
                    log.LogWarning("Excel MCP Server reported a tool error during {Tool}.", name);
                    throw new GatewayAiException("AI_MCP_EXCEL", "Excel MCP 工具无法生成此报表，请检查工作表、时间范围和图表选项。", 422);
                }
            }
        }
        finally
        {
            try
            {
                if (Path.GetRelativePath(jobs, job) == jobId && Directory.Exists(job))
                    Directory.Delete(job, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { log.LogWarning(error, "Unable to clean the temporary Excel MCP report directory."); }
        }
    }

    // The upstream writer recognizes strings beginning with '=' as formulas.
    // History and alarm values are data and may contain characters with special meaning to Excel.
    private static object? WorkbookCell(object? value)
    {
        if (value is not string text) return value;
        var escaped = GatewayAiFileRenderer.SpreadsheetText(text);
        return escaped.StartsWith('=') ? "'" + escaped : escaped;
    }
}
