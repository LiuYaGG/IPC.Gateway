using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using IPC.EdgeGateway;
using IPC.Gateway.Ai;

namespace IPC.Gateway.WebHost;

internal sealed record AiModelQueryResult(string ScopeKind, string Json, IReadOnlyList<AiEvidence> Evidence);

internal sealed partial class GatewayAiReadTools
{
    private const string InventoryQueryTool = "list_gateway_inventory";
    private const string CurrentQueryTool = "read_gateway_current_values";
    private const string HistoryQueryTool = "read_gateway_tag_history";
    private const string AlarmQueryTool = "read_gateway_alarms";

    private static readonly JsonSerializerOptions ModelQueryJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 6
    };

    private static readonly AiToolDefinition[] ReadQueries =
    [
        CreateQueryTool(InventoryQueryTool,
            "Look up configured channels, devices, groups or tags. Use exact IDs from one result to scope the next lookup. Names and IDs are separate fields. Returns the exact matching count, including when countOnly is true.",
            ["level"], 32,
            ("level", new { type = "string", @enum = new[] { "channel", "device", "group", "tag" } }),
            ("search", QueryString("Case-insensitive substring of configured name, full path or protocol.")),
            ("countOnly", new { type = "boolean" }),
            ("snapshot", QueryString("Copy the configuration snapshot from the preceding page."))),
        CreateQueryTool(CurrentQueryTool,
            "Read cached runtime values for explicitly scoped configured tags. Supply a hardware scope ID, tag ID or exact tag path. The response distinguishes an unavailable snapshot from a value.",
            [], 32, ("snapshot", QueryString("Copy the configuration snapshot from the preceding page."))),
        CreateQueryTool(HistoryQueryTool,
            "Read raw stored samples for one tag, newest first. Supply an exact escaped tag path or channelId, deviceId, groupId and tagId together. Use a bounded explicit time range.",
            ["from", "to"], 64,
            ("from", QueryTime("Inclusive start")),
            ("to", QueryTime("Exclusive end")),
            ("snapshot", QueryString("Copy the history snapshot from the preceding page."))),
        CreateQueryTool(AlarmQueryTool,
            "Read raw alarm journal records for a bounded time range, or a single exact eventId. Optional IDs narrow the selection. A path must be the exact path of a configured tag.",
            [], 32,
            ("from", QueryTime("Inclusive start")),
            ("to", QueryTime("Inclusive end")),
            ("eventId", QueryString("Exact alarm event ID.")),
            ("snapshot", new { type = "integer", minimum = 0, description = "Copy the journal snapshot from the preceding page." })),
        AuditReadDefinition(), AcquisitionReadDefinition(), AcquisitionTraceDefinition(), PointTableCheckDefinition(),
        ScriptDatabaseReadDefinition()
    ];

    internal static IReadOnlyList<AiToolDefinition> ModelQueryDefinitions(ClaimsPrincipal user) =>
        GatewayAiAccess.Has(user, GatewayAiAccess.Use)
            ? ReadQueries.Where(tool => GatewayAiAccess.CanReadEvidence(user, ModelQueryScope(tool.Name)!)).ToArray()
            : [];

    internal static string? ModelQueryScope(string name) => name switch
    {
        InventoryQueryTool => "config",
        CurrentQueryTool => "tag",
        HistoryQueryTool => "history",
        AlarmQueryTool => "alarm",
        AuditQueryTool => "audit",
        AcquisitionQueryTool or AcquisitionTraceTool => "diagnostic",
        PointTableCheckTool => "config",
        ScriptDatabaseQueryTool => "script-database",
        _ => null
    };

    internal async Task<AiModelQueryResult?> QueryModelAsync(ClaimsPrincipal user, string name, string arguments,
        int maxHistoryMinutes, CancellationToken ct)
    {
        string? scope = ModelQueryScope(name);
        if (scope == null) return null;
        if (!GatewayAiAccess.Has(user, GatewayAiAccess.Use) || !GatewayAiAccess.CanReadEvidence(user, scope))
            return QueryError(scope, "denied", "This account cannot read these gateway records.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            if (arguments.Length is 0 or > 4096) throw new JsonException();
            return name switch
            {
                InventoryQueryTool => ListModelInventory(ReadQuery<ModelInventoryOptions>(arguments), deadline.Token),
                CurrentQueryTool => ReadModelCurrent(ReadQuery<ModelCurrentOptions>(arguments), deadline.Token),
                HistoryQueryTool => await ReadModelHistoryAsync(ReadQuery<ModelHistoryOptions>(arguments), maxHistoryMinutes, deadline.Token),
                AlarmQueryTool => await ReadModelAlarmsAsync(user, ReadQuery<ModelAlarmOptions>(arguments), maxHistoryMinutes, deadline.Token),
                AuditQueryTool => await ReadModelAuditAsync(DeserializeOptions<ModelAuditOptions>(arguments), maxHistoryMinutes, deadline.Token),
                AcquisitionQueryTool => ReadAcquisition(DeserializeOptions<ModelAcquisitionOptions>(arguments), deadline.Token),
                AcquisitionTraceTool => StartAcquisitionTrace(DeserializeOptions<ModelTraceOptions>(arguments), deadline.Token),
                PointTableCheckTool => CheckConfiguredPointTable(ReadQuery<ModelPointOptions>(arguments), deadline.Token),
                ScriptDatabaseQueryTool => await ReadScriptDatabaseAsync(user, DeserializeOptions<ModelScriptDatabaseOptions>(arguments), deadline.Token),
                _ => null
            };
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (ModelQueryArgumentException ex) { return QueryError(scope, "invalidArguments", ex.Message); }
        catch (JsonException) { return QueryError(scope, "invalidArguments", "Supply a JSON object containing only the tool's declared parameters."); }
        catch (HistorySnapshotExpiredException) { return QueryError(scope, "snapshotExpired", "Restart at page 1 to obtain a new snapshot."); }
        catch (HistoryPathConflictException) { return QueryError(scope, "ambiguous", "More than one stored tag has this path. Specify its full ID tuple."); }
        catch (HistoryIndexUnavailableException) { return QueryError(scope, "unavailable", "The history index is unavailable."); }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            return QueryError(scope, "timeout", "The gateway did not complete the query in time.");
        }
        catch (Exception ex)
        {
            log.LogWarning("Gateway assistant query {Query} failed ({ErrorType}).", name, ex.GetType().Name);
            return QueryError(scope, "unavailable", "The gateway could not complete this query.");
        }
    }

    private static T ReadQuery<T>(string json) where T : ModelPointOptions
    {
        var options = DeserializeOptions<T>(json);
        ValidateQueryText(options.ChannelId, 256, "channelId");
        ValidateQueryText(options.DeviceId, 256, "deviceId");
        ValidateQueryText(options.GroupId, 256, "groupId", allowEmpty: true);
        ValidateQueryText(options.TagId, 256, "tagId");
        ValidateQueryText(options.Path, 2048, "path");
        return options;
    }

    private static T DeserializeOptions<T>(string json) where T : class =>
        JsonSerializer.Deserialize<T>(json, ModelQueryJson) ?? throw new JsonException();

    private static void ValidateQueryText(string? value, int maxLength, string field, bool allowEmpty = false)
    {
        if (value != null && (value.Length > maxLength || value.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(value) && !(allowEmpty && value.Length == 0)))
            throw new ModelQueryArgumentException($"Invalid {field}.");
    }

    private static (int Page, int Limit) QueryPagination(ModelPointOptions options, int defaultLimit, int maxLimit,
        bool hasSnapshot)
    {
        int page = options.Page ?? 1;
        int limit = options.Limit ?? defaultLimit;
        if (page < 1 || limit < 1 || limit > maxLimit)
            throw new ModelQueryArgumentException($"Use a one-based page and a limit from 1 to {maxLimit}.");
        if (page > 1 && !hasSnapshot)
            throw new ModelQueryArgumentException("Copy the snapshot from the first page when requesting a later page.");
        return (page, limit);
    }

    private static int? NextQueryPage(int page, int limit, long total) =>
        page < int.MaxValue && (long)page * limit < total ? page + 1 : null;

    private static AiModelQueryResult QueryResult(string scope, object body, IReadOnlyList<AiEvidence>? records = null) =>
        new(scope, Serialize(body), records ?? []);

    private static AiModelQueryResult QueryError(string scope, string status, string error) =>
        QueryResult(scope, new { Status = status, Error = error });

    private static AiToolDefinition CreateQueryTool(string name, string description, string[] required, int maxLimit,
        params (string Name, object Definition)[] extras)
    {
        var properties = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["channelId"] = QueryString("Exact configured channel ID."),
            ["deviceId"] = QueryString("Exact configured device ID."),
            ["groupId"] = QueryString("Exact configured group ID. Use an empty string for tags directly under a device."),
            ["tagId"] = QueryString("Exact configured tag ID."),
            ["path"] = QueryString("Exact full path as returned by inventory."),
            ["page"] = new { type = "integer", minimum = 1, description = "One-based page. Start at 1 and follow nextPage." },
            ["limit"] = new { type = "integer", minimum = 1, maximum = maxLimit, description = "Page size. Keep it fixed while paging." }
        };
        foreach (var (key, definition) in extras) properties.Add(key, definition);
        return new(name, description, JsonSerializer.SerializeToElement(new
        {
            type = "object", properties, required, additionalProperties = false
        }));
    }

    private static object QueryString(string description) => new { type = "string", description };
    private static object QueryTime(string description) =>
        QueryString(description + " as an ISO 8601 timestamp with an explicit UTC offset or Z.");

    private sealed class ModelQueryArgumentException(string message) : Exception(message);

    private record ModelPointOptions(string? ChannelId, string? DeviceId, string? GroupId, string? TagId,
        string? Path, int? Page, int? Limit);

    private sealed record ModelInventoryOptions(string? ChannelId, string? DeviceId, string? GroupId, string? TagId,
        string? Path, int? Page, int? Limit, string? Level, string? Search, string? Snapshot, bool CountOnly)
        : ModelPointOptions(ChannelId, DeviceId, GroupId, TagId, Path, Page, Limit);

    private sealed record ModelCurrentOptions(string? ChannelId, string? DeviceId, string? GroupId, string? TagId,
        string? Path, int? Page, int? Limit, string? Snapshot)
        : ModelPointOptions(ChannelId, DeviceId, GroupId, TagId, Path, Page, Limit);

    private sealed record ModelHistoryOptions(string? ChannelId, string? DeviceId, string? GroupId, string? TagId,
        string? Path, int? Page, int? Limit, string? From, string? To, string? Snapshot)
        : ModelPointOptions(ChannelId, DeviceId, GroupId, TagId, Path, Page, Limit);

    private sealed record ModelAlarmOptions(string? ChannelId, string? DeviceId, string? GroupId, string? TagId,
        string? Path, int? Page, int? Limit, string? From, string? To, long? Snapshot, string? EventId)
        : ModelPointOptions(ChannelId, DeviceId, GroupId, TagId, Path, Page, Limit);
}
