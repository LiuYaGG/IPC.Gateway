using IPC.Plc.Communication.Core;

namespace IPC.Gateway.EquipmentEventPlugins;

internal abstract class EventClient(PlcConnectionOptions options, EquipmentDriver driver)
    : EquipmentClient(options, driver), IAsyncPlcSubscriptionClient
{
    private readonly object sync = new();
    private readonly Dictionary<string, EventSample> recent = new(StringComparer.Ordinal);
    private readonly HashSet<Monitor> monitors = [];

    internal static (string Name, string Pointer) Split(string address)
    {
        int hash = address.IndexOf('#');
        return hash < 0 ? (address.Trim(), "") : (address[..hash].Trim(), address[(hash + 1)..]);
    }
    protected async ValueTask PostAsync(string key, EventSample sample)
    {
        Monitor[] targets;
        lock (sync)
        {
            if (recent.Count >= 64 && !recent.ContainsKey(key)) recent.Remove(recent.Keys.First());
            recent[key] = sample;
            targets = monitors.ToArray();
        }
        foreach (var monitor in targets)
        {
            foreach (var request in monitor.Matches(key))
            {
                var (_, pointer) = Split(request.Address);
                PlcSubscriptionUpdate update;
                try { update = PlcSubscriptionUpdate.FromSuccess(request, sample.Read(pointer, request.DataType, request.ElementCount, request.ElementOffset)); }
                catch (PlcTagException ex) { update = PlcSubscriptionUpdate.FromFailure(request, ex.Message, PlcReadFailureScope.Tag); }
                await monitor.DeliverAsync(update);
            }
        }
    }
    protected PlcReadResult ReadEvent(string address, PlcDataType type, int count, int offset)
    {
        if (!IsConnected) throw new IOException("设备未连接。");
        (var name, var pointer) = Split(address);
        EventSample? sample;
        lock (sync) recent.TryGetValue(name, out sample);
        if (sample == null) throw new PlcTagException("本次连接尚未收到对应事件。");
        return sample.Read(pointer, type, count, offset);
    }
    protected void ClearEvents() { lock (sync) recent.Clear(); }
    protected void StopMonitors()
    {
        Monitor[] targets;
        lock (sync) { recent.Clear(); targets = monitors.ToArray(); }
        foreach (var monitor in targets) monitor.Dispose();
    }
    public ValueTask<IPlcSubscription> SubscribeAsync(IList<PlcSubscriptionRequest> requests, PlcSubscriptionOptions config,
        Func<PlcSubscriptionUpdate, ValueTask> update, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsConnected) throw new IOException("设备未连接。");
        var monitor = new Monitor(this, requests, config, update);
        lock (sync) monitors.Add(monitor);
        monitor.Start();
        return ValueTask.FromResult<IPlcSubscription>(monitor);
    }
    protected virtual bool IsPolled(string address) => false;
    protected virtual bool PollsVariables => false;
    protected virtual ValueTask<IList<PlcBatchReadResult>> PollAsync(IList<PlcBatchReadRequest> requests, CancellationToken token)
        => throw new NotSupportedException();
    private sealed class Monitor(EventClient owner, IList<PlcSubscriptionRequest> requests, PlcSubscriptionOptions config,
        Func<PlcSubscriptionUpdate, ValueTask> update) : IPlcSubscription
    {
        private volatile PlcSubscriptionRequest[] items = requests.ToArray();
        private volatile ILookup<string, PlcSubscriptionRequest> byEvent = requests.ToLookup(x => Split(x.Address).Name, StringComparer.Ordinal);
        private volatile int interval = Math.Max(50, config.SamplingIntervalMs);
        private readonly CancellationTokenSource stop = new();
        private Task? pollTask;
        public IEnumerable<PlcSubscriptionRequest> Matches(string key) => byEvent[key];
        public bool IsActive => !stop.IsCancellationRequested && owner.IsConnected && pollTask?.IsFaulted != true;
        public IReadOnlyCollection<string> MonitoredKeys => items.Select(x => x.Key).ToArray();
        public ValueTask DeliverAsync(PlcSubscriptionUpdate value) => stop.IsCancellationRequested ? ValueTask.CompletedTask : update(value);
        public void Start()
        {
            if (owner.PollsVariables) pollTask = Task.Run(() => RunAsync(stop.Token));
        }
        private async Task RunAsync(CancellationToken token)
        {
            var due = new Dictionary<PlcSubscriptionRequest, long>();
            PlcSubscriptionRequest[]? previous = null;
            while (!token.IsCancellationRequested)
            {
                var snapshot = items;
                if (previous != snapshot) { due.Clear(); previous = snapshot; }
                var now = Environment.TickCount64;
                var polled = snapshot.Where(x => owner.IsPolled(x.Address) && (!due.TryGetValue(x, out long next) || next <= now)).ToList();
                foreach (var group in polled.Chunk(100))
                {
                    var batch = group.Select(x => x.ToBatchReadRequest()).ToList();
                    IList<PlcBatchReadResult> results;
                    try { results = await owner.PollAsync(batch, token); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        results = batch.Select(x => PlcBatchReadResult.FromFailure(x, ex.Message, PlcFailureClassifier.Classify(ex, PlcReadFailureScope.Session))).ToArray();
                    }
                    for (int i = 0; i < group.Length; i++)
                    {
                        var result = results[i];
                        await DeliverAsync(result.Success ? PlcSubscriptionUpdate.FromSuccess(group[i], result.Result!) :
                            PlcSubscriptionUpdate.FromFailure(group[i], result.ErrorMessage, result.FailureScope));
                        due[group[i]] = now + Math.Max(50, group[i].SamplingIntervalMs > 0 ? group[i].SamplingIntervalMs : interval);
                    }
                }
                await Task.Delay(due.Count == 0 ? 250 : (int)Math.Clamp(due.Values.Min() - Environment.TickCount64, 10, 250), token);
            }
        }
        public ValueTask UpdateAsync(IList<PlcSubscriptionRequest> values, PlcSubscriptionOptions options, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var snapshot = values.ToArray();
            interval = Math.Max(50, options.SamplingIntervalMs);
            byEvent = snapshot.ToLookup(x => Split(x.Address).Name, StringComparer.Ordinal);
            items = snapshot;
            return ValueTask.CompletedTask;
        }
        public void Dispose()
        {
            lock (owner.sync)
            {
                if (!owner.monitors.Remove(this)) return;
            }
            stop.Cancel();
            if (pollTask == null) stop.Dispose();
            else _ = pollTask.ContinueWith(task => { _ = task.Exception; stop.Dispose(); }, TaskScheduler.Default);
        }
    }
}
