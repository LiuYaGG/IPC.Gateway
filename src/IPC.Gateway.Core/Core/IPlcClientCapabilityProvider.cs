namespace IPC.Plc.Communication.Core
{
    public interface IPlcClientCapabilityProvider
    {
        PlcClientCapabilities GetCapabilities();
        // Opt in only when the frames recorded by this client contain no authentication material.
        bool AllowsDiagnosticFrameCapture => false;
    }
}
