using System.Buffers.Binary;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Delta;

internal sealed partial class DeltaRegisterClient
{
    private bool multipleUnsupported;
    private sealed record Item(int Index, PlcBatchReadRequest Request, DeltaRegisterDriver.Point Point);
    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests) =>
        ReadManyAsync(requests, default).AsTask().GetAwaiter().GetResult();

    public async ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken token)
    {
        var results = new PlcBatchReadResult[requests.Count];
        var scalar = new List<Item>();
        try
        {
            for (int i = 0; i < requests.Count; i++)
            {
                var r = requests[i];
                try
                {
                    var point = DeltaRegisterDriver.Parse(r.Address, r.DataType, r.ElementCount, r.ElementOffset);
                    if (!PlcDataTypeHelper.IsArray(r.DataType)) scalar.Add(new(i, r, point));
                    else results[i] = await Single(r, token).ConfigureAwait(false);
                }
                catch (PlcTagException e) { results[i] = PlcBatchReadResult.FromFailure(r, e.Message, PlcReadFailureScope.Tag); }
            }
            foreach (var chunk in scalar.Chunk(24))
            {
                if (chunk.Length > 1 && !multipleUnsupported && await ReadPacket(chunk, results, token).ConfigureAwait(false)) continue;
                foreach (var item in chunk) results[item.Index] = await Single(item.Request, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { PlcBatchReadResult.FailPending(requests, results, ex); }
        return results;
    }
    private async ValueTask<PlcBatchReadResult> Single(PlcBatchReadRequest r, CancellationToken token)
    {
        try { return PlcBatchReadResult.FromSuccess(r, await ReadAsync(r.Address, r.DataType, r.ElementCount, r.ElementOffset, token).ConfigureAwait(false)); }
        catch (PlcProtocolException e) when (e.FailureScope == PlcReadFailureScope.Tag)
        { return PlcBatchReadResult.FromFailure(r, e.Message, e.FailureScope); }
        catch (PlcTagException e) { return PlcBatchReadResult.FromFailure(r, e.Message, PlcReadFailureScope.Tag); }
    }
    private async ValueTask<bool> ReadPacket(Item[] items, PlcBatchReadResult[] results, CancellationToken token)
    {
        // CIP Multiple Service Packet to Message Router, class 2 / instance 1.
        var reads = items.Select(x => AttributeRequest(x.Point.Class, x.Point.Instance, x.Point.Attribute, null)).ToArray();
        var body = new byte[2 + 2 * items.Length + reads.Sum(x => x.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(body, (ushort)items.Length);
        int pos = 2 + 2 * items.Length;
        for (int i = 0; i < reads.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(2 + i * 2), (ushort)pos);
            reads[i].CopyTo(body, pos);
            pos += reads[i].Length;
        }
        byte[] reply = await ExchangeService([0x0a, 2, 0x20, 2, 0x24, 1, ..body], false, token).ConfigureAwait(false);
        if (reply[2] is 4 or 5 or 8) { multipleUnsupported = true; return false; }
        if (reply[2] is not (0 or 0x1e)) return false;
        byte[] parts = reply[(4 + 2 * reply[3])..];
        int first = 2 + 2 * items.Length;
        if (parts.Length < first || BinaryPrimitives.ReadUInt16LittleEndian(parts) != items.Length || Offset(0) != first)
            throw new InvalidDataException("CIP 批读返回的子项数量或目录无效。");
        int Offset(int i) => i == items.Length ? parts.Length : BinaryPrimitives.ReadUInt16LittleEndian(parts.AsSpan(2 + 2 * i));
        for (int i = 0; i < items.Length; i++)
        {
            int start = Offset(i), end = Offset(i + 1);
            if (end > parts.Length || end - start < 4 || parts[start] != 0x8e)
                throw new InvalidDataException("CIP 批读子项边界或服务码无效。");
            var item = items[i];
            try
            {
                var bytes = Data(parts[start..end], item.Request.Address);
                // Embedded BYTE/BOOL replies can have one pad byte for word alignment.
                if (bytes.Length != item.Point.WireWidth && !(item.Point.WireWidth == 1 && bytes.Length == 2))
                    throw new PlcTagException("CIP 子项宽度与寄存器对象不符。");
                if (item.Request.DataType == PlcDataType.Bool)
                    bytes = [bytes.AsSpan(0, item.Point.WireWidth).ContainsAnyExcept((byte)0) ? (byte)1 : (byte)0];
                results[item.Index] = PlcBatchReadResult.FromSuccess(item.Request, LittleEndianPlcValue.Decode(item.Request.DataType, 1, bytes));
            }
            catch (Exception e) when (e is PlcTagException or PlcProtocolException)
            { results[item.Index] = PlcBatchReadResult.FromFailure(item.Request, e.Message, PlcReadFailureScope.Tag); }
        }
        return true;
    }
}
