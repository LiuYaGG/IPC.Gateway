namespace IPC.Plc.Communication.Core;

/// <summary>Identifies the local hardware shared by temporary diagnostic sessions of this driver.</summary>
public interface IPlcLocalDiagnosticResource
{
    /// <summary>Returns a stable, non-secret identifier without opening the hardware.</summary>
    string GetLocalDiagnosticResourceId(PlcConnectionOptions options);
}
