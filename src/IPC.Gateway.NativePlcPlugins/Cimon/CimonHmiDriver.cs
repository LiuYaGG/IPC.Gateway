using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Cimon;

public sealed class CimonHmiDriver() : NativeProtocolDriver("native.cimon-hmi", "CIMON PLC Ethernet HMI (TCP/UDP)", 10260, supportsUdp: true)
{
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new CimonClient(options);
    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var parameters = base.GetConnectionParameters();
        parameters.Single(p => p.Key == "port").UdpDefaultPort = 10262;
        return parameters;
    }
    public override PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address, PlcDataType dataType, int elementCount, int elementOffset)
    {
        try
        {
            var range = CimonClient.Parse(address, dataType, elementCount, elementOffset);
            return PlcTagValidationResult.Valid(address.Trim().ToUpperInvariant(), range.Area, range.Start);
        }
        catch (PlcTagException error) { return PlcTagValidationResult.Invalid(address, error.Message); }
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

internal sealed class CimonClient(PlcConnectionOptions options) : NativeTcpClient(options, supportsUdp: true), IAsyncPlcBatchReadClient, IPlcBatchReadClient
{
    private readonly SemaphoreSlim sequenceGate = new(1);
    private byte nextFrame;
    internal static NativeReadRange Parse(string address, PlcDataType type, int count, int offset)
    {
        var text = (address ?? "").Trim().ToUpperInvariant();
        if (text.Length < 2 || !"DXYMKL".Contains(text[0]) || offset < 0 || count <= 0 ||
            (!PlcDataTypeHelper.IsArray(type) && count != 1))
            throw new PlcTagException("Invalid CIMON device, element count or offset.");
        bool bit = text[0] != 'D';
        if (bit ? type is not (PlcDataType.Bool or PlcDataType.BoolArray) :
            type is not (PlcDataType.Int16 or PlcDataType.UInt16 or PlcDataType.Int16Array or PlcDataType.UInt16Array))
            throw new PlcTagException("Use Bool for CIMON relays and Int16 or UInt16 for D registers.");
        ReadOnlySpan<char> digits = text.AsSpan(1);
        int bitIndex = 0;
        if (bit)
        {
            if (!int.TryParse(digits[^1..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out bitIndex))
                throw new PlcTagException("CIMON relay address must end in bit 0–F.");
            digits = digits[..^1];
        }
        int word = 0;
        if (digits.Length > (bit ? 5 : 6) || (!digits.IsEmpty && !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out word)))
            throw new PlcTagException("Invalid CIMON word address.");
        int limit = bit ? 256 : 64;
        long start = (bit ? word * 16L + bitIndex : word) + offset;
        if (count > limit || start + count > (bit ? 1600000 : 1000000))
            throw new PlcTagException("CIMON request exceeds device address or block length limits.");
        return new(text[..1], (int)start, count, bit ? 1 : 2, limit);
    }

    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests) => ReadManyAsync(requests, default).AsTask().GetAwaiter().GetResult();

    public ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken cancellationToken) =>
        NativeRangeBatch.ReadAsync(this, "CIMON HMI", requests, r => Parse(r.Address, r.DataType, r.ElementCount, r.ElementOffset), ReadAreaAsync, cancellationToken);

    public override async ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType dataType, int elementCount, int elementOffset, CancellationToken cancellationToken)
    {
        var bytes = await ReadAreaAsync(Parse(address, dataType, elementCount, elementOffset), cancellationToken).ConfigureAwait(false);
        return LittleEndianPlcValue.Decode(dataType, elementCount, bytes);
    }

    private async ValueTask<byte[]> ReadAreaAsync(NativeReadRange range, CancellationToken token)
    {
        var bytes = await TransferAsync(range, null, token).ConfigureAwait(false);
        for (int i = 0; i < bytes.Length;)
        {
            if (range.UnitBytes == 2)
            {
                (bytes[i], bytes[i + 1]) = (bytes[i + 1], bytes[i]);
                i += 2;
            }
            else
            {
                bytes[i] = bytes[i] switch { (byte)'0' => 0, (byte)'1' => 1, _ => throw InvalidFrame("invalid bit data") };
                i++;
            }
        }
        return bytes;
    }

    public override async ValueTask WriteAsync(string address, PlcDataType dataType, string valueText, int elementOffset, CancellationToken cancellationToken)
    {
        var values = PlcDataTypeHelper.IsArray(dataType)
            ? valueText.Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries) : [valueText.Trim()];
        var range = Parse(address, dataType, values.Length, elementOffset);
        if (range.Area == "X") throw new PlcTagException("CIMON inputs are read-only.");
        var bytes = LittleEndianPlcValue.Encode(dataType, values);
        if (range.UnitBytes == 1)
            for (int i = 0; i < bytes.Length; i++) bytes[i] += (byte)'0';
        else
            for (int i = 0; i < bytes.Length; i += 2) (bytes[i], bytes[i + 1]) = (bytes[i + 1], bytes[i]);
        await TransferAsync(range, bytes, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<byte[]> TransferAsync(NativeReadRange range, byte[]? values, CancellationToken token)
    {
        bool write = values != null;
        var command = (byte)(range.UnitBytes == 2 ? (write ? 'W' : 'R') : (write ? 'w' : 'r'));
        var frame = new byte[26 + (values?.Length ?? 0)];
        "KDT_PLC_M"u8.CopyTo(frame);
        frame[10] = command;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(12), (ushort)(frame.Length - 16));
        string address = range.UnitBytes == 2 ? range.Start.ToString("D6", CultureInfo.InvariantCulture) :
            FormattableString.Invariant($"{range.Start / 16:D5}{range.Start % 16:X1}");
        Encoding.ASCII.GetBytes(range.Area + "0" + address, frame.AsSpan(14));
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(22), (ushort)range.Units);
        values?.CopyTo(frame, 24);
        // The frame number must advance in actual send order even when diagnostics issue concurrent reads.
        await sequenceGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            frame[9] = nextFrame;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(frame.Length - 2), Checksum(frame));
            var reply = await ExchangeFrameAsync(frame, write, ReadFrameAsync, token).ConfigureAwait(false);
            nextFrame = (byte)((nextFrame + 1) & 127);
            if (!reply.AsSpan(0, 9).SequenceEqual("KDT_PLC_S"u8) || reply[9] != (frame[9] | 128) || reply[11] != 0 ||
                Checksum(reply) != BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(reply.Length - 2)))
                throw InvalidFrame("invalid ID, sequence, reserved field or checksum");
            if (reply[10] == 'A')
            {
                if (reply.Length != 18) throw InvalidFrame("invalid ACK length");
                ushort code = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(14));
                if (code != 0)
                {
                    var scope = code switch
                    {
                        0x01 or 0x08 or 0x10 => PlcReadFailureScope.Device,
                        0x09 or 0x0A or 0x0B => PlcReadFailureScope.Session,
                        _ => PlcReadFailureScope.Tag
                    };
                    throw new PlcProtocolException(scope, $"CIMON HMI returned 0x{code:X4}.", code.ToString("X4"));
                }
                if (!write) throw InvalidFrame("read result has no data");
                return [];
            }
            if (write || reply[10] != command || reply.Length != 26 + range.Units * range.UnitBytes ||
                !frame.AsSpan(14, 10).SequenceEqual(reply.AsSpan(14, 10)))
                throw InvalidFrame("response command, length or device address mismatch");
            return reply[24..^2];
        }
        finally { sequenceGate.Release(); }
    }

    private static PlcProtocolException InvalidFrame(string reason) => new(PlcReadFailureScope.Session, $"CIMON HMI: {reason}.");

    private static ushort Checksum(byte[] frame)
    {
        int sum = 0;
        for (int i = 0; i < frame.Length - 2; i++) sum += frame[i];
        return (ushort)sum;
    }

    private static async ValueTask<byte[]> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[14];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(12));
        if (length > 1456) throw InvalidFrame("payload exceeds 1456 bytes");
        var frame = new byte[16 + length];
        header.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(14), token).ConfigureAwait(false);
        return frame;
    }
}
