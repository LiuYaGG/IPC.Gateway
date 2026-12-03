namespace IPC.EdgeGateway;

/// <summary>Non-numeric point definitions that disambiguate old driver element-type names.</summary>
public sealed class HistoryValueTypeHints
{
    private readonly Dictionary<string, List<(HistoryTrendPoint Point, string Type)>> _byPath = new(StringComparer.Ordinal);

    internal void Add(string path, HistoryTrendPoint point, string type)
    {
        if (!_byPath.TryGetValue(path, out var entries)) _byPath.Add(path, entries = []);
        entries.Add((point, type));
    }

    internal bool HasEntries => _byPath.Count > 0;

    public string? Resolve(HistoryValueRow row) =>
        Resolve(row.DataType, row.Path, row.ChannelId, row.DeviceId, row.GroupId, row.TagId);

    internal string? Resolve(string? type, string path, string channel, string device, string group, string tag)
    {
        if (!HistoryValueIndex.IsLegacyNumericWireType(type) || !_byPath.TryGetValue(path, out var entries)) return type;
        foreach (var (point, configured) in entries)
        {
            if (string.Equals(point.ChannelId, channel, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(point.DeviceId, device, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(point.GroupId, group, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(point.TagId, tag, StringComparison.OrdinalIgnoreCase)) return configured;
        }
        return type;
    }
}
