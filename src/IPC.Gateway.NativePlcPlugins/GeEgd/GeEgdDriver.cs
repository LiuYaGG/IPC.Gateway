using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IPC.Gateway.NativePlcPlugins.Factory;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.GeEgd;

public sealed class GeEgdDriver() : FactoryTelemetryDriver("native.ge-egd", "GE Ethernet Global Data (EGD)", 18246)
{
    public override IPlcClient CreateClient(PlcConnectionOptions options) => new GeEgdClient(this, options, EgdSettings.Parse(options));

    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() =>
        Enum.GetValues<PlcDataType>().Where(EgdField.Supports).ToDictionary(type => type,
            type => type is PlcDataType.Bool or PlcDataType.BoolArray ? "BIT:0.0" : "BYTE:0");

    public override PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address, PlcDataType type, int count, int offset)
    {
        try
        {
            EgdField.Parse(address, type, count, offset);
            return PlcTagValidationResult.Valid(address.Trim().ToUpperInvariant());
        }
        catch (PlcTagException e) { return PlcTagValidationResult.Invalid(address ?? "", e.Message); }
    }

    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters() =>
    [
        new() { Key = "host", Label = "EGD 生产者 ID（IPv4）", Required = true, Placeholder = "192.168.1.10" },
        new() { Key = "port", Label = "本机数据端口", Required = true, ParameterType = "number", Min = 1, Max = 65535, DefaultValue = "18246" },
        new() { Key = "transport", Label = "传输", ParameterType = "select", Options = ["Udp"], DefaultValue = "Udp", ReadOnly = true },
        new() { Key = "driverOptions.exchangeId", Label = "交换 ID", Required = true, DefaultValue = "1" },
        new() { Key = "driverOptions.signature", Label = "预期配置签名（可选）", Placeholder = "0x00000000" },
        new() { Key = "driverOptions.sourceIp", Label = "实际发送方 IPv4（可选）" },
        new() { Key = "driverOptions.multicastGroup", Label = "接收组播地址（单播留空）" },
        new() { Key = "driverOptions.multicastInterface", Label = "本地组播网卡 IPv4（可选）" },
        new() { Key = "timeoutMilliseconds", Label = "首帧及数据过期时间", ParameterType = "number", Min = 100, Max = 60000, DefaultValue = "3000", Unit = "ms" }
    ];
}

internal sealed record EgdSettings(IPAddress Producer, uint Exchange, uint? Signature, IPAddress? Source,
    IPAddress? Group, IPAddress? Interface)
{
    internal static bool IsMulticast(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork &&
        address.GetAddressBytes()[0] is >= 224 and <= 239;

    internal static EgdSettings Parse(PlcConnectionOptions options)
    {
        using var config = JsonDocument.Parse(string.IsNullOrWhiteSpace(options.DriverOptionsJson) ? "{}" : options.DriverOptionsJson);
        string? Option(string key) => config.RootElement.TryGetProperty(key, out var value) ? value.ToString().Trim() : null;
        static uint Number(string? input, string name)
        {
            string text = input ?? "";
            bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            return uint.TryParse(hex ? text.AsSpan(2) : text.AsSpan(), hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out uint number) ? number : throw new ArgumentException($"EGD {name} 需要 32 位无符号整数。");
        }
        static IPAddress? Address(string? text, string label)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (!IPAddress.TryParse(text, out var value) || value.AddressFamily != AddressFamily.InterNetwork || value.ToString() != text.Trim())
                throw new ArgumentException($"EGD {label} 需要点分十进制 IPv4。");
            return value;
        }
        if (options.Port is < 1 or > 65535) throw new ArgumentException("EGD 监听端口无效。");
        var producer = Address(options.Host.Trim(), "生产者 ID") ?? throw new ArgumentException("需要 EGD 生产者 ID。");
        var source = Address(Option("sourceIp"), "实际发送地址");
        var group = Address(Option("multicastGroup"), "组播地址");
        var iface = Address(Option("multicastInterface"), "组播网卡");
        if (group is not null && !IsMulticast(group) || iface is not null && group is null ||
            source is not null && IsMulticast(source) || iface is not null && IsMulticast(iface))
            throw new ArgumentException("EGD 组播组、网卡或发送地址无效。");
        string? signature = Option("signature");
        return new(producer, Number(Option("exchangeId"), "交换 ID"),
            string.IsNullOrEmpty(signature) ? null : Number(signature, "配置签名"), source, group, iface);
    }
}
