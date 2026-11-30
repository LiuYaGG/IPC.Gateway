using System.Globalization;
using System.Text;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.GeEgd;

internal readonly record struct EgdField(int Start, int Bytes, int Bit, PlcDataType Type, int Count)
{
    internal static bool Supports(PlcDataType type) => Enum.IsDefined(type) && type is not
        (PlcDataType.Coil or PlcDataType.CoilArray or PlcDataType.DiscreteInput or PlcDataType.DiscreteInputArray);

    internal static EgdField Parse(string? address, PlcDataType type, int count, int elementOffset)
    {
        bool bits = type is PlcDataType.Bool or PlcDataType.BoolArray;
        bool array = PlcDataTypeHelper.IsArray(type);
        if (!Supports(type) || count < 1 || elementOffset < 0 || (!array && type != PlcDataType.String && count != 1) ||
            (!array && elementOffset != 0))
            throw new PlcTagException("EGD 数据类型、元素数或偏移无效。");
        var text = (address ?? "").Trim().AsSpan();
        string prefix = bits ? "BIT:" : "BYTE:";
        if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new PlcTagException($"EGD 地址应以 {prefix} 开头。");
        var offsetText = text[prefix.Length..];
        int bit = 0;
        if (bits)
        {
            int dot = offsetText.IndexOf('.');
            if (dot < 1 || !int.TryParse(offsetText[(dot + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out bit) || bit is < 0 or > 7)
                throw new PlcTagException("EGD 位地址格式为 BIT:字节.位，位号为 0 至 7。");
            offsetText = offsetText[..dot];
        }
        if (!int.TryParse(offsetText, NumberStyles.None, CultureInfo.InvariantCulture, out int byteOffset))
            throw new PlcTagException("EGD 数据区字节偏移无效。");
        long start;
        long bytes;
        if (bits)
        {
            long firstBit = (long)bit + elementOffset;
            start = byteOffset + firstBit / 8;
            bit = (int)(firstBit % 8);
            bytes = ((long)bit + count + 7) / 8;
        }
        else
        {
            int width = type == PlcDataType.String ? 1 : PlcDataTypeHelper.GetElementSize(type);
            start = byteOffset + (long)elementOffset * width;
            bytes = (long)count * width;
        }
        if (start + bytes > EgdFrame.MaxPayload)
            throw new PlcTagException("EGD 地址超出最大 1400 字节数据区。");
        return new((int)start, (int)bytes, bit, type, count);
    }

    internal PlcReadResult Read(EgdFrame frame)
    {
        if (Start + Bytes > frame.Payload.Length)
            throw new PlcTagException($"EGD 字段需要 {Start + Bytes} 字节，当前交换区只有 {frame.Payload.Length} 字节。");
        var span = frame.Payload.AsSpan(Start, Bytes);
        object value;
        if (Type == PlcDataType.Bool) value = (span[0] & (1 << Bit)) != 0;
        else if (Type == PlcDataType.BoolArray)
        {
            var values = new bool[Count];
            for (int i = 0; i < Count; i++) values[i] = (span[(Bit + i) / 8] & (1 << ((Bit + i) % 8))) != 0;
            value = values;
        }
        else if (Type == PlcDataType.String)
        {
            int end = span.IndexOf((byte)0);
            if (end >= 0) span = span[..end];
            if (span.ContainsAnyInRange((byte)128, byte.MaxValue)) throw new PlcTagException("EGD 字符串含非 ASCII 字节，请按 ByteArray 读取。");
            value = Encoding.ASCII.GetString(span);
        }
        else value = LittleEndianPlcValue.Decode(Type, Count, span).Value;
        return new PlcReadResult(0, Type.ToString(), value) { SourceTimestampUtc = frame.SourceUtc ?? frame.ReceivedUtc };
    }
}
