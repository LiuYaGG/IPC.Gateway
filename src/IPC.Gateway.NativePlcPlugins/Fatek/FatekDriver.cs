using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Fatek;

public sealed class FatekDriver() : NativeProtocolDriver("native.fatek-facon", "FATEK FACON TCP/UDP", 500, true, 254, supportsUdp: true)
{
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new FatekClient(options);

    public override PlcClientCapabilities GetCapabilities()
    {
        var capabilities = base.GetCapabilities();
        capabilities.PreferredReadMode = PlcPreferredReadMode.Batch;
        capabilities.SupportsBatchRead = true;
        capabilities.MaxBatchItems = 64;
        return capabilities;
    }

    public override PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address, PlcDataType dataType, int elementCount, int elementOffset)
    {
        try
        {
            var point = FatekAddress.Parse(address, dataType, elementCount, elementOffset);
            return PlcTagValidationResult.Valid(point.At(0), point.Area, point.Base + elementOffset * point.Words);
        }
        catch (FormatException error)
        {
            return PlcTagValidationResult.Invalid(address, error.Message);
        }
    }
}
