using IPC.EdgeGateway;
using IPC.Runtime.Configuration;

namespace IPC.Gateway.Core.Gateway;

public sealed record GatewayPointIdentity(string ChannelId, string DeviceId, string GroupId, string TagId, string Path);

public sealed partial class GatewayCoreService
{
    public HistoryValueTypeHints GetHistoryValueTypeHints(IReadOnlyCollection<string>? paths = null,
        CancellationToken ct = default, IEnumerable<string>? tagIds = null, string? deviceId = null)
    {
        ProjectConfig project;
        lock (_syncRoot) project = _project;
        var selectedPaths = paths?.ToHashSet(StringComparer.Ordinal);
        var selectedIds = tagIds?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hints = new HistoryValueTypeHints();
        foreach (var device in project.Devices)
        {
            ct.ThrowIfCancellationRequested();
            if (deviceId != null && !string.Equals(device.Id, deviceId, StringComparison.OrdinalIgnoreCase)) continue;
            var channel = project.Channels.FirstOrDefault(c => string.Equals(c.Id, device.ChannelId, StringComparison.OrdinalIgnoreCase));
            if (channel == null) continue;
            void AddPoints(IEnumerable<TagConfig> tags, GroupConfig? group)
            {
                foreach (var tag in tags)
                {
                    ct.ThrowIfCancellationRequested();
                    if (selectedIds != null && !selectedIds.Contains(tag.Id)) continue;
                    string type = tag.DataType.ToString();
                    if (HistoryValueIndex.IsNumericTrendType(type)) continue;
                    string path = HistoryValuePath.Build(channel.Name, device.Name, group?.Name, tag.Name);
                    if (selectedPaths == null || selectedPaths.Contains(path))
                        hints.Add(path, new(channel.Id, device.Id, group?.Id ?? "", tag.Id), type);
                }
            }
            AddPoints(device.Tags, null);
            foreach (var group in device.Groups) AddPoints(group.Tags, group);
        }
        return hints;
    }

    public IReadOnlyList<GatewayPointIdentity> GetConfiguredPoints(string? deviceId, IReadOnlySet<string> tagIds,
        int limit, CancellationToken ct)
    {
        var result = new List<GatewayPointIdentity>();
        if (limit <= 0 || (deviceId == null && tagIds.Count == 0)) return result;

        ProjectConfig project;
        lock (_syncRoot) project = _project;
        foreach (var device in project.Devices)
        {
            ct.ThrowIfCancellationRequested();
            if (deviceId != null && !string.Equals(deviceId, device.Id, StringComparison.OrdinalIgnoreCase)) continue;
            string? channelName = project.Channels.FirstOrDefault(c =>
                string.Equals(c.Id, device.ChannelId, StringComparison.OrdinalIgnoreCase))?.Name;
            bool AddPoints(IEnumerable<TagConfig> tags, GroupConfig? group)
            {
                foreach (var tag in tags)
                {
                    ct.ThrowIfCancellationRequested();
                    if (tagIds.Count > 0 ? !tagIds.Contains(tag.Id) : !tag.Enabled || group?.Enabled == false) continue;
                    result.Add(new(device.ChannelId, device.Id, group?.Id ?? "", tag.Id,
                        HistoryValuePath.Build(channelName, device.Name, group?.Name, tag.Name)));
                    if (result.Count == limit || (tagIds.Count > 0 && result.Count == tagIds.Count)) return true;
                }
                return false;
            }

            if (AddPoints(device.Tags, null)) break;
            foreach (var group in device.Groups)
                if (AddPoints(group.Tags, group)) return result;
            if (deviceId != null) break;
        }
        return result;
    }

    public IReadOnlyList<HistoryPointOption> GetConfiguredHistoryOptions(string level, string? channelId, string? deviceId,
        string? groupId, string? search, int limit, CancellationToken ct, bool numericOnly = false)
    {
        ProjectConfig project;
        lock (_syncRoot) project = _project; // SetCurrentProject replaces this configuration as a whole.
        var result = new List<HistoryPointOption>();
        void Add(string id, string name, string? path = null)
        {
            ct.ThrowIfCancellationRequested();
            if (result.Count == limit || (!string.IsNullOrEmpty(search) && !name.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                !(path?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))) return;
            result.Add(new(id, name, path));
        }

        if (level == "channel")
        {
            foreach (var channel in project.Channels)
                Add(channel.Id, channel.Name);
            return result;
        }
        var source = project.Channels.FirstOrDefault(c => string.Equals(c.Id, channelId, StringComparison.OrdinalIgnoreCase));
        if (source == null) return result;
        foreach (var device in project.Devices.Where(d => string.Equals(d.ChannelId, source.Id, StringComparison.OrdinalIgnoreCase)))
        {
            if (level == "device") { Add(device.Id, device.Name); continue; }
            if (!string.Equals(deviceId, device.Id, StringComparison.OrdinalIgnoreCase)) continue;
            if (level == "group")
            {
                if (device.Tags.Count > 0) Add("", "");
                foreach (var group in device.Groups) Add(group.Id, group.Name);
                break;
            }
            var selected = device.Groups.FirstOrDefault(g => string.Equals(groupId, g.Id, StringComparison.OrdinalIgnoreCase));
            if (groupId != "" && selected == null) break;
            foreach (var tag in selected?.Tags ?? device.Tags)
            {
                if (numericOnly && !HistoryValueIndex.IsNumericTrendType(tag.DataType.ToString())) continue;
                Add(tag.Id, tag.Name, HistoryValuePath.Build(source.Name, device.Name, selected?.Name, tag.Name));
                if (result.Count >= limit) break;
            }
            break;
        }
        return result;
    }
}
