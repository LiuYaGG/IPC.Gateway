using System.Text.Json;
using IPC.Gateway.Ai;
using IPC.Gateway.Core.Gateway;
using IPC.Runtime.Engine;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiReadTools
{
    private const string AuditQueryTool = "read_gateway_audit";
    private const string AcquisitionQueryTool = "read_gateway_acquisition";
    private const string AcquisitionTraceTool = "start_gateway_acquisition_trace";
    private const string PointTableCheckTool = "check_gateway_point_table";
    private static readonly SemaphoreSlim AuditReadSlots = new(2, 2);

    private static AiToolDefinition AuditReadDefinition() => ReadTool(AuditQueryTool,
        "Read audit log entries, newest first, for an explicit time range. Use nextPage and keep all filters and the range unchanged while paging. Raw request details and credentials are omitted.",
        new
        {
            from = QueryTime("Inclusive start"), to = QueryTime("Inclusive end"),
            target = QueryString("Case-insensitive target substring."),
            userName = QueryString("Case-insensitive operator name substring."),
            outcome = QueryString("Exact outcome, such as Success, Failed or Denied."),
            page = new { type = "integer", minimum = 1, maximum = 500 },
            limit = new { type = "integer", minimum = 1, maximum = 32 }
        }, "from", "to");

    private static AiToolDefinition AcquisitionReadDefinition() => ReadTool(AcquisitionQueryTool,
        "Read a configured device's measured acquisition statistics. Use slow-tags for missed deadlines and gaps with error reasons, batches for batch impact, events for read/isolation events, connections for outages, or trace to inspect a started trace. Each result reports its observation window.",
        new
        {
            deviceId = QueryString("Exact device ID from inventory."),
            section = new { type = "string", @enum = new[] { "overview", "slow-tags", "batches", "events", "connections", "trace" } },
            periodMs = new { type = "integer", minimum = 1, maximum = 86400000 },
            slowSort = new { type = "string", @enum = new[] { "misses", "gap" } },
            limit = new { type = "integer", minimum = 1, maximum = 24 }
        }, "deviceId");

    private static AiToolDefinition AcquisitionTraceDefinition() => ReadTool(AcquisitionTraceTool,
        "Start a temporary passive acquisition timing trace for one configured readable tag only when the user asks for it. This observes normal scans. Use read_gateway_acquisition section trace on a later turn to see queue and read durations.",
        new { deviceId = QueryString("Exact device ID from inventory."), tagId = QueryString("Exact tag ID from inventory.") },
        "deviceId", "tagId");

    private static AiToolDefinition PointTableCheckDefinition() => ReadTool(PointTableCheckTool,
        "Run the existing point-table preflight on configured tags without an input document. Select the exact channel and device, and optionally a group. Returns validation counts and up to 24 detailed issues. This does not read or write the PLC.",
        new { channelId = QueryString("Exact channel ID."), deviceId = QueryString("Exact device ID."),
            groupId = QueryString("Optional exact group ID to limit the check.") }, "channelId", "deviceId");

    private static AiToolDefinition ReadTool(string name, string description, object properties, params string[] required) =>
        new(name, description, JsonSerializer.SerializeToElement(new { type = "object", properties, required, additionalProperties = false }));

    private async Task<AiModelQueryResult> ReadModelAuditAsync(ModelAuditOptions options, int maxMinutes, CancellationToken ct)
    {
        var (from, to) = QueryTimeRange(options.From, options.To, maxMinutes);
        ValidateQueryText(options.Target, 256, "target");
        ValidateQueryText(options.UserName, 128, "userName");
        ValidateQueryText(options.Outcome, 48, "outcome");
        int page = options.Page ?? 1;
        int limit = options.Limit ?? 16;
        if (page is < 1 or > 500 || limit is < 1 or > 32)
            throw new ModelQueryArgumentException("Use a page from 1 to 500 and a limit from 1 to 32.");
        if (!await AuditReadSlots.WaitAsync(0, ct))
            return QueryError("audit", "busy", "Audit queries are busy. Try again shortly.");

        int offset = (page - 1) * limit;
        var filter = new GatewayAuditLogQuery
        {
            FromTime = from.UtcDateTime, ToTime = to.UtcDateTime, Offset = offset, Limit = limit,
            Target = options.Target ?? "", UserName = options.UserName ?? "", Outcome = options.Outcome ?? ""
        };
        var result = await QueryAsync().WaitAsync(ct);
        var rows = result.Offset == offset ? result.Items : [];
        var items = rows.Select(row => new
        {
            At = UtcOrNull(row.Timestamp), Action = Clip(row.Action, 100), Target = Clip(row.Target, 240),
            Outcome = Clip(row.Outcome, 48), User = Clip(row.UserName, 128), Role = Clip(row.Role, 64),
            Source = Clip(row.Source, 56), Error = Clip(row.ErrorMessage, 384)
        }).ToArray();
        var evidence = rows.Select((row, index) => new AiEvidence("audit", items[index].Action,
            $"audit:{row.Timestamp.ToUniversalTime().Ticks}:{Clip(row.TraceId, 96)}:{offset + index}",
            items[index].At, items[index].Target)).ToArray();
        return QueryResult("audit", new
        {
            Status = "ok", From = from, To = to, Page = page, Limit = limit, result.TotalCount,
            NextPage = page < 500 && result.Offset == offset && result.HasMore ? page + 1 : (int?)null, Items = items
        }, evidence);

        async Task<GatewayAuditLogQueryResult> QueryAsync()
        {
            try { return await GatewayAuditLog.ReadPageAsync(filter, services.GetRequiredService<IGatewayAuditLogStore>()); }
            finally { AuditReadSlots.Release(); }
        }
    }

    private AiModelQueryResult ReadAcquisition(ModelAcquisitionOptions options, CancellationToken ct)
    {
        ValidateQueryText(options.DeviceId, 256, "deviceId");
        string section = options.Section ?? "overview";
        int limit = options.Limit ?? 12;
        if (options.DeviceId == null || options.PeriodMs is <= 0 or > 86400000 ||
            options.SlowSort is not (null or "misses" or "gap") || limit is < 1 or > 24)
            throw new ModelQueryArgumentException("Supply a device ID and valid acquisition options.");
        var device = gateway.CurrentProject.Devices.FirstOrDefault(item => Same(item.Id, options.DeviceId));
        if (device == null || gateway.Runtime is not RuntimeEngine runtime ||
            runtime.GetAcquisitionReport(device.Id, options.PeriodMs, options.SlowSort) is not { } report)
            return QueryError("diagnostic", "notFound", "Acquisition data for that device is unavailable.");

        ct.ThrowIfCancellationRequested();
        object details = section switch
        {
            "overview" => new { report.Periods, report.Expected, report.OnTime, report.Late, report.Failed, report.Missed,
                report.OnTimePercent, report.MaxGapMs, report.P95GapMs, report.IsolatedCount },
            "slow-tags" => new { Available = report.SlowTags.Length, Items = report.SlowTags.Take(limit).Select(tag => new
                {
                    tag.TagId, tag.PeriodMs, tag.Expected, tag.OnTime, tag.Late, tag.Failed, tag.Missed, tag.MaxGapMs,
                    tag.GapStartUtc, tag.GapEndUtc, tag.GapOngoing, tag.GapEndReason, Error = Clip(tag.GapError, 320)
                }) },
            "batches" => new { Available = report.Batches.Length, Items = report.Batches.OrderByDescending(item => item.TimestampUtc).Take(limit) },
            "events" => new { Available = report.Events.Length, Items = report.Events.OrderByDescending(item => item.TimestampUtc).Take(limit)
                .Select(item => new { item.TimestampUtc, item.Kind, item.TagId, item.Address, Message = Clip(item.Message, 320) }) },
            "connections" => new { Available = report.ConnectionIncidents.Length, Items = report.ConnectionIncidents
                .OrderByDescending(item => item.StartedUtc).Take(limit)
                .Select(item => new { item.StartedUtc, item.RecoveredUtc, Message = Clip(item.Message, 320) }) },
            "trace" => new { report.Trace },
            _ => throw new ModelQueryArgumentException("Use overview, slow-tags, batches, events, connections or trace.")
        };
        var evidence = new AiEvidence("diagnostic", device.Name, $"acquisition:{device.Id}:{section}:{report.ObservedAtUtc:O}",
            UtcOrNull(report.ObservedAtUtc), DeviceId: device.Id, ChannelId: device.ChannelId);
        return QueryResult("diagnostic", new
        {
            Status = "ok", report.DeviceId, Device = device.Name, Section = section, report.ObservedSinceUtc,
            report.ObservedAtUtc, report.WindowSeconds, report.ToleranceMs, options.PeriodMs, Details = details
        }, [evidence]);
    }

    private AiModelQueryResult StartAcquisitionTrace(ModelTraceOptions options, CancellationToken ct)
    {
        ValidateQueryText(options.DeviceId, 256, "deviceId");
        ValidateQueryText(options.TagId, 256, "tagId");
        if (options.DeviceId == null || options.TagId == null)
            throw new ModelQueryArgumentException("Supply the exact device and tag IDs.");
        if (gateway.Runtime is not RuntimeEngine runtime)
            return QueryError("diagnostic", "unavailable", "Acquisition is unavailable on this node.");
        ct.ThrowIfCancellationRequested();
        var trace = runtime.StartAcquisitionTrace(options.DeviceId, options.TagId, out bool busy);
        if (trace == null) return QueryError("diagnostic", busy ? "busy" : "notFound", busy
            ? "This device already has an active trace for another tag."
            : "The device or enabled readable tag was not found.");
        return QueryResult("diagnostic", new { Status = "started", options.DeviceId, Trace = trace });
    }

    private AiModelQueryResult CheckConfiguredPointTable(ModelPointOptions options, CancellationToken ct)
    {
        if (options.ChannelId == null || options.DeviceId == null || options.GroupId?.Length == 0 ||
            options.TagId != null || options.Path != null || options.Page != null || options.Limit != null)
            throw new ModelQueryArgumentException("Supply the configured channel and device IDs, with an optional group ID.");
        var project = gateway.GetProjectWithRevision(out string revision);
        var device = project.Devices.FirstOrDefault(item => Same(item.Id, options.DeviceId) && Same(item.ChannelId, options.ChannelId));
        if (device == null || options.GroupId != null && !device.Groups.Any(group => Same(group.Id, options.GroupId)))
            return QueryError("config", "notFound", "The requested device or group was not found.");
        var report = TagPreflight.Run(project, device.ChannelId, device.Id, options.GroupId, null, revision, ct);
        var at = clock.GetUtcNow();
        return QueryResult("config", new
        {
            Status = "ok", report.Revision, report.Checked, report.Errors, report.Warnings,
            Items = report.Issues.OrderBy(issue => issue.Severity == "error" ? 0 : 1).Take(24).Select(issue => new
            {
                issue.Severity, issue.Code, Path = Clip(issue.Path, 256), Address = Clip(issue.Address, 160),
                Detail = Clip(issue.Detail, 320), issue.TagId, issue.GroupId
            })
        }, [new("config", device.Name, $"preflight:{device.Id}:{options.GroupId}:{revision}", at, DeviceId: device.Id,
            ChannelId: device.ChannelId, GroupId: options.GroupId)]);
    }

    private sealed record ModelAuditOptions(string? From, string? To, string? Target, string? UserName, string? Outcome,
        int? Page, int? Limit);

    private sealed record ModelAcquisitionOptions(string? DeviceId, string? Section, int? PeriodMs, string? SlowSort, int? Limit);

    private sealed record ModelTraceOptions(string? DeviceId, string? TagId);
}
