using System.Buffers.Binary;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Toyopuc;

internal sealed class ToyopucClient(PlcConnectionOptions options) : NativeTcpClient(options, supportsUdp: true), IAsyncPlcBatchReadClient, IPlcBatchReadClient
{
    public override async ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType dataType, int elementCount, int elementOffset, CancellationToken cancellationToken)
    {
        var range = ToyopucDriver.Parse(address, dataType, elementCount, elementOffset);
        var bytes = await ReadRangeAsync(range, cancellationToken).ConfigureAwait(false);
        return LittleEndianPlcValue.Decode(dataType, elementCount, bytes);
    }

    public ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken token) =>
        NativeRangeBatch.ReadAsync(this, "toyopuc", requests, q => ToyopucDriver.Parse(q.Address, q.DataType, q.ElementCount, q.ElementOffset), ReadRangeAsync, token);
    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests) => ReadManyAsync(requests, default).AsTask().GetAwaiter().GetResult();

    private async ValueTask<byte[]> ReadRangeAsync(NativeReadRange range, CancellationToken token)
    {
        var bytes = new byte[range.Units * range.UnitBytes];
        int program = range.Area == "B" ? 0 : range.Area[1] - '0';
        for (int i = 0; i < range.Units;)
        {
            int units = Math.Min(range.MaxReadUnits, range.Units - i);
            int start = range.Start + i;
            if (range.UnitBytes == 1)
            {
                var body = BitPoints(program, start, units, default);
                var response = await RequestAsync(0x98, body, (units + 7) / 8, false, token).ConfigureAwait(false);
                for (int j = 0; j < units; j++) bytes[i + j] = (byte)((response[5 + j / 8] >> (j % 8)) & 1);
            }
            else
            {
                var body = WordRequest(program, start, units, default);
                var response = await RequestAsync(program == 0 ? (byte)0x1c : (byte)0x94, body, units * 2, false, token).ConfigureAwait(false);
                response.AsSpan(5).CopyTo(bytes.AsSpan(i * 2));
            }
            i += units;
        }
        return bytes;
    }

    public override async ValueTask WriteAsync(string address, PlcDataType dataType, string valueText, int elementOffset, CancellationToken cancellationToken)
    {
        var values = PlcDataTypeHelper.IsArray(dataType)
            ? valueText.Split([',', ';', '\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : new[] { valueText.Trim() };
        var range = ToyopucDriver.Parse(address, dataType, values.Length, elementOffset);
        if (range.Area.EndsWith('X')) throw new PlcTagException("TOYOPUC X 输入点只读。");
        byte[] data = LittleEndianPlcValue.Encode(dataType, values);
        int program = range.Area == "B" ? 0 : range.Area[1] - '0';
        for (int i = 0; i < range.Units;)
        {
            int units = Math.Min(range.MaxReadUnits, range.Units - i);
            var part = data.AsMemory(i * range.UnitBytes, units * range.UnitBytes);
            bool bit = range.UnitBytes == 1;
            byte[] body = bit ? BitPoints(program, range.Start + i, units, part.Span) : WordRequest(program, range.Start + i, units, part.Span);
            byte cmd = bit ? (byte)0x99 : program == 0 ? (byte)0x1d : (byte)0x95;
            await RequestAsync(cmd, body, 0, true, cancellationToken).ConfigureAwait(false);
            i += units;
        }
    }

    private static byte[] BitPoints(int program, int start, int count, ReadOnlySpan<byte> values)
    {
        int stride = values.IsEmpty ? 3 : 4;
        byte[] body = new byte[3 + count * stride];
        body[0] = (byte)count; // bit count, byte count, word count
        for (int i = 0; i < count; i++)
        {
            int pos = 3 + i * stride;
            int bit = start + i;
            body[pos] = (byte)(((bit & 7) << 4) | program);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(pos + 1), (ushort)(bit / 8));
            if (!values.IsEmpty) body[pos + 3] = values[i];
        }
        return body;
    }

    private static byte[] WordRequest(int program, int start, int count, ReadOnlySpan<byte> values)
    {
        int pos = program == 0 ? 0 : 1;
        byte[] body = new byte[pos + 2 + (values.IsEmpty ? 2 : values.Length)];
        if (program != 0) body[0] = (byte)program;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(pos), (ushort)start);
        if (values.IsEmpty) BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(pos + 2), (ushort)count);
        else values.CopyTo(body.AsSpan(pos + 2));
        return body;
    }

    private async ValueTask<byte[]> RequestAsync(byte cmd, byte[] body, int expected, bool writing, CancellationToken token)
    {
        var request = new byte[5 + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(2), (ushort)(body.Length + 1));
        request[4] = cmd;
        body.CopyTo(request, 5);
        var reply = await ExchangeFrameAsync(request, writing, ReadFrameAsync, token).ConfigureAwait(false);
        if (reply[0] != 0x80 || (reply[4] != cmd && (reply[1] == 0 || reply.Length > 5)))
            throw new PlcProtocolException(PlcReadFailureScope.Session, "TOYOPUC 响应类型或命令不匹配。");
        if (reply[1] != 0)
        {
            byte detail = reply[^1];
            var scope = reply[1] == 0x10 && detail is >= 0x20 and <= 0x4f ? PlcReadFailureScope.Tag : PlcReadFailureScope.Device;
            throw new PlcProtocolException(scope, $"TOYOPUC 返回错误 RC=0x{reply[1]:X2}，详细代码 0x{detail:X2}。", detail.ToString("X2"));
        }
        if (reply.Length != expected + 5) throw new PlcProtocolException(PlcReadFailureScope.Session, "TOYOPUC 响应长度不正确。");
        return reply;
    }

    private static async ValueTask<byte[]> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2));
        if (size is < 1 or > 1025) throw new InvalidDataException("TOYOPUC 响应帧长度无效。");
        var frame = new byte[4 + size];
        header.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(4), token).ConfigureAwait(false);
        return frame;
    }
}
