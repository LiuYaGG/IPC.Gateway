using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins;

// Drivers describe their native address units. The shared loop never widens a write
// and calls the protocol exchange separately for each bounded transfer.
internal abstract class NativeBlockClient(PlcConnectionOptions options, string profile, bool supportsUdp = false) :
    NativeTcpClient(options, supportsUdp), IPlcBatchReadClient, IAsyncPlcBatchReadClient
{
    protected abstract NativeReadRange Parse(string address, PlcDataType type, int count, int offset);
    protected abstract ValueTask<byte[]> ReadBlockAsync(NativeReadRange range, CancellationToken token);
    protected abstract ValueTask WriteBlockAsync(NativeReadRange range, ReadOnlyMemory<byte> data, CancellationToken token);

    public override async ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType dataType, int elementCount,
        int elementOffset, CancellationToken cancellationToken)
    {
        var range = Parse(address, dataType, elementCount, elementOffset);
        return LittleEndianPlcValue.Decode(dataType, elementCount, await ReadRangeAsync(range, cancellationToken).ConfigureAwait(false));
    }

    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests) =>
        ReadManyAsync(requests, default).AsTask().GetAwaiter().GetResult();

    public ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken token) =>
        NativeRangeBatch.ReadAsync(this, profile, requests, r => Parse(r.Address, r.DataType, r.ElementCount, r.ElementOffset), ReadRangeAsync, token);

    private async ValueTask<byte[]> ReadRangeAsync(NativeReadRange range, CancellationToken token)
    {
        byte[] result = new byte[checked(range.Units * range.UnitBytes)];
        foreach (var block in Blocks(range))
        {
            var data = await ReadBlockAsync(block, token).ConfigureAwait(false);
            if (data.Length != block.Units * block.UnitBytes)
                throw new PlcProtocolException(PlcReadFailureScope.Session, $"{profile} response length mismatch.");
            data.CopyTo(result, (block.Start - range.Start) * range.UnitBytes);
        }
        return result;
    }

    public override async ValueTask WriteAsync(string address, PlcDataType dataType, string valueText, int elementOffset, CancellationToken cancellationToken)
    {
        string[] values = PlcDataTypeHelper.IsArray(dataType)
            ? valueText.Split([',', ';', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries) : [valueText.Trim()];
        var range = Parse(address, dataType, values.Length, elementOffset);
        byte[] bytes = LittleEndianPlcValue.Encode(dataType, values);
        foreach (var block in Blocks(range))
            await WriteBlockAsync(block, bytes.AsMemory((block.Start - range.Start) * range.UnitBytes,
                block.Units * block.UnitBytes), cancellationToken).ConfigureAwait(false);
    }

    private static IEnumerable<NativeReadRange> Blocks(NativeReadRange range)
    {
        for (int offset = 0; offset < range.Units;)
        {
            int units = Math.Min(range.MaxReadUnits, range.Units - offset);
            yield return range with { Start = range.Start + offset, Units = units };
            offset += units;
        }
    }

    internal static NativeReadRange ValidateRange(string area, int address, PlcDataType type, int count, int offset,
        int unitsPerElement, int unitBytes, int blockSize, long limit)
    {
        if (count < 1 || offset < 0 || (!PlcDataTypeHelper.IsArray(type) && (count != 1 || offset != 0)))
            throw new PlcTagException("标签的元素数量或偏移无效。");
        long start = address + (long)offset * unitsPerElement;
        long units = (long)count * unitsPerElement;
        if (start < 0 || start + units > limit || units * unitBytes > 8 * 1024 * 1024)
            throw new PlcTagException("标签超出存储区或单点传输长度限制。");
        return new(area, (int)start, (int)units, unitBytes, blockSize);
    }
}

public abstract class NativeBlockDriver(string id, string name, int port, bool station = false, int maxStation = 99, bool supportsUdp = false) :
    NativeProtocolDriver(id, name, port, station, maxStation, supportsUdp: supportsUdp)
{
    private protected abstract NativeReadRange Parse(string address, PlcDataType type, int count, int offset);
    protected abstract string[] AddressExamples { get; }

    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples()
    {
        var examples = new Dictionary<PlcDataType, string>();
        foreach (var type in Enum.GetValues<PlcDataType>())
        {
            var example = Array.Find(AddressExamples, value => ValidateTag(new(), value, type, 1, 0).IsValid);
            if (example != null) examples.Add(type, example);
        }
        return examples;
    }

    public override PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address,
        PlcDataType dataType, int elementCount, int elementOffset)
    {
        string normalized = (address ?? "").Trim().ToUpperInvariant();
        try
        {
            var range = Parse(normalized, dataType, elementCount, elementOffset);
            return PlcTagValidationResult.Valid(normalized, range.Area, range.Start);
        }
        catch (PlcTagException error) { return PlcTagValidationResult.Invalid(normalized, error.Message); }
    }

    public override PlcClientCapabilities GetCapabilities()
    {
        var caps = base.GetCapabilities();
        caps.SupportsBatchRead = true;
        caps.PreferredReadMode = PlcPreferredReadMode.Batch;
        caps.MaxBatchItems = 128;
        return caps;
    }
}
