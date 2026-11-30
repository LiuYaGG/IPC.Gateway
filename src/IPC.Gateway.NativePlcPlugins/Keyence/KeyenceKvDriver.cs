using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Keyence;

public sealed class KeyenceKvDriver() : NativeProtocolDriver("native.keyence-kv", "Keyence KV Host Link TCP/UDP", 8501, supportsUdp: true)
{
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new KeyenceKvClient(options);

    public override PlcClientCapabilities GetCapabilities()
    {
        var capabilities = base.GetCapabilities();
        capabilities.SupportsBatchRead = true;
        capabilities.PreferredReadMode = PlcPreferredReadMode.Batch;
        capabilities.MaxBatchItems = 128;
        return capabilities;
    }

    public override PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address,
        PlcDataType dataType, int elementCount, int elementOffset)
    {
        string normalized = (address ?? string.Empty).Trim().ToUpperInvariant();
        try
        {
            var spec = KeyenceAddress.Parse(normalized, dataType, elementCount, elementOffset);
            return PlcTagValidationResult.Valid(normalized, spec.Area, spec.Position);
        }
        catch (ArgumentException e) { return PlcTagValidationResult.Invalid(normalized, e.Message); }
    }
}
