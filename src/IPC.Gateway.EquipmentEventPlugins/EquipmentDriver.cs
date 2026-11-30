using System.Globalization;
using System.Text.Json;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.EquipmentEventPlugins;

public abstract class EquipmentDriver(string id, string name, int port) : IProtocolDriver, IProtocolDriverMetadata,
    IPlcClientCapabilityProvider, IPlcTagDefinitionValidator
{
    public string DriverId => id;
    public string DisplayName => name;
    public PlcProtocol Protocol => PlcProtocol.Plugin;
    public bool Supports(PlcConnectionOptions options) => options.Protocol == Protocol &&
        string.Equals(DriverId, options.DriverId, StringComparison.OrdinalIgnoreCase);
    public abstract IPlcClient CreateClient(PlcConnectionOptions options);
    public virtual PlcClientCapabilities GetCapabilities() => new()
    {
        AsyncKind = PlcClientAsyncKind.NativeIo,
        SupportsNativeAsync = true,
        SupportsAddressValidation = true,
        SupportsRead = true,
        SupportsWrite = false,
        SupportsSubscription = true,
        PreferredReadMode = PlcPreferredReadMode.Subscription
    };
    public abstract IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples();
    internal static bool Supported(PlcDataType type) => Enum.IsDefined(type) && type is not
        (PlcDataType.Coil or PlcDataType.CoilArray or PlcDataType.DiscreteInput or PlcDataType.DiscreteInputArray);
    public virtual IList<PlcConnectionParameterDefinition> GetConnectionParameters() =>
    [
        new() { Key = "host", Label = "设备或代理地址", ParameterType = "text", Required = true },
        new() { Key = "port", Label = "端口", ParameterType = "number", DefaultValue = port.ToString(CultureInfo.InvariantCulture), Min = 1, Max = 65535, Required = true },
        new() { Key = "transport", Label = "传输", ParameterType = "select", Options = ["Tcp"], DefaultValue = "Tcp", ReadOnly = true },
        new() { Key = "timeoutMilliseconds", Label = "超时", Unit = "ms", ParameterType = "number", DefaultValue = "5000", Min = 100, Max = 60000 }
    ];
    public PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address, PlcDataType dataType, int elementCount, int elementOffset)
    {
        string value = address?.Trim() ?? "";
        if (value.Length > 512 || !Supported(dataType) || elementCount is < 1 or > 65536 || elementOffset < 0 ||
            (!PlcDataTypeHelper.IsArray(dataType) && (elementOffset != 0 || (dataType != PlcDataType.String && elementCount != 1))))
            return PlcTagValidationResult.Invalid(value, "标签类型、长度或偏移无效。");
        return ValidAddress(value, dataType) ? PlcTagValidationResult.Valid(value, "", 0) : PlcTagValidationResult.Invalid(value, "地址或数据类型不适用于此协议。");
    }
    protected abstract bool ValidAddress(string value, PlcDataType type);
}

internal abstract class EquipmentClient(PlcConnectionOptions options, EquipmentDriver driver) : IPlcClient, IAsyncPlcClient, IPlcClientCapabilityProvider
{
    private readonly JsonElement settings = string.IsNullOrWhiteSpace(options.DriverOptionsJson)
        ? default : JsonSerializer.Deserialize<JsonElement>(options.DriverOptionsJson);
    protected PlcConnectionOptions Options { get; } = options;
    protected int TimeoutMs => Math.Clamp(Options.TimeoutMilliseconds, 100, 60000);
    public PlcProtocol Protocol => PlcProtocol.Plugin;
    public PlcClientCapabilities GetCapabilities() => driver.GetCapabilities();
    public abstract bool IsConnected { get; }
    public void Connect() => ConnectAsync(default).AsTask().GetAwaiter().GetResult();
    public void Disconnect() => DisconnectAsync(default).AsTask().GetAwaiter().GetResult();
    public PlcReadResult Read(string address, PlcDataType type, int count, int offset) => ReadAsync(address, type, count, offset, default).AsTask().GetAwaiter().GetResult();
    public void Write(string address, PlcDataType type, string valueText, int offset) => WriteAsync(address,type,valueText,offset,default).AsTask().GetAwaiter().GetResult();
    public virtual ValueTask WriteAsync(string address, PlcDataType type, string valueText, int offset, CancellationToken token) =>
        ValueTask.FromException(new NotSupportedException("该设备接口仅供采集。"));
    public abstract ValueTask ConnectAsync(CancellationToken token);
    public abstract ValueTask DisconnectAsync(CancellationToken token);
    public abstract ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType type, int count, int offset, CancellationToken token);
    protected void Validate(string address, PlcDataType type, int count, int offset)
    {
        var validation = driver.ValidateTag(Options, address, type, count, offset);
        if (!validation.IsValid) throw new PlcTagException("地址、类型或范围无效。");
    }
    protected string Option(string key, string fallback)
    {
        return settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty(key, out var value) ? value.ToString() : fallback;
    }
    public void Dispose() => Disconnect();
}
