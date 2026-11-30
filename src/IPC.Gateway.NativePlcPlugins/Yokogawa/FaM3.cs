using System.Buffers.Binary;
using System.Globalization;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Yokogawa;

public sealed class FaM3Driver() : NativeProtocolDriver("native.yokogawa-fam3", "Yokogawa FA-M3 PC Link (ASCII / Binary)", 12289, true, 4, "CPU No.", supportsUdp: true)
{
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new FaM3Client(options);

    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var fields = base.GetConnectionParameters();
        fields.Add(new() { Key = "driverOptions.wireFormat", Label = "报文格式", ParameterType = "select", Options = ["Binary", "ASCII"], DefaultValue = "Binary" });
        return fields;
    }

    public override PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address, PlcDataType dataType, int elementCount, int elementOffset)
    {
        try
        {
            var point = FaM3Client.Parse(address, dataType, elementCount, elementOffset, FaM3Ascii.IsEnabled(options));
            return PlcTagValidationResult.Valid(address.Trim().ToUpperInvariant(), point.Area, point.Start);
        }
        catch (PlcTagException e) { return PlcTagValidationResult.Invalid(address, e.Message); }
    }

    public override PlcClientCapabilities GetCapabilities()
    {
        var caps = base.GetCapabilities();
        caps.SupportsBatchRead = true;
        caps.PreferredReadMode = PlcPreferredReadMode.Batch;
        caps.MaxBatchItems = 64;
        return caps;
    }
}

internal sealed class FaM3Client(PlcConnectionOptions options) : NativeTcpClient(options, supportsUdp: true), IPlcBatchReadClient, IAsyncPlcBatchReadClient
{
    private readonly byte cpu = options.Rack is >= 1 and <= 4 ? (byte)options.Rack : throw new ArgumentException("FA-M3 CPU No. must be 1–4.");
    private readonly bool ascii = FaM3Ascii.IsEnabled(options);
    // F3LE01 higher-level link, IM 34M6P41-01E ch. 3. Only data access commands are used.
    internal static NativeReadRange Parse(string address, PlcDataType type, int count, int offset, bool ascii)
    {
        string text = (address ?? "").Trim().ToUpperInvariant();
        int prefix = text.Length > 1 && char.IsAsciiLetter(text[1]) ? 2 : 1;
        if (text.Length <= prefix || !int.TryParse(text.AsSpan(prefix), NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index < 1)
            throw new PlcTagException("Expected an FA-M3 device address such as D100 or I1.");
        string area = text[..prefix];
        bool bit = area is "X" or "Y" or "I" or "E" or "L" or "M" or "TU" or "CU";
        if (!bit && area is not ("D" or "R" or "B" or "W" or "V" or "Z" or "TS" or "TP" or "TI" or "CS" or "CP" or "CI"))
            throw new PlcTagException("Unknown FA-M3 device area.");
        bool multiword = area is "D" or "B" or "R" or "W";
        int unitsPerElement = type switch
        {
            PlcDataType.Bool or PlcDataType.BoolArray when bit => 1,
            PlcDataType.Int16 or PlcDataType.UInt16 or PlcDataType.Int16Array or PlcDataType.UInt16Array when !bit => 1,
            PlcDataType.Int32 or PlcDataType.UInt32 or PlcDataType.Float or PlcDataType.Int32Array or PlcDataType.UInt32Array or PlcDataType.FloatArray when multiword => 2,
            PlcDataType.Int64 or PlcDataType.UInt64 or PlcDataType.Double or PlcDataType.Int64Array or PlcDataType.UInt64Array or PlcDataType.DoubleArray when multiword => 4,
            _ => throw new PlcTagException("FA-M3 数据类型与继电器或寄存器区域不匹配。")
        };
        int limit = bit ? 256 : 64;
        if (offset < 0 || count < 1 || count > limit / unitsPerElement || (!PlcDataTypeHelper.IsArray(type) && count != 1))
            throw new PlcTagException("FA-M3 元素数量或偏移无效，单帧最多 256 位或 64 字。");
        long start = index + (long)offset * unitsPerElement;
        int units = count * unitsPerElement;
        int maximumIndex = ascii ? (prefix == 1 ? 99999 : 9999) : int.MaxValue;
        if (start + units - 1 > maximumIndex) throw new PlcTagException("FA-M3 address out of range.");
        // Physical X/Y numbering has gaps between slots. Never merge or offset across a slot boundary.
        if (area is "X" or "Y" && (index / 10000 > 7 || index / 100 % 100 is < 1 or > 16 ||
            index % 100 < 1 || index % 100 + (long)offset + count - 1 > 64))
            throw new PlcTagException("FA-M3 I/O requires unit 0–7, slot 01–16 and points 01–64 within one slot.");
        return new(area, (int)start, units, bit ? 1 : 2, limit);
    }

    public override async ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType dataType, int elementCount, int elementOffset, CancellationToken cancellationToken)
    {
        var range = Parse(address, dataType, elementCount, elementOffset, ascii);
        byte[] values = await ReadAreaAsync(range, cancellationToken).ConfigureAwait(false);
        return LittleEndianPlcValue.Decode(dataType, elementCount, values);
    }

    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests) => ReadManyAsync(requests, default).AsTask().GetAwaiter().GetResult();

    public ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken cancellationToken) =>
        NativeRangeBatch.ReadAsync(this, "FA-M3", requests, r => Parse(r.Address, r.DataType, r.ElementCount, r.ElementOffset, ascii), ReadAreaAsync, cancellationToken);

    private async ValueTask<byte[]> ReadAreaAsync(NativeReadRange range, CancellationToken token)
    {
        var values = await TransferAsync(range, null, token).ConfigureAwait(false);
        ConvertWordBytes(range, values);
        return values;
    }

    public override async ValueTask WriteAsync(string address, PlcDataType dataType, string valueText, int elementOffset, CancellationToken cancellationToken)
    {
        string[] values = PlcDataTypeHelper.IsArray(dataType)
            ? valueText.Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries) : [valueText.Trim()];
        var range = Parse(address, dataType, values.Length, elementOffset, ascii);
        if (range.Area is "X" or "TS" or "CS") throw new PlcTagException($"FA-M3 {range.Area} is read-only.");
        var bytes = LittleEndianPlcValue.Encode(dataType, values);
        ConvertWordBytes(range, bytes);
        await TransferAsync(range, bytes, cancellationToken).ConfigureAwait(false);
    }

    private static void ConvertWordBytes(NativeReadRange range, byte[] bytes)
    {
        if (range.UnitBytes == 2)
            for (int i = 0; i < bytes.Length; i += 2) (bytes[i], bytes[i + 1]) = (bytes[i + 1], bytes[i]);
        else if (Array.Exists(bytes, b => b > 1))
            throw new PlcProtocolException(PlcReadFailureScope.Session, "Invalid FA-M3 relay value.");
    }

    private async ValueTask<byte[]> TransferAsync(NativeReadRange range, byte[]? payload, CancellationToken token)
    {
        bool write = payload != null;
        if (ascii)
        {
            var (command, bytes) = FaM3Ascii.Build(cpu, range, payload);
            var response = await ExchangeAsync(bytes, (byte)'\n', write, token).ConfigureAwait(false);
            return FaM3Ascii.Decode(cpu, command, range, write, response);
        }
        var request = new byte[12 + (payload?.Length ?? 0)];
        request[0] = (byte)((range.UnitBytes == 2 ? 0x10 : 0) + (write ? 2 : 1));
        request[1] = cpu;
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2), checked((ushort)(request.Length - 4)));
        // Table 3.4 assigns the alphabet position to these device attributes.
        ushort attribute = range.Area switch
        {
            "TS" => 0x20, "TP" => 0x21, "TI" => 0x25, "CS" => 0x30, "CP" => 0x31, "CI" => 0x35,
            _ => (ushort)(range.Area[0] - 'A' + 1)
        };
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(4), attribute);
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(6), range.Start);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(10), checked((ushort)range.Units));
        payload?.CopyTo(request, 12);
        var reply = await ExchangeLengthPrefixedAsync(request, write, token).ConfigureAwait(false);
        if (reply[0] != (request[0] | 0x80))
            throw new PlcProtocolException(PlcReadFailureScope.Session, "Unexpected FA-M3 response command.");
        if (reply[1] != 0)
        {
            var scope = reply[1] is 0x01 or 0x51 or 0x52 ? PlcReadFailureScope.Device : PlcReadFailureScope.Tag;
            throw new PlcProtocolException(scope, $"FA-M3 command 0x{request[0]:X2} returned termination code 0x{reply[1]:X2}.", reply[1].ToString("X2"));
        }
        if (reply.Length != 4 + (write ? 0 : range.Units * range.UnitBytes))
            throw new PlcProtocolException(PlcReadFailureScope.Session, "Unexpected FA-M3 response data length.");
        return reply[4..];
    }
}
