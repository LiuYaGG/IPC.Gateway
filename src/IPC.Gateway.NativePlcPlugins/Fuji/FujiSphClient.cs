using System.Buffers.Binary;
using System.Net.Sockets;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Fuji;

internal sealed class FujiSphClient : NativeTcpClient, IAsyncPlcBatchReadClient, IPlcBatchReadClient
{
    private const int HeaderLength = 20;
    private const int DescriptorLength = 6;
    // FEH259 allows 492 data bytes including the six-byte descriptor. Round down
    // to a multiple of four words so even a 64-bit array element stays in one frame.
    internal const int MaxWords = ((492 - DescriptorLength) / 8) * 4;
    private readonly int cpu;

    public FujiSphClient(PlcConnectionOptions options) : base(options)
    {
        cpu = options.Rack;
        if (cpu is < 0 or > 7) throw new ArgumentOutOfRangeException(nameof(options), "富士 SPH CPU 设置范围为 0～7。");
    }

    public override async ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType dataType, int elementCount, int elementOffset, CancellationToken cancellationToken)
    {
        var range = FujiSphDriver.Parse(address, dataType, elementCount, elementOffset);
        return LittleEndianPlcValue.Decode(dataType, elementCount, await ReadRangeAsync(range, cancellationToken).ConfigureAwait(false));
    }

    public ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken token) =>
        NativeRangeBatch.ReadAsync(this, "fuji-sph", requests, q => FujiSphDriver.Parse(q.Address, q.DataType, q.ElementCount, q.ElementOffset), ReadRangeAsync, token);

    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests) =>
        ReadManyAsync(requests, default).AsTask().GetAwaiter().GetResult();

    private async ValueTask<byte[]> ReadRangeAsync(NativeReadRange range, CancellationToken token)
    {
        var result = new byte[range.Units * 2];
        for (int i = 0; i < range.Units;)
        {
            int words = Math.Min(MaxWords, range.Units - i);
            var reply = await RequestAsync(range.Area, range.Start + i, words, default, token).ConfigureAwait(false);
            reply.AsSpan(HeaderLength + DescriptorLength).CopyTo(result.AsSpan(i * 2));
            i += words;
        }
        return result;
    }

    public override async ValueTask WriteAsync(string address, PlcDataType dataType, string valueText, int elementOffset, CancellationToken cancellationToken)
    {
        var values = PlcDataTypeHelper.IsArray(dataType)
            ? valueText.Split([',', ';', '\t', '\n', '\r', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : new[] { valueText.Trim() };
        var range = FujiSphDriver.Parse(address, dataType, values.Length, elementOffset);
        byte[] bytes = LittleEndianPlcValue.Encode(dataType, values);
        int width = PlcDataTypeHelper.GetElementSize(dataType) / 2;
        int max = MaxWords / width * width;
        for (int i = 0; i < range.Units;)
        {
            int words = Math.Min(max, range.Units - i);
            await RequestAsync(range.Area, range.Start + i, words, bytes.AsMemory(i * 2, words * 2), cancellationToken).ConfigureAwait(false);
            i += words;
        }
    }

    private async ValueTask<byte[]> RequestAsync(string area, int start, int count, ReadOnlyMemory<byte> write, CancellationToken token)
    {
        var request = new byte[HeaderLength + DescriptorLength + write.Length];
        request[0] = 0xfb; request[1] = 0x80; request[2] = 0x80;
        request[4] = 0xff;
        request[5] = cpu == 0 ? (byte)0x7a : (byte)0x7b;
        request[6] = cpu == 0 ? (byte)0 : (byte)(0xfe - cpu);
        request[8] = 0x11;
        request[14] = write.IsEmpty ? (byte)0 : (byte)1;
        request[17] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(18), (ushort)(DescriptorLength + write.Length));
        request[20] = area switch { "M1" => 2, "M3" => 4, "M10" => 8, _ => throw new ArgumentException(nameof(area)) };
        request[21] = (byte)start;
        request[22] = (byte)(start >> 8);
        request[23] = (byte)(start >> 16);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(24), (ushort)count);
        write.CopyTo(request.AsMemory(26));

        var reply = await ExchangeCustomAsync(request, !write.IsEmpty, ReadFrameAsync, token).ConfigureAwait(false);
        if (reply[0] != 0x80 || reply[1] != 0xfb || reply[2] != 0xc0)
            throw new PlcProtocolException(PlcReadFailureScope.Session, "富士 SPH 响应端口或事务不匹配。");
        if (reply[3] != 0 || reply[4] != 0)
        {
            byte code = reply[3] != 0 ? reply[3] : reply[4];
            var scope = code is 0x20 or 0x22 or 0x40 or 0x41 or 0x44 or 0x45 ? PlcReadFailureScope.Tag : PlcReadFailureScope.Device;
            throw new PlcProtocolException(scope, $"富士 SPH 返回错误 0x{code:X2}。", code.ToString("X2"));
        }
        if (!reply.AsSpan(5,13).SequenceEqual(request.AsSpan(5,13)) || reply.Length < 26 ||
            !reply.AsSpan(20,4).SequenceEqual(request.AsSpan(20,4)))
            throw new PlcProtocolException(PlcReadFailureScope.Session, "富士 SPH 响应与请求的目标、命令或地址不匹配。");
        if (BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(24)) != count)
            throw new PlcTagException("富士 SPH 返回的字数不足，请检查地址范围。");
        if (reply.Length != 26 + (write.IsEmpty ? count * 2 : 0))
            throw new PlcProtocolException(PlcReadFailureScope.Session, "富士 SPH 响应长度与请求不符。");
        return reply;
    }

    private static async ValueTask<byte[]> ReadFrameAsync(NetworkStream stream, CancellationToken token)
    {
        var header = new byte[HeaderLength];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(18));
        if (length > 492) throw new InvalidDataException("富士 SPH 响应超过 492 字节数据上限。");
        var reply = new byte[HeaderLength + length];
        header.CopyTo(reply, 0);
        await stream.ReadExactlyAsync(reply.AsMemory(HeaderLength), token).ConfigureAwait(false);
        return reply;
    }
}
