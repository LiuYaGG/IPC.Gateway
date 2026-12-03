using System.Security.Claims;
using System.Text;
using IPC.EdgeGateway;
using IPC.Gateway.Core.Gateway;

namespace IPC.Gateway.WebHost;

internal sealed record AiFileDataset(DateTimeOffset From, DateTimeOffset To, IReadOnlyList<string> Paths,
    IReadOnlyList<HistoryValueRow> History, IReadOnlyList<GatewayAlarmRecord> Alarms);
internal sealed record AiFileReport(AiFileDocument Document, object? Preview);

internal sealed partial class GatewayAiFileData(GatewayCoreService gateway)
{
    internal const int MaxRows = 200_000;
    private const int MaxTextCharacters = 16 * 1024 * 1024;
    private const int AlarmBatchSize = 500;

    internal async Task<AiFileDataset> ReadAsync(ClaimsPrincipal user, string source, IReadOnlyList<string> paths,
        DateTimeOffset from, DateTimeOffset to, int maxHistoryMinutes, CancellationToken ct)
    {
        if (!GatewayAuthEndpoints.CanViewHistory(user) || !GatewayHistoryEndpoints.CanExport(user))
            throw new GatewayAiException("AI_FILE_FORBIDDEN", "生成文件需要历史查看和导出权限。", 403);
        if (from >= to || to - from > TimeSpan.FromMinutes(Math.Clamp(maxHistoryMinutes, 1, 10080)))
            throw new GatewayAiException("AI_FILE_RANGE", "文件查询时间范围超过模型策略限制。", 422);
        if (source is not ("alarms" or "history") || source == "history" && paths.Count == 0 ||
            paths.Count > HistoryValueIndex.MaxTrendPoints || paths.Any(p => p?.Length is not (>= 1 and <= 1024) || !HistoryValuePath.IsValid(p)) ||
            paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Count)
            throw new GatewayAiException("AI_FILE_QUERY", "请使用最多六个不重复的完整点位路径。", 422);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            if (source == "history")
                return new(from, to, paths, await ReadHistoryAsync(paths, from, to, deadline.Token), []);
            return new(from, to, paths, [], await Task.Run(() => ReadAlarms(paths, from, to, deadline.Token), deadline.Token));
        }
        catch (Exception) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        { throw new GatewayAiException("AI_FILE_QUERY_TIMEOUT", "读取文件数据超时，请缩短时间范围。", 503); }
        catch (HistoryPathConflictException)
        { throw new GatewayAiException("AI_FILE_AMBIGUOUS_PATH", "指定时段内有多个点位使用过同一路径，请缩短查询范围。", 422); }
        catch (HistorySnapshotExpiredException)
        { throw SnapshotExpired(); }
        catch (HistoryIndexUnavailableException)
        { throw new GatewayAiException("AI_FILE_HISTORY_UNAVAILABLE", "历史索引尚未就绪，请稍后重试。", 503); }
    }

    private async Task<IReadOnlyList<HistoryValueRow>> ReadHistoryAsync(IReadOnlyList<string> paths, DateTimeOffset from,
        DateTimeOffset to, CancellationToken ct)
    {
        var items = new List<HistoryValueRow>();
        var typeHints = gateway.GetHistoryValueTypeHints(paths: paths, ct: ct);
        string? snapshot = null;
        long characters = 0;
        foreach (string path in paths)
        {
            // The index covers all journal segments. Share the same epoch/sequence across paths and use
            // its streaming read transaction, avoiding an OFFSET scan and re-count on every page.
            await using var stream = await gateway.HistoryValueQueries.OpenStreamAsync(new(path, from, to),
                snapshot, ct, take: MaxRows - items.Count + 1, countTotal: false);
            snapshot ??= stream.Snapshot;
            await foreach (var row in stream.Items.WithCancellation(ct))
            {
                characters += row.Path.Length + (row.ValueText?.Length ?? 0) + (row.RawValueText?.Length ?? 0)
                    + (row.ErrorMessage?.Length ?? 0) + (row.Unit?.Length ?? 0);
                if (items.Count == MaxRows || characters > MaxTextCharacters) throw TooLarge();
                items.Add(row with { DataType = typeHints.Resolve(row), Details = null });
            }
        }
        // The stream orders tied timestamps by newest sequence first. Reverse preserves acquisition order.
        items.Reverse();
        return items.OrderBy(r => r.Timestamp).ToArray();
    }

    private IReadOnlyList<GatewayAlarmRecord> ReadAlarms(IReadOnlyList<string> paths, DateTimeOffset from,
        DateTimeOffset to, CancellationToken ct)
    {
        var items = new List<GatewayAlarmRecord>();
        long? snapshot = null;
        long characters = 0;
        foreach (var filter in paths.Select(p => (AlarmPointNames?)ParseNames(p)).DefaultIfEmpty())
        {
            long? total = null;
            int read = 0;
            for (int page = 1; ; page++)
            {
                ct.ThrowIfCancellationRequested();
                var query = new GatewayAlarmQuery { From = from, To = to.AddTicks(-1), Snapshot = snapshot, PointNames = filter };
                var result = gateway.AlarmJournal.ReadPage(page, AlarmBatchSize, query: query, cancellationToken: ct);
                snapshot ??= result.Snapshot;
                if (result.Snapshot != snapshot || total.HasValue && result.Total != total) throw SnapshotExpired();
                total ??= result.Total;
                if (total.Value - read > MaxRows - items.Count) throw TooLarge();
                foreach (var row in result.Items)
                {
                    characters += row.Message.Length + row.TagName.Length + row.ChannelName.Length + row.DeviceName.Length
                        + row.GroupName.Length + row.RuleName.Length + row.DisplayState.Length;
                    if (characters > MaxTextCharacters) throw TooLarge();
                    items.Add(row);
                }
                read += result.Items.Count;
                if (read == total) break;
                if (read > total || result.Items.Count != AlarmBatchSize) throw SnapshotExpired();
            }
        }
        return items.OrderBy(r => r.Timestamp).ThenBy(r => r.EventId, StringComparer.Ordinal).ToArray();
    }

    // Full paths are validated before parsing. An escaped dot belongs to the tag or ancestor name.
    private static AlarmPointNames ParseNames(string path)
    {
        var parts = new List<string>(4);
        var segment = new StringBuilder();
        for (int i = 0; i < path.Length; i++)
        {
            if (path[i] == '.')
            {
                parts.Add(segment.ToString());
                segment.Clear();
            }
            else segment.Append(path[i] == '\\' ? path[++i] : path[i]);
        }
        parts.Add(segment.ToString());
        return new(parts[0], parts[1], parts.Count == 4 ? parts[2] : null, parts[^1]);
    }

    private static GatewayAiException TooLarge() =>
        new("AI_FILE_TOO_LARGE", "所选数据超过单个文件的行数或容量上限，请缩短时间范围或减少点位。", 422);

    private static GatewayAiException SnapshotExpired() =>
        new("AI_FILE_SNAPSHOT_EXPIRED", "读取期间历史记录已发生清理，请重新生成文件。", 409);
}
