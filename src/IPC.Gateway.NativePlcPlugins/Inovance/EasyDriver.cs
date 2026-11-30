using System.Buffers.Binary;
using System.Globalization;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Inovance;

public sealed class EasyDriver() : NativeBlockDriver("native.inovance-easy", "Inovance Easy Ethernet TCP", 5000)
{
    protected override string[] AddressExamples => ["M0", "D100"];
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new EasyClient(options);
    private protected override NativeReadRange Parse(string address, PlcDataType type, int count, int offset) =>
        EasyClient.Address(address, type, count, offset);
}

internal sealed class EasyClient(PlcConnectionOptions options) : NativeBlockClient(options, "Inovance Easy")
{
    private static readonly Dictionary<char, uint> Banks = new()
    {
        ['X'] = 0, ['Y'] = 0x80000, ['M'] = 0x100000, ['S'] = 0x180000, ['B'] = 0x200000,
        ['D'] = 0x400000, ['R'] = 0x500000, ['W'] = 0x600000
    };

    protected override NativeReadRange Parse(string address, PlcDataType type, int count, int offset) => Address(address, type, count, offset);
    internal static NativeReadRange Address(string address, PlcDataType type, int count, int offset)
    {
        string text = (address ?? "").Trim().ToUpperInvariant();
        if (type is PlcDataType.Coil or PlcDataType.CoilArray or PlcDataType.DiscreteInput or PlcDataType.DiscreteInputArray or PlcDataType.String)
            throw new PlcTagException("Easy Ethernet 支持数值、位及对应数组。");
        bool bit = type is PlcDataType.Bool or PlcDataType.BoolArray;
        int width = PlcDataTypeHelper.GetElementSize(type);
        if (text.StartsWith("UW") || text.StartsWith("UB"))
        {
            if (text.Length is < 3 or > 10 || !uint.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint absolute) ||
                bit != (text[1] == 'B') || (!bit && absolute % 8 != 0))
                throw new PlcTagException("Easy UB/UW 使用十六进制绝对位地址，UW 需要按字节对齐。");
            uint bank = absolute & 0xFFF00000u;
            int relative = (int)(absolute & 0xFFFFF);
            return ValidateRange($"{bank:X8}/{(bit ? "bit" : "byte")}", bit ? relative : relative / 8,
                type, count, offset, width, 1, bit ? 2048 : 256, bit ? 0x100000 : 0x20000);
        }
        if (text.Length < 2 || !Banks.TryGetValue(text[0], out uint selector))
            throw new PlcTagException("Easy Ethernet 地址示例：D100、D100.3、X10、M20、UW2100010。");
        bool word = text[0] is 'D' or 'R' or 'W';
        int dot = text.IndexOf('.');
        var digits = text.AsSpan(1, (dot < 0 ? text.Length : dot) - 1);
        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int number) || digits.Length > 7)
            throw new PlcTagException("Easy Ethernet 元件号无效。");
        if (text[0] is 'X' or 'Y')
        {
            if (digits.ContainsAnyExceptInRange('0','7')) throw new PlcTagException("Easy X/Y 元件号使用八进制。");
            number = Convert.ToInt32(digits.ToString(), 8);
        }
        int position;
        if (dot >= 0)
        {
            if (!word || !bit || !int.TryParse(text.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int shift) || shift > 15)
                throw new PlcTagException("Easy 字内位仅支持 .0 至 .15。");
            position = number * 16 + shift;
        }
        else if (word && !bit) position = number * 2;
        else if (!word && bit) position = number;
        else throw new PlcTagException("Easy 字寄存器使用数值类型，位元件或寄存器内的位使用 Bool 类型。");
        int limit = word ? (bit ? 0x100000 : 0x20000) : 0x80000;
        return ValidateRange($"{selector:X8}/{(bit ? "bit" : "byte")}", position, type, count, offset, width, 1,
            bit ? 2048 : 256, limit);
    }

    protected override ValueTask<byte[]> ReadBlockAsync(NativeReadRange range, CancellationToken token) => TransferAsync(range, default, token);
    protected override async ValueTask WriteBlockAsync(NativeReadRange range, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        _ = await TransferAsync(range, data, token).ConfigureAwait(false);
    }

    private async ValueTask<byte[]> TransferAsync(NativeReadRange range, ReadOnlyMemory<byte> value, CancellationToken token)
    {
        bool bits = range.Area.EndsWith("/bit", StringComparison.Ordinal);
        bool write = !value.IsEmpty;
        uint bank = uint.Parse(range.Area.AsSpan(0, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        uint bitAddress = bank + (uint)(bits ? range.Start : range.Start * 8);
        int bitCount = bits ? range.Units : range.Units * 8;
        int dataBytes = (bitCount + 7) / 8;
        byte[] request = new byte[22 + (write ? dataBytes : 0)];
        BinaryPrimitives.WriteUInt16LittleEndian(request, (ushort)request.Length);
        request[2] = 1;
        request[3] = 3;
        request[4] = 1;
        request[8] = (byte)(write ? 2 : 1);
        request[10] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(14), bitAddress);
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(18), bitCount);
        if (write)
        {
            if (bits)
                for (int i = 0; i < value.Length; i++) request[22 + i / 8] |= (byte)(value.Span[i] << (i % 8));
            else value.Span.CopyTo(request.AsSpan(22));
        }
        byte[] reply = await ExchangeFrameAsync(request, write, ReadReplyAsync, token).ConfigureAwait(false);
        if (reply.Length < 9 || !reply.AsSpan(2, 6).SequenceEqual(request.AsSpan(2, 6)))
            throw Invalid("Easy response header mismatch.");
        if (reply[8] == 0x0F && reply.Length == 14)
        {
            uint code = BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(10));
            throw new PlcProtocolException(PlcReadFailureScope.Tag, $"Easy device returned error {code}.", code.ToString(CultureInfo.InvariantCulture));
        }
        if (write)
        {
            if (reply.Length != 9 || reply[8] != 6) throw Invalid("Invalid Easy write acknowledgement.");
            return [];
        }
        if (reply.Length != 22 + dataBytes || reply[8] != 1 ||
            !reply.AsSpan(10,4).SequenceEqual(request.AsSpan(10,4)) ||
            BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(18)) != bitCount)
            throw Invalid("Invalid Easy read acknowledgement or bit count.");
        // Devices may clear the area nibble from the returned address.
        uint returnedAddress = BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(14));
        if (returnedAddress != bitAddress && returnedAddress != (bitAddress & 0xFF0FFFFFu))
            throw Invalid("Easy read acknowledgement address mismatch.");
        if (!bits) return reply[22..];
        byte[] unpacked = new byte[range.Units];
        for (int i = 0; i < unpacked.Length; i++) unpacked[i] = (byte)((reply[22 + i / 8] >> (i % 8)) & 1);
        return unpacked;
    }

    private static async ValueTask<byte[]> ReadReplyAsync(Stream stream, CancellationToken token)
    {
        byte[] frame = new byte[2];
        await stream.ReadExactlyAsync(frame, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadUInt16LittleEndian(frame);
        if (length is < 9 or > 278) throw new InvalidDataException("Invalid Easy response length.");
        Array.Resize(ref frame, length);
        await stream.ReadExactlyAsync(frame.AsMemory(2), token).ConfigureAwait(false);
        return frame;
    }

    private static PlcProtocolException Invalid(string message) => new(PlcReadFailureScope.Session, message);
}
