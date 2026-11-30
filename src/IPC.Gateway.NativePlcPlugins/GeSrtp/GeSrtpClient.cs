using System.Buffers.Binary;
using System.Net.Sockets;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.GeSrtp;

internal sealed class GeSrtpClient(PlcConnectionOptions options) : NativeTcpClient(options),
    IPlcBatchReadClient, IAsyncPlcBatchReadClient
{
    private const int HeaderSize = 56;
    private const int MaxWords = 128;
    private int sequence;

    protected override async ValueTask InitializeSessionAsync(NetworkStream stream, CancellationToken token)
    {
        byte[] init = new byte[HeaderSize];
        byte[] reply = await HandshakeAsync(init).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt16LittleEndian(reply) != 1 || reply.Length != HeaderSize)
            throw new InvalidDataException("Invalid SRTP initialization acknowledgement.");
        sequence = 1;
        byte[] session = MakeHeader(1, 0);
        session[0] = 8;
        session[42] = 0x4F; // Session control, start the SCADA session.
        session[43] = 1;
        reply = await HandshakeAsync(session).ConfigureAwait(false);
        ValidateAck(reply, session, 0);
        async ValueTask<byte[]> HandshakeAsync(byte[] frame)
        {
            await stream.WriteAsync(frame, token).ConfigureAwait(false);
            PlcDiagnosticTrace.Record("TX", frame);
            byte[] response = await ReadFrameAsync(stream, token).ConfigureAwait(false);
            PlcDiagnosticTrace.Record("RX", response);
            return response;
        }
    }

    public override async ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType dataType, int elementCount,
        int elementOffset, CancellationToken cancellationToken)
    {
        var range = ToRange(GeAddress.Parse(address, dataType, elementCount, elementOffset));
        return LittleEndianPlcValue.Decode(dataType, elementCount, await ReadWordsAsync(range, cancellationToken).ConfigureAwait(false));
    }

    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests) =>
        ReadManyAsync(requests, default).AsTask().GetAwaiter().GetResult();

    public ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken token) =>
        NativeRangeBatch.ReadAsync(this, "GE SRTP", requests,
            r => ToRange(GeAddress.Parse(r.Address, r.DataType, r.ElementCount, r.ElementOffset)), ReadWordsAsync, token);

    private static NativeReadRange ToRange(GeAddress addr) => GeAddress.GetSelector(addr.Area) >= 0x40
        ? new(addr.Area, addr.Index, addr.Units, 1, MaxWords * 8)
        : new(addr.Area, addr.Index, addr.Units, 2, MaxWords);

    private async ValueTask<byte[]> ReadWordsAsync(NativeReadRange range, CancellationToken token)
    {
        var bytes = new byte[range.Units * range.UnitBytes];
        for (int offset = 0; offset < range.Units;)
        {
            int units = Math.Min(range.MaxReadUnits, range.Units - offset);
            int index = range.Start + offset;
            bool bits = range.UnitBytes == 1;
            int size = bits ? ((index & 7) + units + 7) / 8 : units * 2;
            byte[] request = MakeRequest(range.Area, index, units, default);
            byte[] reply = await ExchangeCustomAsync(request, false, ReadFrameAsync, token).ConfigureAwait(false);
            int payload = ValidateAck(reply, request, size);
            if (bits)
            {
                for (int i = 0; i < units; i++)
                {
                    int bit = (index & 7) + i;
                    bytes[offset + i] = (byte)((reply[payload + bit / 8] >> (bit % 8)) & 1);
                }
            }
            else reply.AsSpan(payload, size).CopyTo(bytes.AsSpan(offset * 2));
            offset += units;
        }
        return bytes;
    }

    public override async ValueTask WriteAsync(string address, PlcDataType dataType, string valueText, int elementOffset,
        CancellationToken cancellationToken)
    {
        string[] values = PlcDataTypeHelper.IsArray(dataType) ? valueText.Split([',', ';', ' ', '\t', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries) : [valueText];
        var parsed = ToRange(GeAddress.Parse(address, dataType, values.Length, elementOffset));
        if (parsed.Area == "S") throw new PlcTagException("SRTP %S 系统状态区只读。");
        byte[] bytes = LittleEndianPlcValue.Encode(dataType, values);
        for (int offset = 0; offset < parsed.Units;)
        {
            int units = Math.Min(parsed.MaxReadUnits, parsed.Units - offset);
            int index = parsed.Start + offset;
            byte[] request;
            if (parsed.UnitBytes == 1)
            {
                var packed = new byte[((index & 7) + units + 7) / 8];
                for (int i = 0; i < units; i++)
                {
                    int bit = (index & 7) + i;
                    packed[bit / 8] |= (byte)(bytes[offset + i] << (bit % 8));
                }
                request = MakeRequest(parsed.Area, index, units, packed);
            }
            else request = MakeRequest(parsed.Area, index, units, bytes.AsSpan(offset * 2, units * 2));
            byte[] reply = await ExchangeCustomAsync(request, true, ReadFrameAsync, cancellationToken).ConfigureAwait(false);
            ValidateAck(reply, request, 0);
            offset += units;
        }
    }

    private byte[] MakeRequest(string area, int index, int words, ReadOnlySpan<byte> values)
    {
        bool extended = values.Length > 6;
        byte[] frame = MakeHeader((byte)Interlocked.Increment(ref sequence), extended ? values.Length : 0);
        int service = extended ? 50 : 42;
        frame[service] = values.IsEmpty ? (byte)4 : (byte)7;
        frame[service + 1] = GeAddress.GetSelector(area);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(service + 2), checked((ushort)index));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(service + 4), checked((ushort)words));
        values.CopyTo(frame.AsSpan(extended ? HeaderSize : 48));
        return frame;
    }

    private static byte[] MakeHeader(byte id, int extraBytes)
    {
        var frame = new byte[HeaderSize + extraBytes];
        frame[0] = 2;
        frame[2] = frame[30] = id;
        frame[9] = frame[17] = extraBytes == 0 ? (byte)1 : (byte)2;
        frame[31] = extraBytes == 0 ? (byte)0xC0 : (byte)0x80;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(36), 0x0E10); // CPU mailbox
        frame[40] = frame[41] = 1;
        if (extraBytes > 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), checked((ushort)extraBytes));
            frame[42] = 0x32;
            frame[48] = frame[49] = 1;
        }
        return frame;
    }

    private static async ValueTask<byte[]> ReadFrameAsync(NetworkStream stream, CancellationToken token)
    {
        byte[] header = new byte[HeaderSize];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int remaining = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4));
        if (remaining == 0) return header;
        if (remaining > MaxWords * 2) throw new InvalidDataException("SRTP response exceeds requested transfer limit.");
        Array.Resize(ref header, HeaderSize + remaining);
        await stream.ReadExactlyAsync(header.AsMemory(HeaderSize), token).ConfigureAwait(false);
        return header;
    }

    private static int ValidateAck(byte[] response, byte[] request, int bytes)
    {
        if (BinaryPrimitives.ReadUInt16LittleEndian(response) != 3 || response[2] != request[2] || response[3] != request[3])
            throw new PlcProtocolException(PlcReadFailureScope.Session, "Unexpected SRTP reply type or sequence.");

        byte layout = response[31];
        if (layout == 0xD1 || (layout == 0xD4 && (response[42] != 0 || response[43] != 0)))
        {
            string code = $"{response[42]:X2}/{response[43]:X2}";
            throw new PlcProtocolException(PlcReadFailureScope.Tag, $"SRTP PLC rejected request, major/minor {code}.", code);
        }
        if (layout == 0xD4 && response.Length == HeaderSize && bytes <= 6) return 44;
        if (layout == 0x94 && bytes > 0 && response.Length == HeaderSize + bytes) return HeaderSize;
        throw new PlcProtocolException(PlcReadFailureScope.Session, "Invalid SRTP reply layout or data length.");
    }
}
