using IPC.Gateway.Core.Gateway;
using IPC.Runtime.Configuration;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiReadTools
{
    private AiModelQueryResult ListModelInventory(ModelInventoryOptions options, CancellationToken ct)
    {
        var kind = options.Level switch
        {
            "channel" => InventoryKind.Channel,
            "device" => InventoryKind.Device,
            "group" => InventoryKind.Group,
            "tag" => InventoryKind.Tag,
            _ => throw new ModelQueryArgumentException("Use level channel, device, group or tag.")
        };
        if (kind < InventoryKind.Tag && options.TagId != null ||
            kind < InventoryKind.Group && options.GroupId != null ||
            kind < InventoryKind.Device && options.DeviceId != null)
            throw new ModelQueryArgumentException("A filter cannot refer to a level below the requested level.");
        ValidateQueryText(options.Search, 512, "search");
        var (page, limit) = QueryPagination(options, 16, 32, options.Snapshot != null);
        var data = PageConfiguration(options, options.Snapshot, kind, options.Search, page, options.CountOnly ? 0 : limit, ct);
        if (data == null) return QueryError("config", "snapshotExpired", "The configuration changed. Restart at page 1.");
        var items = data.Items.Select(ModelInventoryItem).ToArray();
        return QueryResult("config", new
        {
            Status = "ok", options.Level, TotalCount = data.Total, Page = page, Limit = limit, Snapshot = data.Revision,
            NextPage = options.CountOnly ? null : NextQueryPage(page, limit, data.Total), Items = items
        }, data.Items.Select(node => ModelTagReferenceOrConfig(node, data.Revision)).ToArray());
    }

    private AiModelQueryResult ReadModelCurrent(ModelCurrentOptions options, CancellationToken ct)
    {
        if (options.ChannelId == null && options.DeviceId == null && string.IsNullOrEmpty(options.GroupId) &&
            options.TagId == null && options.Path == null)
            throw new ModelQueryArgumentException("Supply an explicit scope ID, tag ID or exact tag path.");
        var (page, limit) = QueryPagination(options, 12, 32, options.Snapshot != null);
        var data = PageConfiguration(options, options.Snapshot, InventoryKind.Tag, null, page, limit, ct);
        if (data == null) return QueryError("tag", "snapshotExpired", "The configuration changed. Restart at page 1.");
        if ((options.TagId != null || options.Path != null) && data.Total > 1)
            return QueryError("tag", "ambiguous", "More than one configured tag matched. Narrow the selector with its full ID tuple.");

        var items = new List<object>(data.Items.Count);
        var references = new List<AiEvidence>(data.Items.Count);
        foreach (var node in data.Items)
        {
            ct.ThrowIfCancellationRequested();
            var point = ModelPointIdentity(node);
            if (!gateway.Runtime.TryGetSnapshotById(point.ChannelId, point.DeviceId, point.GroupId, point.TagId, out var snapshot) ||
                snapshot == null || !gateway.ContainsRuntimeTag(point.ChannelId, point.DeviceId, point.GroupId, point.TagId))
            {
                items.Add(new
                {
                    Status = "noSnapshot", node.Name, point.Path, point.ChannelId, point.DeviceId, point.GroupId, point.TagId
                });
                continue;
            }
            var timestamp = snapshot.Timestamp == default ? (DateTimeOffset?)null : new(snapshot.Timestamp.ToUniversalTime());
            var body = new
            {
                Status = "ok", node.Name, point.Path, point.ChannelId, point.DeviceId, point.GroupId, point.TagId,
                Timestamp = timestamp, Value = ClipNullable(snapshot.ValueText, 512), RawValue = ClipNullable(snapshot.RawValueText, 512),
                ValueTruncated = snapshot.ValueText?.Length > 512 || snapshot.RawValueText?.Length > 512,
                Unit = ClipNullable(snapshot.Unit, 64), snapshot.DataType, Quality = snapshot.Quality.ToString(),
                snapshot.TagState, HasError = !string.IsNullOrEmpty(snapshot.ErrorMessage)
            };
            items.Add(body);
            references.Add(ModelPointReference("tag", node.Name, point, timestamp, Serialize(body)));
        }
        if (!Same(gateway.ProjectRevision, data.Revision))
            return QueryError("tag", "snapshotExpired", "The configuration changed. Restart at page 1.");
        return QueryResult("tag", new
        {
            Status = "ok", TotalCount = data.Total, Page = page, Limit = limit, Snapshot = data.Revision,
            NextPage = NextQueryPage(page, limit, data.Total), Items = items
        }, references);
    }

    private ConfigQueryPage? PageConfiguration(ModelPointOptions options, string? snapshot, InventoryKind kind,
        string? search, int page, int limit, CancellationToken ct)
    {
        ValidateQueryText(snapshot, 256, "snapshot");
        var project = gateway.GetProjectWithRevision(out string revision);
        if (snapshot != null && !Same(snapshot, revision)) return null;

        long skip = (long)(page - 1) * limit, total = 0;
        var items = new List<InventoryNode>(limit);
        foreach (var node in EnumerateInventory(project, kind, kind, ct))
        {
            if (!MatchesModelNode(node, options)) continue;
            if (search != null && !node.Name.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                !node.Path.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                !(ModelProtocol(node)?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)) continue;
            total++;
            if (total > skip && items.Count < limit) items.Add(node);
        }
        return new(revision, total, items);
    }

    private static bool MatchesModelNode(InventoryNode node, ModelPointOptions options) =>
        (options.ChannelId == null || Same(options.ChannelId, ModelChannelId(node))) &&
        (options.DeviceId == null || Same(options.DeviceId, node.FindAncestor(InventoryKind.Device)?.Id)) &&
        (options.GroupId == null || Same(options.GroupId, node.FindAncestor(InventoryKind.Group)?.Id ?? "")) &&
        (options.TagId == null || Same(options.TagId, node.Id)) &&
        (options.Path == null || Same(options.Path, node.Path));

    private static string? ModelChannelId(InventoryNode node) => node.FindAncestor(InventoryKind.Channel)?.Id ??
        (node.FindAncestor(InventoryKind.Device)?.Configuration as DeviceConfig)?.ChannelId;

    private static string? ModelProtocol(InventoryNode node) => node.Configuration switch
    {
        ChannelConfig channel => channel.Protocol.ToString(),
        DeviceConfig device => device.Protocol.ToString(),
        _ => null
    };

    private static object ModelInventoryItem(InventoryNode node) => new
    {
        node.Id, node.Name, node.Path,
        ChannelId = ModelChannelId(node), DeviceId = node.FindAncestor(InventoryKind.Device)?.Id,
        GroupId = node.FindAncestor(InventoryKind.Group)?.Id ?? (node.Kind == InventoryKind.Tag ? "" : null),
        TagId = node.Kind == InventoryKind.Tag ? node.Id : null, Protocol = ModelProtocol(node),
        Configuration = node.Configuration switch
        {
            ChannelConfig channel => (object)new { channel.Enabled, channel.DriverId, channel.MaxConcurrentDevicePolls, channel.SchedulingWeight },
            DeviceConfig device => new { device.Enabled, device.DefaultScanRateMs, device.FailureRetryDelayMs, device.MaxFailureRetryDelayMs,
                Connection = device.Connection is { } connection ? new { Host = HostName(connection.Host), connection.Port,
                    connection.Rack, connection.Slot, connection.TimeoutMilliseconds, WordOrder = connection.WordOrder.ToString(),
                    Transport = connection.Transport.ToString(), connection.DriverId } : null },
            GroupConfig group => new { group.Enabled, group.ScanRateMs },
            TagConfig tag => new { tag.Enabled, DataType = tag.DataType.ToString(), AccessMode = tag.AccessMode.ToString(),
                Address = Clip(tag.Address, 256), tag.ElementCount, tag.ElementOffset, Unit = Clip(tag.Unit, 64),
                tag.PointCode, tag.IsVirtual, tag.ScanRateMs, tag.MqttPublishEnabled, tag.Precision,
                ScalingEnabled = tag.Scaling?.Enabled, CleaningEnabled = tag.Cleaning?.Enabled, AlarmEnabled = tag.Alarm?.Enabled },
            _ => null
        }
    };

    private static GatewayPointIdentity ModelPointIdentity(InventoryNode node) =>
        new(ModelChannelId(node) ?? "", node.FindAncestor(InventoryKind.Device)?.Id ?? "",
            node.FindAncestor(InventoryKind.Group)?.Id ?? "", node.Id, node.Path);

    private static AiEvidence ModelTagReferenceOrConfig(InventoryNode node, string revision)
    {
        if (node.Kind == InventoryKind.Tag)
            return ModelPointReference("tag", node.Name, ModelPointIdentity(node), null, "",
                $"inventory:tag/{node.Key}");
        return new("config", Clip(node.Name, 256), $"inventory:{node.Kind}/{node.Key}", null,
            Clip(node.Path, 512), node.FindAncestor(InventoryKind.Device)?.Id, Text: Serialize(new { ProjectRevision = revision }),
            ChannelId: ModelChannelId(node), GroupId: node.FindAncestor(InventoryKind.Group)?.Id);
    }

    private static AiEvidence ModelPointReference(string kind, string title, GatewayPointIdentity point, DateTimeOffset? timestamp,
        string text, string? sourceId = null) => new(kind, Clip(title, 256),
        sourceId ?? $"{point.ChannelId}/{point.DeviceId}/{point.GroupId}/{point.TagId}", timestamp, Clip(point.Path, 512),
        point.DeviceId, point.TagId, Text: text, ChannelId: point.ChannelId, GroupId: point.GroupId);

    private static string? ClipNullable(string? value, int limit) => value == null ? null : Clip(value, limit);

    private sealed record ConfigQueryPage(string Revision, long Total, IReadOnlyList<InventoryNode> Items);
}
