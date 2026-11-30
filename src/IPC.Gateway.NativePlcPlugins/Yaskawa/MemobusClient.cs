using System.Buffers.Binary;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Yaskawa;

internal sealed class MemobusClient : NativeTcpClient, IPlcBatchReadClient, IAsyncPlcBatchReadClient
{
    private readonly byte _cpu;
    private readonly SemaphoreSlim _sequenceGate = new(1);
    private byte _sequence;

    public MemobusClient(PlcConnectionOptions options) : base(options, supportsUdp: true)
    {
        if (options.Rack is < 0 or > 15) throw new ArgumentOutOfRangeException(nameof(options.Rack));
        _cpu = (byte)options.Rack;
    }

    public override async ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType dataType, int elementCount,
        int elementOffset, CancellationToken cancellationToken)
    {
        var range = YaskawaMemobusDriver.Parse(address, dataType, elementCount, elementOffset);
        var bytes = await ReadRangeAsync(range, cancellationToken).ConfigureAwait(false);
        return LittleEndianPlcValue.Decode(dataType, elementCount, bytes);
    }

    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests) =>
        ReadManyAsync(requests, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken token) =>
        NativeRangeBatch.ReadAsync(this, "MP-218", requests,
            r => YaskawaMemobusDriver.Parse(r.Address, r.DataType, r.ElementCount, r.ElementOffset),
            ReadRangeAsync, token);

    private async ValueTask<byte[]> ReadRangeAsync(NativeReadRange range, CancellationToken token)
    {
        var bytes = new byte[range.Units * range.UnitBytes];
        byte function = range.Area switch { "COIL" => 0x01, "INPUT" => 0x02, "HR" => 0x09, "IR" => 0x0A,
            _ => throw new ArgumentOutOfRangeException(nameof(range)) };
        for (int i = 0; i < range.Units;)
        {
            int count = Math.Min(range.Units - i, range.MaxReadUnits);
            var packet = BuildRequest(function, range.Start + i, count, []);
            byte[] reply = await SendAsync(packet, false, token).ConfigureAwait(false);
            if (range.UnitBytes == 1)
            {
                if (reply.Length != 17 + (count + 7) / 8) throw new PlcProtocolException(PlcReadFailureScope.Session, "MEMOBUS bit count mismatch.");
                for (int bit = 0; bit < count; bit++)
                    bytes[i + bit] = (byte)((reply[17 + bit / 8] >> (bit % 8)) & 1);
            }
            else
            {
                if (reply.Length != 20 + count * 2 || BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(18)) != count)
                    throw new PlcProtocolException(PlcReadFailureScope.Session, "MEMOBUS register count mismatch.");
                reply.AsSpan(20).CopyTo(bytes.AsSpan(i * 2));
            }
            i += count;
        }
        return bytes;
    }

    public override async ValueTask WriteAsync(string address, PlcDataType dataType, string valueText, int elementOffset,
        CancellationToken cancellationToken)
    {
        string[] values = PlcDataTypeHelper.IsArray(dataType)
            ? valueText.Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries) : [valueText.Trim()];
        var range = YaskawaMemobusDriver.Parse(address, dataType, values.Length, elementOffset);
        if (range.Area is "IR" or "INPUT")
            throw new PlcTagException($"MEMOBUS area {range.Area} is read-only.");
        byte[] bytes = LittleEndianPlcValue.Encode(dataType, values);
        bool bits = range.UnitBytes == 1;
        // 507 words are supported by SFC 0B. 504 keeps 32/64-bit array elements in one write.
        int max = bits ? 800 : 504;
        for (int i = 0; i < range.Units;)
        {
            int count = Math.Min(max, range.Units - i);
            byte[] data = bits ? PackCoils(bytes.AsSpan(i, count)) : bytes.AsSpan(i * 2, count * 2).ToArray();
            byte[] packet = BuildRequest((byte)(bits ? 0x0F : 0x0B), range.Start + i, count, data);
            byte[] reply = await SendAsync(packet, true, cancellationToken).ConfigureAwait(false);
            int addressAt = bits ? 17 : 18;
            if (reply.Length != addressAt + 4 || !reply.AsSpan(addressAt, 4).SequenceEqual(packet.AsSpan(addressAt, 4)))
                throw new PlcProtocolException(PlcReadFailureScope.Session, "MEMOBUS write acknowledgment address or count mismatch.");
            i += count;
        }
    }

    private static byte[] PackCoils(ReadOnlySpan<byte> values)
    {
        var packed = new byte[(values.Length + 7) / 8];
        for (int i = 0; i < values.Length; i++)
            packed[i / 8] |= (byte)(values[i] << (i % 8));
        return packed;
    }

    private byte[] BuildRequest(byte function, int address, int count, ReadOnlySpan<byte> data)
    {
        bool extendedWord = function is 0x09 or 0x0A or 0x0B;
        var frame = new byte[(extendedWord ? 22 : 21) + data.Length];
        frame[0] = 0x11;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6), (ushort)frame.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(12), (ushort)(frame.Length - 14));
        frame[14] = 0x20;
        frame[15] = function;
        frame[16] = (byte)(_cpu << 4);
        if (extendedWord)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(18), (ushort)address);
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(20), (ushort)count);
            data.CopyTo(frame.AsSpan(22));
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(17), (ushort)address);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(19), (ushort)count);
            data.CopyTo(frame.AsSpan(21));
        }
        return frame;
    }

    private async ValueTask<byte[]> SendAsync(byte[] packet, bool writing, CancellationToken token)
    {
        byte[] response;
        await _sequenceGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Allocate the identification number in dispatch order even for simultaneous callers.
            packet[1] = _sequence;
            response = await ExchangeFrameAsync(packet, writing, ReadFrameAsync, token).ConfigureAwait(false);
            _sequence = unchecked((byte)(_sequence + 1));
        }
        finally { _sequenceGate.Release(); }
        // A non-MP master uses channel zero. The controller assigns its own response source channel.
        if (response[0] != 0x19 || response[1] != packet[1] || response[2] != 0 ||
            response[14] != 0x20 || response[16] != _cpu ||
            BinaryPrimitives.ReadUInt16LittleEndian(response.AsSpan(12)) != response.Length - 14)
            throw new PlcProtocolException(PlcReadFailureScope.Session, "MEMOBUS response type, transaction, destination, CPU or length mismatch.");
        if (response[15] == (packet[15] | 0x80) && response.Length == 18)
        {
            byte code = response[17];
            var scope = code is 1 or 2 or 3 ? PlcReadFailureScope.Tag : PlcReadFailureScope.Device;
            throw new PlcProtocolException(scope, $"MEMOBUS function 0x{packet[15]:X2} returned 0x{code:X2}.", $"0x{code:X2}");
        }
        if (response[15] != packet[15]) throw new PlcProtocolException(PlcReadFailureScope.Session, "MEMOBUS response function mismatch.");
        return response;
    }

    private static async ValueTask<byte[]> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        byte[] header = new byte[12];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
        if (length is < 17 or > 1036) throw new PlcProtocolException(PlcReadFailureScope.Session, "Invalid MEMOBUS 218 response length.");
        var frame = new byte[length];
        header.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(12), token).ConfigureAwait(false);
        return frame;
    }
}
