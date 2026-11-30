using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Xinje;

public sealed class XinjeExtendedDriver() : NativeBlockDriver("native.xinje-internal", "XINJE XD/XL Internal TCP (24-bit)", 502, true, 255)
{
    internal static readonly Dictionary<string, byte> Areas = new(StringComparer.Ordinal)
    {
        ["X"]=1, ["Y"]=2, ["M"]=3, ["S"]=4, ["T"]=5, ["C"]=6, ["ET"]=7, ["HM"]=8, ["HS"]=9,
        ["HT"]=10, ["HC"]=11, ["HSC"]=12, ["SM"]=13,
        ["D"]=128, ["TD"]=129, ["CD"]=130, ["SD"]=131, ["ETD"]=133, ["ID"]=134, ["QD"]=135,
        ["HD"]=136, ["HTD"]=137, ["HCD"]=138, ["HSCD"]=139, ["HSD"]=140, ["FD"]=141, ["SFD"]=142
    };
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new XinjeExtendedClient(options);
    protected override string[] AddressExamples => ["D100", "M100"];
    private protected override NativeReadRange Parse(string address, PlcDataType type, int count, int offset) => Address(address,type,count,offset);
    internal static NativeReadRange Address(string address, PlcDataType type, int count, int offset)
    {
        string text = (address ?? "").Trim().ToUpperInvariant();
        int pos = 0;
        while (pos < text.Length && char.IsAsciiLetter(text[pos])) pos++;
        string area = text[..pos];
        if (!Areas.TryGetValue(area, out var code) || pos == text.Length || !int.TryParse(text.AsSpan(pos), NumberStyles.None, CultureInfo.InvariantCulture, out int start))
            throw new PlcTagException("信捷地址格式无效，如 D100、HD100、M100 或 X10。");
        if (area is "X" or "Y")
        {
            try { start = Convert.ToInt32(text[pos..], 8); }
            catch (Exception e) when (e is FormatException or OverflowException) { throw new PlcTagException("X/Y 地址使用八进制。", e); }
        }
        bool bit = code < 128;
        if (bit ? type is not (PlcDataType.Bool or PlcDataType.BoolArray) :
            type is not (PlcDataType.Int16 or PlcDataType.UInt16 or PlcDataType.Int32 or PlcDataType.UInt32 or PlcDataType.Int64 or PlcDataType.UInt64 or PlcDataType.Float or PlcDataType.Double or
            PlcDataType.Int16Array or PlcDataType.UInt16Array or PlcDataType.Int32Array or PlcDataType.UInt32Array or PlcDataType.Int64Array or PlcDataType.UInt64Array or PlcDataType.FloatArray or PlcDataType.DoubleArray))
            throw new PlcTagException("信捷位区使用 Bool；字区支持 16/32/64 位数值及数组。");
        return NativeBlockClient.ValidateRange(area,start,type,count,offset,bit ? 1 : PlcDataTypeHelper.GetElementSize(type)/2,bit ? 1 : 2,bit ? 1920 : 120,0x1000000);
    }
}

internal sealed class XinjeExtendedClient(PlcConnectionOptions options) : NativeBlockClient(options, "XINJE Internal TCP")
{
    private readonly byte station = options.Rack is >= 1 and <= 255 ? (byte)options.Rack : throw new ArgumentException("信捷站号应为 1～255。");
    private int sequence;
    protected override NativeReadRange Parse(string address, PlcDataType type, int count, int offset) => XinjeExtendedDriver.Address(address,type,count,offset);
    protected override async ValueTask<byte[]> ReadBlockAsync(NativeReadRange r, CancellationToken token)
    {
        bool bits = r.UnitBytes == 1;
        var reply = await Transmit(r, null, token).ConfigureAwait(false);
        int size = bits ? (r.Units + 7) / 8 : r.Units * 2;
        if (reply.Length != 9 + size || reply[8] != size) throw new PlcProtocolException(PlcReadFailureScope.Batch,"信捷读响应长度不匹配。");
        if (!bits) return ReverseWordBytes(reply.AsSpan(9));
        var unpacked = new byte[r.Units];
        for (int i = 0; i < r.Units; i++) unpacked[i] = (byte)((reply[9 + i / 8] >> (i % 8)) & 1);
        return unpacked;
    }
    protected override async ValueTask WriteBlockAsync(NativeReadRange r, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        if (r.Area is "X" or "ID" or "QD" or "SFD" or "HSCD") throw new PlcTagException($"信捷 {r.Area} 区只读。");
        byte[] body;
        if (r.UnitBytes == 1)
        {
            body = new byte[(r.Units + 7)/8];
            for (int i = 0; i < r.Units; i++) if (data.Span[i] != 0) body[i/8] |= (byte)(1 << (i%8));
        }
        else body = ReverseWordBytes(data.Span);
        await Transmit(r, body, token).ConfigureAwait(false);
    }
    private static byte[] ReverseWordBytes(ReadOnlySpan<byte> source)
    {
        byte[] result = source.ToArray();
        for (int i = 0; i < result.Length; i += 2) (result[i], result[i+1]) = (result[i+1], result[i]);
        return result;
    }
    private async ValueTask<byte[]> Transmit(NativeReadRange r, byte[]? data, CancellationToken token)
    {
        bool write = data != null, bit = r.UnitBytes == 1;
        byte fn = bit ? (write ? (byte)31 : (byte)30) : (write ? (byte)33 : (byte)32);
        byte[] request = new byte[14 + (data == null ? 0 : 1 + data.Length)];
        BinaryPrimitives.WriteUInt16BigEndian(request, unchecked((ushort)Interlocked.Increment(ref sequence)));
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(4), (ushort)(request.Length-6));
        request[6] = station; request[7] = fn; request[8] = XinjeExtendedDriver.Areas[r.Area];
        request[9] = (byte)(r.Start >> 16); request[10] = (byte)(r.Start >> 8); request[11] = (byte)r.Start;
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(12), (ushort)r.Units);
        if (data != null) { request[14] = checked((byte)data.Length); data.CopyTo(request,15); }
        var reply = await ExchangeCustomAsync(request, write, async (stream, ct) =>
        {
            byte[] header = new byte[6];
            await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            int size = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
            if (!header.AsSpan(0,4).SequenceEqual(request.AsSpan(0,4)) || size is < 2 or > 253)
                throw new InvalidDataException("信捷响应事务号或长度错误。");
            var frame = new byte[6 + size];
            header.CopyTo(frame,0);
            await stream.ReadExactlyAsync(frame.AsMemory(6), ct).ConfigureAwait(false);
            if (frame[6] != station || (frame[7] & 0x7f) != fn || (frame[7] != fn && frame.Length != 9))
                throw new InvalidDataException("信捷响应站号或功能码错误。");
            if (write && frame[7] == fn && !frame.AsSpan(8).SequenceEqual(request.AsSpan(8,6)))
                throw new InvalidDataException("信捷写入确认地址或数量错误。");
            return frame;
        }, token).ConfigureAwait(false);
        if (reply[7] != fn) throw new PlcProtocolException(reply[8] is 1 or 2 or 3 ? PlcReadFailureScope.Tag : PlcReadFailureScope.Device,
            $"信捷扩展功能 0x{fn:X2} 返回 0x{reply[8]:X2}。");
        return reply;
    }
}
