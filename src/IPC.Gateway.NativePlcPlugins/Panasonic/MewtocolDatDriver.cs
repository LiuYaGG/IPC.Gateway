using System.Globalization;
using System.Text.Json;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Panasonic;

public sealed class MewtocolDatDriver() : NativeBlockDriver(
    "native.panasonic-mewtocol-dat", "Panasonic FP MEWTOCOL-DAT TCP/UDP", 8000, station: true, maxStation: 64, supportsUdp: true)
{
    protected override string[] AddressExamples => ["DT100", "R10F"];
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new MewtocolDatClient(options);
    private protected override NativeReadRange Parse(string address, PlcDataType type, int count, int offset) =>
        DatArea.Parse(address, type, count, offset, 1020);

    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var parameters = base.GetConnectionParameters();
        parameters.Single(p => p.Key == "rack").Label = "PLC 站号（FP7 直连为 1）";
        parameters.Add(new() { Key = "driverOptions.datMode", Label = "MEWTOCOL-DAT 通信模式", ParameterType = "select",
            DefaultValue = "FP7", Options = ["FP7", "FP2-ET-LAN"] });
        parameters.Add(new() { Key = "driverOptions.datSource", Label = "源连接号 / 本机站号", ParameterType = "number",
            DefaultValue = "2", Min = 1, Max = 64 });
        parameters.Add(new() { Key = "driverOptions.datLocalPort", Label = "本地端口（0 自动）", ParameterType = "number",
            DefaultValue = "0", Min = 0, Max = 65535 });
        return parameters;
    }
}

internal sealed record DatSettings(byte Source, byte Destination, int LocalPort, int MaxWords)
{
    internal static DatSettings Parse(PlcConnectionOptions options)
    {
        int source = 2, port = 0;
        string mode = "FP7";
        if (!string.IsNullOrWhiteSpace(options.DriverOptionsJson))
        {
            using var json = JsonDocument.Parse(options.DriverOptionsJson);
            var root = json.RootElement;
            if (root.TryGetProperty("datMode", out var m)) mode = m.GetString() ?? "";
            if (root.TryGetProperty("datSource", out var s)) source = s.GetInt32();
            if (root.TryGetProperty("datLocalPort", out var p)) port = p.GetInt32();
        }
        int destination = options.Rack == 0 ? 1 : options.Rack;
        if (port is < 0 or > 65535 || source is < 1 or > 64 || destination is < 1 or > 64 ||
            mode is not ("FP7" or "FP2-ET-LAN") || (mode == "FP7" && (destination != 1 || source > 16)) ||
            (mode == "FP2-ET-LAN" && source == destination))
            throw new ArgumentException("请核对 DAT 模式、源/目标站号和本地端口。FP7 直连目标为 1、源连接号为 1～16；FP2 兼容模式源站和目标站为不同的 1～64。");
        return new((byte)source, (byte)destination, port, mode == "FP7" ? 2038 : 1020);
    }
}

internal static class DatArea
{
    internal static byte Code(string area) => area.TrimEnd('.').ToUpperInvariant() switch
    {
        "WL" => 0, "WR" => 1, "WY" => 2, "WX" => 3, "SV" => 4, "EV" => 5,
        "LD" => 6, "SWR" => 7, "SDT" => 8, "DT" => 9, "FL" => 10,
        _ => throw new PlcTagException("未知的 MEWTOCOL-DAT 存储区。")
    };

    internal static NativeReadRange Parse(string address, PlcDataType type, int count, int offset, int maxWords)
    {
        string text = (address ?? "").Trim().ToUpperInvariant();
        int prefix = 0;
        if (text.Length != 0 && text[0] is 'X' or 'Y' or 'R' or 'L' && !text.StartsWith("LD", StringComparison.Ordinal))
            prefix = 1;
        else
            while (prefix < text.Length && char.IsAsciiLetterUpper(text[prefix])) prefix++;
        string area = text[..prefix], digits = text[prefix..];
        bool shortRelay = area is "X" or "Y" or "R" or "L";
        if (shortRelay) area = "W" + area;
        _ = Code(area);
        bool bitType = type is PlcDataType.Bool or PlcDataType.BoolArray;
        int bit = -1, dot = digits.IndexOf('.');
        if (shortRelay && dot == -1)
        {
            if (digits.Length == 0 || !char.IsAsciiHexDigit(digits[^1])) throw new PlcTagException("继电器末位使用十六进制位号，如 R10F。");
            bit = int.Parse(digits.AsSpan(digits.Length - 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            digits = digits.Length == 1 ? "0" : digits[..^1];
        }
        else if (dot >= 0)
        {
            if (!int.TryParse(digits.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out bit) || bit > 15)
                throw new PlcTagException("字内位使用十进制 0～15，例如 DT100.15。");
            digits = digits[..dot];
        }
        if (!ushort.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out ushort word))
            throw new PlcTagException("MEWTOCOL-DAT 字地址使用十进制 0～65535。");
        if (bitType != (bit >= 0)) throw new PlcTagException("Bool 点需指定位号，数值点需指定整字起始地址。");
        if (bitType) return NativeBlockClient.ValidateRange(area + ".", word * 16 + bit, type, count, offset,
            1, 1, maxWords * 16 - 15, 65536 * 16);
        int width = type switch
        {
            PlcDataType.Int16 or PlcDataType.UInt16 or PlcDataType.Int16Array or PlcDataType.UInt16Array => 1,
            PlcDataType.Int32 or PlcDataType.UInt32 or PlcDataType.Float or PlcDataType.Int32Array or PlcDataType.UInt32Array or PlcDataType.FloatArray => 2,
            PlcDataType.Int64 or PlcDataType.UInt64 or PlcDataType.Double or PlcDataType.Int64Array or PlcDataType.UInt64Array or PlcDataType.DoubleArray => 4,
            _ => throw new PlcTagException("DAT 字区支持 16/32/64 位数字及数组，触点支持 Bool 及数组。")
        };
        return NativeBlockClient.ValidateRange(area, word, type, count, offset, width, 2, maxWords - maxWords % width, 65536);
    }
}
