using System.Globalization;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Vigor;

public sealed class VigorDriver() : NativeBlockDriver("native.vigor-vs", "Vigor VS Computer Link TCP/UDP", 1000, true, 254, true)
{
    protected override string[] AddressExamples => ["M0", "D100"];
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new VigorClient(options);
    private protected override NativeReadRange Parse(string address, PlcDataType type, int count, int offset) =>
        VigorAddress.Parse(address, type, count, offset);

    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var parameters = base.GetConnectionParameters();
        var station = parameters.Single(p => p.Key == "rack");
        station.Min = 0;
        station.DefaultValue = "0";
        return parameters;
    }
}

internal static class VigorAddress
{
    private sealed record Area(byte Code, int UnitBytes, int Limit);
    private static readonly IReadOnlyDictionary<string, Area> Areas = new Dictionary<string, Area>
    {
        ["X"] = new(0x90, 1, 256), ["Y"] = new(0x91, 1, 256), ["M"] = new(0x92, 1, 8192),
        ["S"] = new(0x93, 1, 4096), ["SM"] = new(0x94, 1, 512), ["D.bit"] = new(0x95, 1, 9000 * 16),
        ["R.bit"] = new(0x97, 1, 26000 * 16), ["TC"] = new(0x98, 1, 512), ["TS"] = new(0x99, 1, 512),
        ["CC"] = new(0x9C, 1, 256), ["CS"] = new(0x9D, 1, 256), ["D"] = new(0xA0, 2, 9000),
        ["SD"] = new(0xA1, 2, 512), ["R"] = new(0xA2, 2, 26000), ["T"] = new(0xA8, 2, 512),
        ["C"] = new(0xAC, 2, 200), ["C32"] = new(0xAD, 4, 256)
    };

    internal static NativeReadRange Parse(string address, PlcDataType type, int count, int offset)
    {
        string text = (address ?? "").Trim().ToUpperInvariant();
        int end = 0;
        while (end < text.Length && char.IsAsciiLetterUpper(text[end])) end++;
        string area = text[..end], digits = text[end..];
        if (!Areas.ContainsKey(area)) throw new PlcTagException("未知的 Vigor VS 元件区。");
        int dot = digits.IndexOf('.');
        int bit = 0;
        if (dot >= 0)
        {
            if (area is not ("R" or "D") || dot != digits.Length - 2 || !char.IsAsciiHexDigit(digits[^1]))
                throw new PlcTagException("Vigor 字内位示例：D100.B。");
            bit = int.Parse(digits.AsSpan(dot + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            area += ".bit";
            digits = digits[..dot];
        }
        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index > 99999)
            throw new PlcTagException("Vigor 元件地址无效。");
        if (area is "X" or "Y")
        {
            if (digits.Length > 3 || digits.AsSpan().ContainsAnyExceptInRange('0','7'))
                throw new PlcTagException("Vigor X/Y 使用八进制地址 0 至 377。");
            index = Convert.ToInt32(digits, 8);
        }
        if ((area is "D" or "M") && index >= 9000) { area = "S" + area; index -= 9000; }
        if (area == "C" && index >= 200) area = "C32";
        if (dot >= 0) index = index * 16 + bit;
        var spec = Areas[area];
        bool isBit = type is PlcDataType.Bool or PlcDataType.BoolArray;
        int width = PlcDataTypeHelper.GetElementSize(type);
        if (isBit != (spec.UnitBytes == 1) || width < spec.UnitBytes ||
            type is PlcDataType.Coil or PlcDataType.DiscreteInput or PlcDataType.CoilArray or PlcDataType.DiscreteInputArray or PlcDataType.String)
            throw new PlcTagException($"Vigor {area} 元件范围与数据类型不匹配。");
        return NativeBlockClient.ValidateRange(area, index, type, count, offset, width / spec.UnitBytes, spec.UnitBytes,
            isBit ? 1024 : 128 / spec.UnitBytes, spec.Limit);
    }

    internal static void Encode(NativeReadRange range, Span<byte> buffer)
    {
        buffer[0] = Areas[range.Area].Code;
        int index = range.Start;
        bool registerBit = range.Area is "D.bit" or "R.bit";
        if (range.Area is "X" or "Y")
            index = int.Parse(Convert.ToString(index, 8), CultureInfo.InvariantCulture);
        int packed = 0, shift = 0;
        if (registerBit) { packed = index & 15; index >>= 4; shift = 4; }
        while (index > 0)
        {
            packed |= (index % 10) << shift;
            index /= 10;
            shift += 4;
        }
        buffer[1] = (byte)packed;
        buffer[2] = (byte)(packed >> 8);
        buffer[3] = (byte)(packed >> 16);
    }
}
