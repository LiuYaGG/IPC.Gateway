using IPC.EdgeGateway;
using IPC.Runtime.Configuration;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiReadTools
{
    private static IEnumerable<InventoryNode> EnumerateInventory(ProjectConfig project, InventoryKind min, InventoryKind max,
        CancellationToken ct)
    {
        if (min > max) yield break;
        var channels = new Dictionary<string, InventoryNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var channel in project.Channels)
        {
            ct.ThrowIfCancellationRequested();
            var channelNode = new InventoryNode(InventoryKind.Channel, channel.Id, channel.Name, Configuration: channel);
            channels.TryAdd(channel.Id, channelNode);
            if (min == InventoryKind.Channel) yield return channelNode;
        }
        if (max < InventoryKind.Device) yield break;
        foreach (var device in project.Devices)
        {
            ct.ThrowIfCancellationRequested();
            var parent = channels.GetValueOrDefault(device.ChannelId);
            var deviceNode = new InventoryNode(InventoryKind.Device, device.Id, device.Name, parent, device);
            if (min <= InventoryKind.Device) yield return deviceNode;
            if (max < InventoryKind.Group) continue;
            if (max >= InventoryKind.Tag)
                foreach (var tag in Tags(device.Tags, deviceNode)) yield return tag;
            foreach (var group in device.Groups)
            {
                ct.ThrowIfCancellationRequested();
                var groupNode = new InventoryNode(InventoryKind.Group, group.Id, group.Name, deviceNode, group);
                if (min <= InventoryKind.Group) yield return groupNode;
                if (max >= InventoryKind.Tag)
                    foreach (var tag in Tags(group.Tags, groupNode)) yield return tag;
            }
        }

        IEnumerable<InventoryNode> Tags(IEnumerable<TagConfig> tags, InventoryNode parent)
        {
            foreach (var tag in tags)
            {
                ct.ThrowIfCancellationRequested();
                yield return new(InventoryKind.Tag, tag.Id, tag.Name, parent, tag);
            }
        }
    }

    private enum InventoryKind { Channel = 1, Device, Group, Tag }

    private sealed record InventoryNode(InventoryKind Kind, string Id, string Name, InventoryNode? Parent = null, object? Configuration = null)
    {
        public string Key => Parent == null ? Id : $"{Parent.Key}/{Id}";
        public string TextualPath => Parent == null ? Name : $"{Parent.TextualPath}.{Name}";
        public string Path => Kind == InventoryKind.Tag
            ? HistoryValuePath.Build(FindAncestor(InventoryKind.Channel)?.Name, FindAncestor(InventoryKind.Device)?.Name,
                FindAncestor(InventoryKind.Group)?.Name, Name)
            : TextualPath;

        public InventoryNode? FindAncestor(InventoryKind kind) => Kind == kind ? this : Parent?.FindAncestor(kind);

    }

}
