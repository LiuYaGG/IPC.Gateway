using System.Text;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Fatek;

internal sealed partial class FatekClient
{
    private sealed record Item(int Index, PlcBatchReadRequest Request, FatekAddress Address);

    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests) =>
        ReadManyAsync(requests, CancellationToken.None).GetAwaiter().GetResult();

    public async ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken cancellationToken)
    {
        var results = new PlcBatchReadResult[requests.Count];
        var items = new List<Item>(requests.Count);
        for (int i = 0; i < requests.Count; i++)
        {
            var q = requests[i];
            try
            {
                var point = FatekAddress.Parse(q.Address, q.DataType, q.ElementCount, q.ElementOffset);
                items.Add(new Item(i, q, point));
            }
            catch (FormatException e)
            {
                results[i] = PlcBatchReadResult.FromFailure(q, e.Message, PlcReadFailureScope.Tag);
            }
        }

        var recovery = PlcBatchReadRecovery.Start(this, "fatek.48");
        try
        {
            for (int start = 0; start < items.Count;)
            {
                int end = start;
                int words = 0;
                // Arrays use consecutive commands. Mixed reads can combine unrelated scalar
                // bits and registers, with a double register consuming two units of the budget.
                while (end < items.Count && !PlcDataTypeHelper.IsArray(items[end].Request.DataType) &&
                    words + items[end].Address.Words <= 64)
                {
                    words += items[end].Address.Words;
                    end++;
                }
                if (end == start) end++;
                await recovery.ReadRangeAsync(items, start, end, item => item.Request, item => item.Index,
                    (a, b) => ReadItemsAsync(items, a, b, results, cancellationToken), results, "mixed", cancellationToken).ConfigureAwait(false);
                start = end;
            }
        }
        catch (Exception e) when (PlcFailureClassifier.IsConnectionFailure(e) && !cancellationToken.IsCancellationRequested)
        {
            PlcBatchReadResult.DeferPending(requests, results, e.Message);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }

    private async ValueTask ReadItemsAsync(List<Item> items, int start, int end, PlcBatchReadResult[] results, CancellationToken token)
    {
        if (end - start == 1)
        {
            var item = items[start];
            var q = item.Request;
            var value = await ReadAsync(q.Address, q.DataType, q.ElementCount, q.ElementOffset, token).ConfigureAwait(false);
            results[item.Index] = PlcBatchReadResult.FromSuccess(q, value);
            return;
        }

        var body = new StringBuilder(CountHex(end - start));
        int expected = 0;
        for (int i = start; i < end; i++)
        {
            var item = items[i];
            body.Append(item.Address.At(item.Request.ElementOffset));
            expected += item.Address.Width;
        }
        string data = await RequestAsync("48", body.ToString(), expected, false, token).ConfigureAwait(false);
        int pos = 0;
        for (int i = start; i < end; i++)
        {
            var item = items[i];
            object value = Decode(data.AsSpan(pos, item.Address.Width), item.Request.DataType);
            results[item.Index] = PlcBatchReadResult.FromSuccess(item.Request, Result(item.Request.DataType, value));
            pos += item.Address.Width;
        }
    }
}
