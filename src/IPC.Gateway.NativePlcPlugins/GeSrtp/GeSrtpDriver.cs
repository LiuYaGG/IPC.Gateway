using System.Globalization;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.GeSrtp;

public sealed class GeSrtpDriver() : NativeProtocolDriver("native.ge-srtp", "GE Fanuc / Emerson SRTP TCP", 18245)
{
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new GeSrtpClient(options);
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() =>
        Enum.GetValues<PlcDataType>().Where(type => ValidateTag(new(), Example(type), type, 1, 0).IsValid)
            .ToDictionary(type => type, Example);

    private static string Example(PlcDataType type) => type is PlcDataType.Bool or PlcDataType.BoolArray ? "%M1" : "%R1";

    public override PlcClientCapabilities GetCapabilities()
    {
        var caps = base.GetCapabilities();
        caps.PreferredReadMode = PlcPreferredReadMode.Batch;
        caps.SupportsBatchRead = true;
        caps.MaxBatchItems = 64;
        return caps;
    }

    public override PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address,
        PlcDataType dataType, int elementCount, int elementOffset)
    {
        string normalized = (address ?? "").Trim().ToUpperInvariant();
        try
        {
            var parsed = GeAddress.Parse(normalized, dataType, elementCount, elementOffset);
            return PlcTagValidationResult.Valid(normalized, parsed.Area, parsed.Index);
        }
        catch (PlcTagException error) { return PlcTagValidationResult.Invalid(normalized, error.Message); }
    }
}

internal readonly record struct GeAddress(string Area, int Index, int Units)
{
    public static byte GetSelector(string area) => area switch
    {
        "R" => 0x08, "AI" => 0x0A, "AQ" => 0x0C,
        "I" => 0x46, "Q" => 0x48, "T" => 0x4A, "M" => 0x4C,
        "SA" => 0x4E, "SB" => 0x50, "SC" => 0x52, "S" => 0x54, "G" => 0x56,
        _ => throw new PlcTagException("未知的 SRTP 存储区。")
    };
    public static GeAddress Parse(string address, PlcDataType type, int count, int offset)
    {
        string text = (address ?? "").Trim().ToUpperInvariant();
        int start = text.StartsWith('%') ? 1 : 0;
        int end = start;
        while (end < text.Length && char.IsAsciiLetterUpper(text[end])) end++;
        string area = text[start..end];
        bool discrete = GetSelector(area) >= 0x40;
        if (discrete && type is not (PlcDataType.Bool or PlcDataType.BoolArray))
            throw new PlcTagException("SRTP 离散区支持 Bool 和 BoolArray。");
        if (!discrete && type is not (PlcDataType.Int16 or PlcDataType.UInt16 or PlcDataType.Int32 or PlcDataType.UInt32 or
            PlcDataType.Int64 or PlcDataType.UInt64 or PlcDataType.Double or PlcDataType.Float or PlcDataType.Int16Array or
            PlcDataType.UInt16Array or PlcDataType.Int32Array or PlcDataType.UInt32Array or PlcDataType.Int64Array or
            PlcDataType.UInt64Array or PlcDataType.DoubleArray or PlcDataType.FloatArray))
            throw new PlcTagException("SRTP 字寄存器支持 16、32、64 位数值及对应数组。");
        if (count < 1 || offset < 0 || (!PlcDataTypeHelper.IsArray(type) && (count != 1 || offset != 0)))
            throw new PlcTagException("SRTP 标签元素数量或偏移无效。");
        if (!int.TryParse(text.AsSpan(end), NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number < 1)
            throw new PlcTagException("SRTP 寄存器编号从 1 开始。");

        int width = discrete ? 1 : PlcDataTypeHelper.GetElementSize(type) / 2;
        long index = number - 1L + (long)offset * width;
        if (index + (long)width * count > ushort.MaxValue + 1L)
            throw new PlcTagException("SRTP 寄存器范围超出 16 位地址空间。");
        return new GeAddress(area, (int)index, width * count);
    }
}
