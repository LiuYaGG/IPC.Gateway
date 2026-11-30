using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Robots;

internal abstract class RobotSnapshotSession<TSnapshot>(PlcConnectionOptions options, RobotDriver driver)
    : RobotSession(options, driver), IPlcBatchReadClient, IAsyncPlcBatchReadClient
{
    protected abstract TSnapshot Capture();
    protected abstract object Decode(TSnapshot snapshot, string address, PlcDataType type, int count, int offset);

    protected sealed override ValueTask<object> ReadValue(string address, PlcDataType type, int count, int offset, CancellationToken token) =>
        ValueTask.FromResult(Decode(Capture(), address, type, count, offset));

    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests) =>
        ReadManyAsync(requests, default).AsTask().GetAwaiter().GetResult();

    public async ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken token)
    {
        var results = new List<PlcBatchReadResult>(requests.Count);
        await Execute(ct =>
        {
            EnsureConnected();
            var snapshot = Capture();
            foreach (var r in requests)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    CheckTag(r.Address, r.DataType, r.ElementCount, r.ElementOffset);
                    var value = Decode(snapshot, r.Address, r.DataType, r.ElementCount, r.ElementOffset);
                    results.Add(PlcBatchReadResult.FromSuccess(r, new(0, r.DataType.ToString(), value)));
                }
                catch (PlcTagException ex) { results.Add(PlcBatchReadResult.FromFailure(r, ex.Message, PlcReadFailureScope.Tag)); }
            }
            return ValueTask.CompletedTask;
        }, token);
        return results;
    }
}
