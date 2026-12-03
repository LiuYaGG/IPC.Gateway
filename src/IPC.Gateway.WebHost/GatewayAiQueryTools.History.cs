using System.Globalization;
using System.Security.Claims;
using IPC.EdgeGateway;
using IPC.Gateway.Core.Gateway;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiReadTools
{
    private async Task<AiModelQueryResult> ReadModelHistoryAsync(ModelHistoryOptions options, int maxHistoryMinutes,
        CancellationToken ct)
    {
        var (from, to) = QueryTimeRange(options.From, options.To, maxHistoryMinutes);
        ValidateModelPath(options.Path);
        ValidateQueryText(options.Snapshot, 256, "snapshot");
        if (options.Path == null && (options.ChannelId == null || options.DeviceId == null ||
            options.GroupId == null || options.TagId == null))
            throw new ModelQueryArgumentException("Specify a tag path or all of channelId, deviceId, groupId and tagId.");
        var (page, limit) = QueryPagination(options, 32, 64, options.Snapshot != null);
        var filter = new HistoryValueFilter(options.Path ?? "", from, to, ChannelId: options.ChannelId,
            DeviceId: options.DeviceId, GroupId: options.GroupId, TagId: options.TagId);
        var data = await gateway.HistoryValueQueries.QueryAsync(filter, page, limit, options.Snapshot, ct);
        var rows = data.Items.Select(row => new
        {
            row.Timestamp, row.Path, row.ChannelId, row.DeviceId, row.GroupId, row.TagId,
            Value = ClipNullable(row.ValueText, 512), RawValue = ClipNullable(row.RawValueText, 512),
            ValueTruncated = row.ValueText?.Length > 512 || row.RawValueText?.Length > 512,
            row.Quality, row.DataType, Unit = ClipNullable(row.Unit, 64), ProcessingType = row.EdgeProcessingType,
            HasError = !string.IsNullOrEmpty(row.ErrorMessage)
        }).ToArray();
        var body = new
        {
            Status = "ok", From = from, To = to, TotalCount = data.Total, data.Page, Limit = data.PageSize, data.Snapshot,
            NextPage = NextQueryPage(page, limit, data.Total), Items = rows
        };
        IReadOnlyList<AiEvidence> references = [];
        if (data.Items.FirstOrDefault() is { } row)
        {
            var point = new GatewayPointIdentity(row.ChannelId, row.DeviceId, row.GroupId, row.TagId, row.Path);
            string source = $"history:{row.ChannelId}/{row.DeviceId}/{row.GroupId}/{row.TagId}@{from:O}/{to:O}";
            references = [ModelPointReference("history", row.Path, point, row.Timestamp,
                Serialize(new { From = from, To = to, data.Total, data.Page, data.PageSize }), source)];
        }
        return QueryResult("history", body, references);
    }

    private async Task<AiModelQueryResult> ReadModelAlarmsAsync(ClaimsPrincipal user, ModelAlarmOptions options,
        int maxHistoryMinutes, CancellationToken ct)
    {
        ValidateQueryText(options.EventId, 256, "eventId");
        ValidateModelPath(options.Path);
        if (options.Snapshot < 0) throw new ModelQueryArgumentException("Invalid alarm snapshot.");
        DateTimeOffset? from = null, to = null;
        if (options.From != null || options.To != null || options.EventId == null)
            (from, to) = QueryTimeRange(options.From, options.To, maxHistoryMinutes);
        var (page, limit) = QueryPagination(options, 16, 32, options.Snapshot.HasValue);
        var filter = new GatewayAlarmQuery
        {
            EventId = options.EventId, From = from, To = to, ChannelId = options.ChannelId, DeviceId = options.DeviceId,
            GroupId = options.GroupId, TagId = options.TagId, Snapshot = options.Snapshot
        };
        if (options.Path != null)
        {
            if (!GatewayAuthEndpoints.CanViewDevices(user))
                return QueryError("alarm", "denied", "A configured path lookup requires device view access. Filter by known IDs or eventId.");
            var points = PageConfiguration(options, null, InventoryKind.Tag, null, 1, 2, ct)!;
            if (points.Total != 1)
                return QueryError("alarm", points.Total == 0 ? "notFound" : "ambiguous",
                    "Exactly one configured tag path is required. Use its full path or filter by IDs.");
            var point = ModelPointIdentity(points.Items[0]);
            filter = filter with { ChannelId = point.ChannelId, DeviceId = point.DeviceId, GroupId = point.GroupId, TagId = point.TagId };
        }

        var data = await Task.Run(() => gateway.AlarmJournal.ReadPage(page, limit, query: filter, cancellationToken: ct), ct);
        if (options.Snapshot.HasValue && options.Snapshot != data.Snapshot)
            return QueryError("alarm", "snapshotExpired", "Restart at page 1 to obtain a new snapshot.");
        var items = data.Items.Select(alarm => new
        {
            alarm.Timestamp, alarm.EventId, alarm.Source, alarm.EventType,
            alarm.ChannelId, alarm.DeviceId, alarm.GroupId, alarm.TagId,
            Path = string.IsNullOrWhiteSpace(alarm.TagName) ? null :
                HistoryValuePath.Build(alarm.ChannelName, alarm.DeviceName,
                    string.IsNullOrEmpty(alarm.GroupId) ? null : alarm.GroupName, alarm.TagName),
            Rule = ClipNullable(alarm.RuleName, 192), PreviousState = alarm.DisplayPreviousState, State = alarm.DisplayState,
            alarm.AlarmStatus, alarm.ProcessingStatus, alarm.Value, alarm.Threshold, Message = ClipNullable(alarm.Message, 300),
            alarm.RecoveredAtUtc, alarm.RecoveryValue
        }).ToArray();
        return QueryResult("alarm", new
        {
            Status = "ok", From = from, To = to, TotalCount = data.Total, Page = page, Limit = limit, data.Snapshot,
            NextPage = NextQueryPage(page, limit, data.Total), Items = items
        }, data.Items.Select(alarm => GatewayAiEvidence.AlarmEvidence(alarm)).ToArray());
    }

    private static void ValidateModelPath(string? path)
    {
        if (path != null && !HistoryValuePath.IsValid(path))
            throw new ModelQueryArgumentException("Use the exact escaped tag path returned by inventory.");
    }

    private static (DateTimeOffset From, DateTimeOffset To) QueryTimeRange(string? from, string? to, int maxHistoryMinutes)
    {
        int minutes = Math.Clamp(maxHistoryMinutes, 1, 1440 * 7);
        var begin = ParseQueryTime(from);
        var end = ParseQueryTime(to);
        if (begin >= end || end - begin > TimeSpan.FromMinutes(minutes))
            throw new ModelQueryArgumentException($"Use an increasing time range spanning at most {minutes} minutes.");
        return (begin, end);
    }

    private static DateTimeOffset ParseQueryTime(string? value)
    {
        if (value == null || !value.EndsWith('Z') && !(value.Length >= 6 && value[^6] is '+' or '-' && value[^3] == ':') ||
            !DateTimeOffset.TryParseExact(value, ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mmK"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var result))
            throw new ModelQueryArgumentException("Use from and to timestamps with an explicit UTC offset or Z.");
        return result;
    }
}
