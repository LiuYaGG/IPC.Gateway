using System.Globalization;
using System.Text.Json;
using IPC.Gateway.NativePlcPlugins.Factory;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Ethercat;

public sealed class EthercatCoeDriver() : FactoryTelemetryDriver("native.ethercat-coe", "EtherCAT CoE SDO (IgH EtherLab / Linux)", 0), IPlcLocalDiagnosticResource
{
    public string GetLocalDiagnosticResourceId(PlcConnectionOptions options) =>
        CoeSettings.Parse(options.DriverOptionsJson).Master.ToString(CultureInfo.InvariantCulture);

    public override IPlcClient CreateClient(PlcConnectionOptions options) =>
        new EthercatCoeClient(this, options, CoeSettings.Parse(options.DriverOptionsJson), new IghSdoTransport());

    public override PlcClientCapabilities GetCapabilities() => new()
    {
        SupportsWrite = true,
        SupportsRead = true,
        SupportsBatchRead = true,
        MaxBatchItems = 64,
        SupportsAddressValidation = true,
        RequiresSerializedAccess = true,
        PreferredReadMode = PlcPreferredReadMode.Batch,
        AsyncKind = PlcClientAsyncKind.SyncOnly
    };

    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters() =>
    [
        new() { Key="driverOptions.masterIndex", Label="IgH 主站编号", ParameterType="number", DefaultValue="0", Min=0, Max=65535 },
        new() { Key="driverOptions.slavePosition", Label="从站物理位置（从 0 开始）", ParameterType="number", DefaultValue="0", Min=0, Max=65535 },
        new() { Key="driverOptions.vendorId", Label="预期 Vendor ID（十六进制）", Placeholder="例如 0x00000563" },
        new() { Key="driverOptions.productCode", Label="预期 Product Code（十六进制）", Placeholder="例如 0x0000000F" },
        new() { Key="driverOptions.writableEntries", Label="可写对象及类型", Placeholder="默认只读；格式为 2000:01=UInt16，多个对象用逗号分隔" }
    ];

    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => Enum.GetValues<PlcDataType>()
        .Where(SupportsType).ToDictionary(t => t, t => t switch
        {
            PlcDataType.UInt32 => "1018:01",
            PlcDataType.String => "1008:00",
            PlcDataType.UInt16 => "2104:01",
            _ => "2000:01"
        });

    internal static bool SupportsType(PlcDataType type) => Enum.IsDefined(type) && type is not
        (PlcDataType.Coil or PlcDataType.CoilArray or PlcDataType.DiscreteInput or PlcDataType.DiscreteInputArray);

    public override PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address, PlcDataType type, int count, int offset)
    {
        if (!CoeEntry.TryParse(address, out var entry))
            return PlcTagValidationResult.Invalid(address, "请输入十六进制对象索引和子索引，例如 1018:01。");
        if (!SupportsType(type) || offset < 0 || count < 1 ||
            (!PlcDataTypeHelper.IsArray(type) && (offset != 0 || (type != PlcDataType.String && count != 1))) ||
            ((long)offset + count) * (type == PlcDataType.String ? 1 : PlcDataTypeHelper.GetElementSize(type)) > IghSdoTransport.MaxEntryBytes)
            return PlcTagValidationResult.Invalid(address, "SDO 类型、元素数量或偏移超出单个对象范围。");
        return PlcTagValidationResult.Valid(entry.ToString());
    }
}

internal readonly record struct CoeEntry(ushort Index, byte Subindex)
{
    internal static bool TryParse(string? text, out CoeEntry entry)
    {
        entry = default;
        var parts = (text ?? "").Trim().Split(':');
        if (parts.Length != 2) return false;
        static string Hex(string part) => part.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? part[2..] : part;
        string index = Hex(parts[0]), sub = Hex(parts[1]);
        if (index.Length is < 1 or > 4 || sub.Length is < 1 or > 2 ||
            !ushort.TryParse(index, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var i) ||
            !byte.TryParse(sub, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var s)) return false;
        entry = new(i, s);
        return true;
    }
    public override string ToString() => $"{Index:X4}:{Subindex:X2}";
}

internal sealed record CoeSettings(ushort Master, ushort Position, uint? Vendor, uint? Product, Dictionary<CoeEntry, PlcDataType> Writable)
{
    internal static CoeSettings Parse(string? json)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        string Option(string key, string fallback) => doc.RootElement.TryGetProperty(key, out var v) ? v.ToString().Trim() : fallback;
        ushort Number(string name) => ushort.TryParse(Option(name, "0"), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? n : throw new ArgumentException($"无效的 EtherCAT {name}。");
        uint? Hex(string name)
        {
            var value = Option(name, "");
            if (value.Length == 0) return null;
            if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) value = value[2..];
            return uint.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var n) ? n : throw new ArgumentException($"无效的 EtherCAT {name}。");
        }
        Dictionary<CoeEntry, PlcDataType> entries = [];
        foreach (string setting in Option("writableEntries", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pair = setting.Split('=', StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || !CoeEntry.TryParse(pair[0], out var key) || !Enum.TryParse<PlcDataType>(pair[1], true, out var type) ||
               !EthercatCoeDriver.SupportsType(type) || !entries.TryAdd(key, type))
                throw new ArgumentException("可写对象应填写不重复的 索引:子索引=类型。");
        }
        var vendor = Hex("vendorId");
        var product = Hex("productCode");
        if (entries.Count > 0 && (!vendor.HasValue || !product.HasValue)) throw new ArgumentException("启用写入需填写从站的 Vendor ID 和 Product Code。");
        return new(Number("masterIndex"), Number("slavePosition"), vendor, product, entries);
    }
}
