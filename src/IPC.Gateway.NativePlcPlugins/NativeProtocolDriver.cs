using IPC.Plc.Communication.Core;
using System.Globalization;

namespace IPC.Gateway.NativePlcPlugins;

public abstract class NativeProtocolDriver(string driverId, string displayName, int defaultPort, bool hasStation = false,
    int maxStation = 99, string stationLabel = "站号", bool supportsUdp = false) : IProtocolDriver, IProtocolDriverMetadata, IPlcTagDefinitionValidator, IPlcClientCapabilityProvider
{
    public string DriverId => driverId;
    public string DisplayName => displayName;
    public PlcProtocol Protocol => PlcProtocol.Plugin;
    public bool Supports(PlcConnectionOptions options) => options.Protocol == Protocol &&
        string.Equals(options.DriverId, DriverId, StringComparison.OrdinalIgnoreCase);
    public IPlcClient CreateClient(PlcConnectionOptions options)
    {
        var client = CreateTcpClient(options);
        client.DriverCapabilities = GetCapabilities();
        return client;
    }
    protected abstract NativeTcpClient CreateTcpClient(PlcConnectionOptions options);
    public abstract PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address,
        PlcDataType dataType, int elementCount, int elementOffset);

    public virtual IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples()
    {
        // Use the same validators as point creation; an accepted address is also a usable type hint.
        string[] addresses = DriverId switch
        {
            "native.keyence-kv" => ["DM100", "MR100"],
            "native.panasonic-mewtocol" => ["DT100", "R10F"],
            "native.fatek-facon" => ["R100", "M100"],
            "native.yokogawa-fam3" => ["D100", "I1"],
            "native.cimon-hmi" => ["D100", "M0F"],
            "native.toyopuc-computerlink" => ["P1-D0100", "P2-M0010"],
            "native.ge-srtp" => ["%R1"],
            "native.yaskawa-memobus" => ["HR0", "COIL0"],
            "native.fuji-sph" => ["M1.1000"],
            _ => []
        };
        var options = new PlcConnectionOptions { Protocol = Protocol, DriverId = DriverId };
        var examples = new Dictionary<PlcDataType, string>();
        foreach (var type in Enum.GetValues<PlcDataType>())
        {
            string? address = Array.Find(addresses, sample => ValidateTag(options, sample, type, 1, 0).IsValid);
            if (address != null) examples.Add(type, address);
        }
        return examples;
    }

    public virtual PlcClientCapabilities GetCapabilities() => new()
    {
        SupportsRead = true, SupportsWrite = true, SupportsAddressValidation = true,
        AsyncKind = PlcClientAsyncKind.NativeIo, SupportsNativeAsync = true, PreferredReadMode = PlcPreferredReadMode.Single,
        RequiresSerializedAccess = true, SupportsConcurrentRequests = false
    };

    public virtual IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        List<PlcConnectionParameterDefinition> parameters =
        [
            new() { Key = "host", Label = "主机 / 地址", ParameterType = "text", Required = true, Placeholder = "192.168.1.10" },
            Number("port", "端口", defaultPort, 1, 65535),
            new() { Key = "transport", Label = "传输", ParameterType = "select", Options = supportsUdp ? ["Tcp", "Udp"] : ["Tcp"], DefaultValue = "Tcp", ReadOnly = !supportsUdp },
            Number("timeoutMilliseconds", "超时", 3000, 100, 60000)
        ];
        parameters[^1].Unit = "ms";
        if (hasStation) parameters.Add(Number("rack", stationLabel, 1, 1, maxStation));
        return parameters;
    }

    private static PlcConnectionParameterDefinition Number(string key, string label, int value, int min, int max) =>
        new() { Key = key, Label = label, DefaultValue = value.ToString(CultureInfo.InvariantCulture), Min = min,
            Max = max, Required = true, ParameterType = "number" };
}
