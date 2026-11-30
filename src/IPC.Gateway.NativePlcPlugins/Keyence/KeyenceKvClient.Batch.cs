using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Keyence;

internal sealed partial class KeyenceKvClient
{
    private sealed record Item(int Index, PlcBatchReadRequest Request, KeyenceAddress Address);

    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests) =>
        ReadManyAsync(requests, default).AsTask().GetAwaiter().GetResult();

    public async ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests,
        CancellationToken cancellationToken)
    {
        var results = new PlcBatchReadResult[requests.Count];
        var planned = new List<Item>(requests.Count);
        for (int i = 0; i < requests.Count; i++)
        {
            var request = requests[i];
            try
            {
                var address = KeyenceAddress.Parse(request.Address, request.DataType, request.ElementCount, request.ElementOffset);
                planned.Add(new Item(i, request, address));
            }
            catch (ArgumentException error)
            {
                results[i] = PlcBatchReadResult.FromFailure(request, error.Message, PlcReadFailureScope.Tag);
            }
        }

        var recovery = PlcBatchReadRecovery.Start(this, "KV Host Link");
        try
        {
            // A .D/.L at an odd word cannot share a frame with one at an even word.
            foreach (var area in planned.GroupBy(item => (item.Address.Area, item.Address.Format, item.Address.Position % item.Address.Width)))
            {
                var sorted = area.OrderBy(item => item.Address.Position).ToArray();
                for (int first = 0; first < sorted.Length;)
                {
                    var start = sorted[first].Address;
                    int end = start.EndPosition;
                    int next = first + 1;
                    int limit = start.Position + start.MaxElementsPerCommand * start.Width;
                    while (next < sorted.Length && sorted[next].Address.Position <= end &&
                        Math.Max(end, sorted[next].Address.EndPosition) <= limit)
                    {
                        end = Math.Max(end, sorted[next].Address.EndPosition);
                        next++;
                    }
                    await recovery.ReadRangeAsync(sorted, first, next, item => item.Request, item => item.Index,
                        (from, to) => ReadGroupAsync(sorted, from, to, results, cancellationToken),
                        results, start.Area + start.Format, cancellationToken).ConfigureAwait(false);
                    first = next;
                }
            }
        }
        catch (Exception error) when (PlcFailureClassifier.IsConnectionFailure(error) && !cancellationToken.IsCancellationRequested)
        {
            PlcBatchReadResult.DeferPending(requests, results, error.Message);
        }
        return results;
    }

    private async ValueTask ReadGroupAsync(Item[] sorted, int first, int next, PlcBatchReadResult[] results,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = sorted[first].Address;
        int end = start.EndPosition;
        for (int i = first + 1; i < next; i++) end = Math.Max(end, sorted[i].Address.EndPosition);
        string[] fields = await ReadTokensAsync(start, (end - start.Position) / start.Width, token).ConfigureAwait(false);
        for (int i = first; i < next; i++)
        {
            var item = sorted[i];
            int offset = (item.Address.Position - start.Position) / start.Width;
            try
            {
                var value = Decode(item.Request.DataType, fields, offset, item.Request.ElementCount);
                results[item.Index] = PlcBatchReadResult.FromSuccess(item.Request, value);
            }
            catch (PlcProtocolException error)
            {
                results[item.Index] = PlcBatchReadResult.FromFailure(item.Request, error.Message, error.FailureScope);
            }
        }
    }
}
