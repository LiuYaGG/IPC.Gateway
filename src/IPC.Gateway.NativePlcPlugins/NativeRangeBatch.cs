using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins;

internal readonly record struct NativeReadRange(string Area, int Start, int Units, int UnitBytes, int MaxReadUnits)
{
    public long EndExclusive => (long)Start + Units;
}

internal static class NativeRangeBatch
{
    private sealed record BatchPoint(int Index, PlcBatchReadRequest Request, NativeReadRange Point);

    public static async ValueTask<IList<PlcBatchReadResult>> ReadAsync(object client, string profile,
        IList<PlcBatchReadRequest> requests, Func<PlcBatchReadRequest, NativeReadRange> parse,
        Func<NativeReadRange, CancellationToken, ValueTask<byte[]>> read, CancellationToken cancellationToken)
    {
        var valid = new List<BatchPoint>(requests.Count);
        var results = new PlcBatchReadResult[requests.Count];
        for (int i = 0; i < requests.Count; i++)
        {
            var request = requests[i];
            try
            {
                valid.Add(new(i, request, parse(request)));
            }
            catch (PlcTagException error)
            {
                results[i] = PlcBatchReadResult.FromFailure(request, error.Message, PlcReadFailureScope.Tag);
            }
        }
        var recovery = PlcBatchReadRecovery.Start(client, profile);
        foreach (var area in valid.GroupBy(item => item.Point.Area))
        {
            var points = area.OrderBy(item => item.Point.Start).ToList();
            try
            {
                for (int first = 0; first < points.Count;)
                {
                    var initial = points[first].Point;
                    long endAddress = initial.EndExclusive;
                    int next = first + 1;
                    while (next < points.Count && points[next].Point.Start <= endAddress &&
                        Math.Max(endAddress, points[next].Point.EndExclusive) - initial.Start <= initial.MaxReadUnits)
                    {
                        endAddress = Math.Max(endAddress, points[next].Point.EndExclusive);
                        next++;
                    }
                    await recovery.ReadRangeAsync(points, first, next, p => p.Request, p => p.Index,
                        ReadRange, results, area.Key, cancellationToken).ConfigureAwait(false);
                    first = next;
                }
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested && PlcFailureClassifier.IsConnectionFailure(error))
            {
                PlcBatchReadResult.DeferPending(requests, results, error.Message);
                return results;
            }

            async ValueTask ReadRange(int start, int end)
            {
                var point = points[start].Point;
                long last = point.EndExclusive;
                for (int i = start + 1; i < end; i++)
                    last = Math.Max(last, points[i].Point.EndExclusive);
                byte[] bytes = await read(point with { Units = checked((int)(last - point.Start)) }, cancellationToken).ConfigureAwait(false);
                for (int i = start; i < end; i++)
                {
                    var item = points[i];
                    int offset = (item.Point.Start - point.Start) * point.UnitBytes;
                    var value = LittleEndianPlcValue.Decode(item.Request.DataType, item.Request.ElementCount, bytes.AsSpan(offset));
                    results[item.Index] = PlcBatchReadResult.FromSuccess(item.Request, value);
                }
            }
        }
        return results;
    }
}
