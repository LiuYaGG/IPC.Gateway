using System.Globalization;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Delta;

// Delta EtherNet/IP Operation Manual, chapter 8.12. Each device class and
// instance has its own atomic type; a bit write must address the bit instance.
public sealed class DeltaRegisterDriver() : NativeProtocolDriver("native.delta-cip-registers", "Delta AH/AS EtherNet/IP Register Objects", 44818)
{
    internal readonly record struct Point(ushort Class, byte Instance, ushort Attribute, int WireWidth, bool ReadOnly);
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new DeltaRegisterClient(options);
    public override PlcClientCapabilities GetCapabilities()
    {
        var capabilities = base.GetCapabilities();
        capabilities.SupportsBatchRead = true;
        capabilities.MaxBatchItems = 24;
        capabilities.PreferredReadMode = PlcPreferredReadMode.Batch;
        return capabilities;
    }
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => new Dictionary<PlcDataType, string>
    {
        [PlcDataType.Bool]="M0", [PlcDataType.BoolArray]="M0", [PlcDataType.UInt16]="D0", [PlcDataType.Int16]="D0",
        [PlcDataType.UInt16Array]="D0", [PlcDataType.Int16Array]="D0", [PlcDataType.Int32]="HC0", [PlcDataType.Int32Array]="HC0"
    };
    public override PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address, PlcDataType type, int count, int offset)
    {
        try
        {
            var point = Parse(address, type, count, offset);
            return PlcTagValidationResult.Valid(address.Trim().ToUpperInvariant(), $"{point.Class}/{point.Instance}", point.Attribute);
        }
        catch (PlcTagException e) { return PlcTagValidationResult.Invalid(address, e.Message); }
    }
    internal static Point Parse(string address, PlcDataType type, int count, int offset)
    {
        string text = (address ?? "").Trim().ToUpperInvariant();
        int pos = 0;
        while (pos < text.Length && char.IsAsciiLetter(text[pos])) ++pos;
        string area = text[..pos];
        ushort cls = area switch
        {
            "X" => 0x350, "Y" => 0x351, "D" => 0x352, "M" => 0x353, "S" => 0x354, "T" => 0x355,
            "C" => 0x356, "HC" => 0x357, "SM" => 0x358, "SR" => 0x359,
            _ => throw new PlcTagException("未知的台达寄存器区域。")
        };
        string[] parts = text[pos..].Split('.');
        if (parts.Length > 2 || !ushort.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out ushort index))
            throw new PlcTagException("台达元件地址应使用十进制，例如 D100、X0.3、M20。");
        bool bit = type is PlcDataType.Bool or PlcDataType.BoolArray;
        long attr = index;
        if (parts.Length == 2)
        {
            if (!bit || area is not ("X" or "Y" or "D") || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int b) || b is < 0 or > 15)
                throw new PlcTagException("位后缀适用于 X、Y、D，范围为 .0～.15。");
            attr = (long)index * 16 + b;
        }
        else if (bit && area is "X" or "Y" or "D") throw new PlcTagException("X、Y、D 的 Bool 点须指定 .0～.15 位号。");
        if (bit && area == "SR" || !bit && area is "M" or "SM" or "S")
            throw new PlcTagException("此元件区不支持所选宽度。");
        int width = bit ? (area == "D" ? 2 : 1) : area == "HC" ? 4 : 2;
        if (!bit && (width == 4 ? type is not (PlcDataType.Int32 or PlcDataType.Int32Array)
            : type is not (PlcDataType.Int16 or PlcDataType.UInt16 or PlcDataType.Int16Array or PlcDataType.UInt16Array)))
            throw new PlcTagException("普通字对象使用 Int16/UInt16，高速计数器使用 Int32。");
        if (count is < 1 or > 256 || offset < 0 || !PlcDataTypeHelper.IsArray(type) && count != 1 || attr + offset + count > 65536)
            throw new PlcTagException("台达元件数量或偏移超出范围。");
        return new(cls, (byte)(bit || area == "SR" ? 1 : 2), (ushort)(attr + offset), width, area is "X" or "SM" or "SR");
    }
}
