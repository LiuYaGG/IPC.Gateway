using System.Globalization;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Keyence;

internal sealed record KeyenceAddress(string Area, int Position, string Format, int Width, int EndPosition)
{
    public int MaxElementsPerCommand => 256 / Width;
    public string WireAddress(int position)
    {
        // R100 follows R15. Relay addresses are channel + two decimal bit digits.
        int number = Format.Length == 0 ? position / 16 * 100 + position % 16 : position;
        return Area + number.ToString(CultureInfo.InvariantCulture) + Format;
    }

    public static KeyenceAddress Parse(string address, PlcDataType type, int count, int offset)
    {
        string text = (address ?? string.Empty).Trim().ToUpperInvariant();
        int index = 0;
        while (index < text.Length && char.IsAsciiLetterUpper(text[index])) index++;
        string area = text[..index];
        int max = area switch
        {
            "R" => 1999 * 16 + 15,
            "MR" => 3999 * 16 + 15,
            "LR" => 999 * 16 + 15,
            "DM" or "EM" => 65534,
            "FM" => 32767,
            _ => throw new ArgumentException("KV 地址支持 R、MR、LR、DM、EM 和 FM，例如 MR100 或 DM200。")
        };
        if (!int.TryParse(text.AsSpan(index), NumberStyles.None, CultureInfo.InvariantCulture, out int number))
            throw new ArgumentException("KV 地址需要十进制编号，数据格式由所选数据类型决定。");
        string format = type switch
        {
            PlcDataType.Bool or PlcDataType.BoolArray => "",
            PlcDataType.Int16 or PlcDataType.Int16Array => ".S",
            PlcDataType.UInt16 or PlcDataType.UInt16Array => ".U",
            PlcDataType.Int32 or PlcDataType.Int32Array => ".L",
            PlcDataType.UInt32 or PlcDataType.UInt32Array or PlcDataType.Float or PlcDataType.FloatArray => ".D",
            _ => throw new ArgumentException("KV 支持 Bool、Int16、UInt16、Int32、UInt32、Float 及相应数组。")
        };
        bool relay = area is "R" or "MR" or "LR";
        if (relay != (format.Length == 0))
            throw new ArgumentException("KV 的 R/MR/LR 区使用布尔类型，DM/EM/FM 区使用数值类型。");
        if (relay && number % 100 > 15) throw new ArgumentException("KV 继电器地址的末两位应为 00～15。");
        if (count < 1 || offset < 0 || (!PlcDataTypeHelper.IsArray(type) && (count != 1 || offset != 0)))
            throw new ArgumentException("KV 标量使用一个元素且偏移为零；数组要求正数长度和非负偏移。");

        int width = format is ".D" or ".L" ? 2 : 1;
        long origin = relay ? number / 100 * 16 + number % 100 : number;
        long start = origin + (long)offset * width;
        long end = start + (long)count * width;
        if (end > max + 1) throw new ArgumentException("KV 地址、偏移或读取范围超过该设备区间。");
        return new KeyenceAddress(area, (int)start, format, width, (int)end);
    }
}
