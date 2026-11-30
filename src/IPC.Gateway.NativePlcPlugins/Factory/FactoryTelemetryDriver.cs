using IPC.Plc.Communication.Core;
using System.Globalization;

namespace IPC.Gateway.NativePlcPlugins.Factory;

public abstract class FactoryTelemetryDriver(string id, string name, int port)
    : IProtocolDriver, IProtocolDriverMetadata, IPlcTagDefinitionValidator, IPlcClientCapabilityProvider
{
    public string DriverId => id;
    public string DisplayName => name;
    public PlcProtocol Protocol => PlcProtocol.Plugin;
    public bool Supports(PlcConnectionOptions options) => options.Protocol == Protocol &&
        string.Equals(id, options.DriverId, StringComparison.OrdinalIgnoreCase);
    public abstract IPlcClient CreateClient(PlcConnectionOptions options);
    public abstract IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples();
    public abstract PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address, PlcDataType dataType, int elementCount, int elementOffset);
    public virtual PlcClientCapabilities GetCapabilities() => new()
    {
        SupportsWrite = false, SupportsBatchRead = true, MaxBatchItems = 512, PreferredReadMode = PlcPreferredReadMode.Batch,
        AsyncKind = PlcClientAsyncKind.NativeIo, SupportsNativeAsync = true, SupportsAddressValidation = true
    };
    public virtual IList<PlcConnectionParameterDefinition> GetConnectionParameters() =>
    [
        new() { Key = "host", Label = "主机 / 地址", Required = true },
        new() { Key = "port", Label = "端口", ParameterType = "number", Min = 1, Max = 65535, Required = true, DefaultValue = port.ToString(CultureInfo.InvariantCulture) },
        new() { Key = "transport", Label = "传输", ParameterType = "select", Options = ["Tcp"], DefaultValue = "Tcp", ReadOnly = true },
        new() { Key = "timeoutMilliseconds", Label = "超时", ParameterType = "number", Min = 100, Max = 60000, DefaultValue = "3000", Unit = "ms" }
    ];
}

internal abstract class FactoryTelemetryClient(FactoryTelemetryDriver driver, PlcConnectionOptions options)
    : IPlcClient, IAsyncPlcClient, IAsyncPlcBatchReadClient, IPlcClientCapabilityProvider
{
    protected PlcConnectionOptions Options { get; } = options;
    protected int TimeoutMs { get; } = Math.Clamp(options.TimeoutMilliseconds, 100, 60000);
    public PlcProtocol Protocol => PlcProtocol.Plugin;
    public PlcClientCapabilities GetCapabilities() => driver.GetCapabilities();
    public abstract bool IsConnected { get; }
    public abstract ValueTask ConnectAsync(CancellationToken token);
    public abstract ValueTask DisconnectAsync(CancellationToken token);
    public abstract ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken token);
    public async ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType type, int count, int offset, CancellationToken token)
    {
        var results = await ReadManyAsync([new(address, type, count, offset)], token).ConfigureAwait(false);
        var item = results[0];
        return item.Result ?? throw new PlcProtocolException(item.FailureScope, item.ErrorMessage);
    }
    public ValueTask WriteAsync(string address, PlcDataType type, string value, int offset, CancellationToken token) =>
        ValueTask.FromException(new PlcTagException($"{driver.DisplayName} 仅支持采集。"));
    public void Write(string address, PlcDataType type, string value, int offset) => throw new PlcTagException($"{driver.DisplayName} 仅支持采集。");
    public void Connect() => ConnectAsync(default).AsTask().GetAwaiter().GetResult();
    public void Disconnect() => DisconnectAsync(default).AsTask().GetAwaiter().GetResult();
    public PlcReadResult Read(string address, PlcDataType type, int count, int offset) =>
        ReadAsync(address, type, count, offset, default).AsTask().GetAwaiter().GetResult();
    public virtual void Dispose() => Disconnect();
}
