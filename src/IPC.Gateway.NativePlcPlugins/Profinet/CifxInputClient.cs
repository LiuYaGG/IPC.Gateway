using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Profinet;

internal sealed class CifxInputClient(PlcConnectionOptions options, CifxInputDriver driver) : IPlcClient, IPlcBatchReadClient, IPlcClientCapabilityProvider
{
    private readonly object gate = new();
    private CifxChannel? channel;
    private CifxSettings? settings;
    private bool disposed;
    public bool IsConnected { get { lock (gate) return channel != null; } }
    public PlcProtocol Protocol => PlcProtocol.Plugin;
    public PlcClientCapabilities GetCapabilities() => driver.GetCapabilities();
    public void Connect()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (channel != null) return;
            settings = CifxSettings.Parse(options);
            channel = new CifxChannel(settings);
        }
    }
    public PlcReadResult Read(string address, PlcDataType type, int count, int offset)
    {
        var r = ReadMany([new(address, type, count, offset)])[0];
        return r.Result ?? throw new PlcProtocolException(r.FailureScope, r.ErrorMessage);
    }
    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests)
    {
        lock (gate)
        {
            if (channel == null || settings == null) throw new IOException("cifX 通道未连接。");
            var results = new PlcBatchReadResult[requests.Count];
            var fields = new List<(int Index, InputField Field)>();
            for (int i = 0; i < requests.Count; i++)
            {
                var r = requests[i];
                try { fields.Add((i, InputField.Parse(settings, r.Address, r.DataType, r.ElementCount, r.ElementOffset))); }
                catch (PlcTagException e) { results[i] = PlcBatchReadResult.FromFailure(r, e.Message, PlcReadFailureScope.Tag); }
            }
            if (fields.Count != 0)
            {
                byte[] image;
                try { image = channel.Read(); }
                catch (IOException e)
                {
                    Disconnect();
                    foreach (var (i, _) in fields) results[i] = PlcBatchReadResult.FromFailure(requests[i], e.Message, PlcReadFailureScope.Device);
                    return results;
                }
                foreach (var (i, field) in fields)
                {
                    try { results[i] = PlcBatchReadResult.FromSuccess(requests[i], field.Decode(image, settings.BigEndian)); }
                    catch (PlcTagException e) { results[i] = PlcBatchReadResult.FromFailure(requests[i], e.Message, PlcReadFailureScope.Tag); }
                }
            }
            return results;
        }
    }
    public void Write(string address, PlcDataType type, string text, int offset) => throw new PlcTagException("cifX 输入过程映像仅支持读取。");
    public void Disconnect() { lock (gate) { channel?.Dispose(); channel = null; } }
    public void Dispose() { lock (gate) { disposed = true; Disconnect(); } }
}
