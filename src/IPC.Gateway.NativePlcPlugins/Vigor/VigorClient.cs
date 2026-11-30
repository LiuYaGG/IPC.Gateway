using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Vigor;

internal sealed class VigorClient(PlcConnectionOptions options) : NativeBlockClient(options, "Vigor VS", true)
{
    private readonly byte station = options.Rack is >= 0 and <= 254 ? (byte)options.Rack : throw new ArgumentOutOfRangeException(nameof(options.Rack));
    protected override NativeReadRange Parse(string address, PlcDataType type, int count, int offset) => VigorAddress.Parse(address, type, count, offset);

    protected override async ValueTask<byte[]> ReadBlockAsync(NativeReadRange range, CancellationToken token)
    {
        var bytes = await ExchangeVsAsync(range, default, token).ConfigureAwait(false);
        if (range.UnitBytes != 1) return bytes;
        byte[] unpacked = new byte[range.Units];
        for (int i = 0; i < unpacked.Length; i++) unpacked[i] = (byte)((bytes[i / 8] >> (i % 8)) & 1);
        return unpacked;
    }

    protected override async ValueTask WriteBlockAsync(NativeReadRange range, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        if (range.UnitBytes == 1)
        {
            byte[] packed = new byte[(range.Units + 7) / 8];
            for (int i = 0; i < data.Length; i++) packed[i / 8] |= (byte)(data.Span[i] << (i % 8));
            data = packed;
        }
        _ = await ExchangeVsAsync(range, data, token).ConfigureAwait(false);
    }

    private async ValueTask<byte[]> ExchangeVsAsync(NativeReadRange range, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        bool writing = !data.IsEmpty, bits = range.UnitBytes == 1;
        byte[] body = new byte[10 + data.Length];
        body[0] = station;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(1), (ushort)(body.Length - 3));
        body[3] = (byte)(0x20 + (writing ? 8 : 0) + (bits ? 1 : 0));
        VigorAddress.Encode(range, body.AsSpan(4));
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(8), (ushort)range.Units);
        data.Span.CopyTo(body.AsSpan(10));
        using var request = new MemoryStream();
        request.Write([0x10, 2]);
        foreach (byte value in body)
        {
            request.WriteByte(value);
            if (value == 0x10) request.WriteByte(value);
        }
        request.Write([0x10, 3]);
        request.Write(Encoding.ASCII.GetBytes(Checksum(body).ToString("X2", CultureInfo.InvariantCulture)));
        byte[] frame = await ExchangeFrameAsync(request.ToArray(), writing, ReadFrameAsync, token).ConfigureAwait(false);
        var reply = new List<byte>();
        for (int i = 2; i < frame.Length - 4; i++)
        {
            reply.Add(frame[i]);
            if (frame[i] == 0x10) i++; // ReadFrameAsync has already verified escaping.
        }
        byte[] payload = reply.ToArray();
        if (payload.Length < 4 || payload[0] != station ||
            BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(1)) != payload.Length - 3 ||
            !byte.TryParse(frame.AsSpan(frame.Length - 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte checksum) ||
            Checksum(payload) != checksum)
            throw new PlcProtocolException(PlcReadFailureScope.Session, "Invalid Vigor VS station, size or checksum.");
        if (payload[3] != 0)
        {
            string code = $"0x{payload[3]:X2}";
            var scope = payload[3] is 0x04 or 0x06 ? PlcReadFailureScope.Tag : PlcReadFailureScope.Device;
            throw new PlcProtocolException(scope, $"Vigor VS command rejected: {code}.", code);
        }
        int expected = writing ? 0 : bits ? (range.Units + 7) / 8 : range.Units * range.UnitBytes;
        if (payload.Length != 4 + expected)
            throw new PlcProtocolException(PlcReadFailureScope.Session, "Vigor VS payload size mismatch.");
        return payload[4..];
    }

    private static byte Checksum(ReadOnlySpan<byte> data)
    {
        byte value = 0;
        foreach (byte b in data) value = unchecked((byte)(value + b));
        return value;
    }

    private static async ValueTask<byte[]> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        var frame = new byte[300];
        int length = 0, scan = 2, terminator = -1;
        while (length < frame.Length)
        {
            int read = await stream.ReadAsync(frame.AsMemory(length), token).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("Vigor VS closed the connection.");
            length += read;
            if (length < 2) continue;
            if (frame[0] != 0x10 || frame[1] != 6) throw new InvalidDataException("Invalid Vigor VS response start.");
            while (terminator < 0 && scan + 1 < length)
            {
                if (frame[scan++] != 0x10) continue;
                byte escaped = frame[scan++];
                if (escaped == 3) terminator = scan;
                else if (escaped != 0x10) throw new InvalidDataException("Invalid Vigor VS escape sequence.");
            }
            if (terminator >= 0 && length >= terminator + 2)
            {
                if (length != terminator + 2) throw new InvalidDataException("Unexpected Vigor VS trailer.");
                return frame[..length];
            }
        }
        throw new InvalidDataException("Vigor VS frame exceeds device transfer limit.");
    }
}
