using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using IPC.Gateway.Ai;

namespace IPC.Gateway.WebHost;

internal sealed record AiFileAttachment(string Id, string FileName, string Format, string MimeType, string Status,
    DateTimeOffset ExpiresAt, long? SizeBytes = null, bool HasPreview = false, string? Error = null);

internal sealed record AiFilePlan
{
    public string Source { get; init; } = "";
    public string Title { get; init; } = "";
    public string[] Formats { get; init; } = [];
    public string[] Paths { get; init; } = [];
    public int? LastMinutes { get; init; }
    public DateTimeOffset From { get; init; }
    public DateTimeOffset To { get; init; }
    public string[] Charts { get; init; } = [];
    public string GroupBy { get; init; } = "";
    public string Aggregation { get; init; } = "count";
    public string[]? Columns { get; init; }
    public string SheetLayout { get; init; } = "combined";

    internal static bool Allowed(ClaimsPrincipal user) => GatewayAiAccess.Has(user, GatewayAiAccess.Use) &&
        GatewayAuthEndpoints.CanViewHistory(user) && GatewayHistoryEndpoints.CanExport(user);

    internal static AiToolDefinition Tool(string[] availableFormats)
    {
        object Strings(object item, int max) => new { type = "array", items = item, maxItems = max, uniqueItems = true };
        var fields = new
        {
            source = new { type = "string", @enum = new[] { "history", "alarms" } },
            title = new { type = "string", description = "Short descriptive filename stem without an extension." },
            formats = Strings(new { type = "string", @enum = availableFormats }, 3),
            paths = Strings(new { type = "string", description = "Exact tag path from the inventory. Required for history; alarms can be unfiltered." }, 6),
            lastMinutes = new { type = "integer", minimum = 1, description = "For a rolling window such as the last five minutes, send 5. The gateway computes both endpoints at the time of the user's question. Omit from and to." },
            from = new { type = "string", format = "date-time", description = "Inclusive timestamp with offset" },
            to = new { type = "string", format = "date-time", description = "Exclusive timestamp with offset" },
            charts = Strings(new { type = "string", @enum = new[] { "line", "bar", "pie" } }, 3),
            groupBy = new { type = "string", @enum = new[] { "tag", "quality", "rule", "state" } },
            aggregation = new { type = "string", @enum = new[] { "count", "latest", "sum", "average" } },
            sheetLayout = new { type = "string", @enum = new[] { "combined", "per-tag" },
                description = "Use per-tag when the user asks for a separate Excel worksheet for each tag. Only for history XLSX. Default: combined." },
            columns = Strings(new { type = "string", description = "History: timestamp,path,value,rawValue,quality,dataType,unit,error,processing. Alarms: timestamp,path,rule,state,value,threshold,message,eventType,source,alarmStatus,processingStatus,recoveredAt." }, 16)
        };
        return new("generate_gateway_file", "Generate files from gateway history or alarms. Use lastMinutes for a rolling window, or both from and to for absolute dates. When the user just asks to draw a trend, use PNG with a line chart so the curve appears in the conversation. Honor any explicitly requested file formats. Ask when dates, pie grouping or its measure are unclear. Use one call for all requested formats of the same dataset. XLSX charts are editable. count counts rows, latest/sum/average summarize numeric history. PNG renders the first requested chart. CSV contains detail rows. The UI handles downloads.",
            JsonSerializer.SerializeToElement(new { type = "object", properties = fields, required = new[] { "source", "title", "formats" }, additionalProperties = false }));
    }

    internal static AiFilePlan Parse(JsonElement args, int maxMinutes, IReadOnlyDictionary<string, AiFileFormat> formats, DateTimeOffset askedAt)
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        var plan = args.Deserialize<AiFilePlan>(json);
        if (plan?.LastMinutes is int minutes)
        {
            if (minutes < 1 || minutes > maxMinutes || args.TryGetProperty("from", out _) || args.TryGetProperty("to", out _))
                throw new GatewayAiException("AI_FILE_RANGE", "文件查询时间范围无效，请选择一个时间段。", 422);
            plan = plan with { From = askedAt.AddMinutes(-minutes), To = askedAt };
        }
        if (plan == null || plan.Source is not ("history" or "alarms") || string.IsNullOrWhiteSpace(plan.Title) ||
            plan.Title.Length > 100 || plan.Formats is not { Length: >= 1 and <= 3 } || !ValidStrings(plan.Formats, 12) ||
            plan.Paths == null || plan.Paths.Length > 6 || !ValidStrings(plan.Paths, 512) || plan.Source == "history" && plan.Paths.Length == 0 ||
            plan.Charts == null || plan.Charts.Length > 3 || !ValidStrings(plan.Charts, 8) || plan.Charts.Any(x => x is not ("pie" or "line" or "bar")) ||
            plan.SheetLayout is not ("combined" or "per-tag") ||
            plan.SheetLayout == "per-tag" && (plan.Source != "history" || !plan.Formats.Contains("xlsx")) ||
            plan.Columns is { Length: > 16 } || plan.Columns != null && !ValidStrings(plan.Columns, 24) ||
            plan.Source == "alarms" && (plan.Charts.Contains("line") || plan.Aggregation != "count" || plan.GroupBy is not ("" or "tag" or "rule" or "state")) ||
            plan.Source == "history" && (plan.GroupBy is not ("" or "tag" or "quality") || plan.Aggregation is not ("latest" or "sum" or "average" or "count")) ||
            (plan.LastMinutes == null && (!ExplicitOffset("from") || !ExplicitOffset("to"))) ||
            plan.To <= plan.From || (plan.To - plan.From).TotalMinutes > maxMinutes)
            throw new GatewayAiException("AI_FILE_INPUT", "导出参数无效，请检查数据来源、时间范围、点位和图表设置。", 422);
        var availableColumns = plan.Source == "history" ? GatewayAiFileData.HistoryColumns : GatewayAiFileData.AlarmColumns;
        if (plan.Columns?.Except(availableColumns, StringComparer.Ordinal).Any() == true ||
            plan.Aggregation == "latest" && plan.GroupBy == "quality")
            throw new GatewayAiException("AI_FILE_INPUT","该数据源不支持所选列或统计方式。",422);
        if (plan.Formats.Any(format => !formats.ContainsKey(format)))
            throw new GatewayAiException("AI_FILE_FORMAT", "当前模型无法使用所选文件格式的生成器。", 422);
        return plan;

        bool ExplicitOffset(string field) => args.TryGetProperty(field, out var time) && time.ValueKind == JsonValueKind.String &&
            time.GetString() is { Length: >= 16 } value && (value.EndsWith('Z') || value.Length >= 6 &&
                value[^6] is '+' or '-' && value[^3] == ':');
        static bool ValidStrings(string[] values, int max) => values.All(s => !string.IsNullOrWhiteSpace(s) && s.Length <= max && !s.Any(char.IsControl)) &&
            values.Distinct(StringComparer.OrdinalIgnoreCase).Count() == values.Length;
    }
}
