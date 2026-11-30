using System.Globalization;
using System.Xml.Linq;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Factory;

internal sealed class MtConnectSampleClient(MtConnectDriver driver, PlcConnectionOptions options)
    : MtConnectClient(driver, options), IAsyncPlcSubscriptionClient
{
    private readonly HashSet<StreamSubscription> subscriptions = [];
    public async ValueTask<IPlcSubscription> SubscribeAsync(IList<PlcSubscriptionRequest> requests, PlcSubscriptionOptions config,
        Func<PlcSubscriptionUpdate, ValueTask> update, CancellationToken token)
    {
        if (!IsConnected) throw new IOException("MTConnect Agent 未连接。");
        var initial = await Fetch("current", "MTConnectStreams", token);
        var subscription = new StreamSubscription(this, requests, config, update);
        lock (subscriptions) subscriptions.Add(subscription);
        try { await subscription.StartAsync(initial, token); return subscription; }
        catch { subscription.Dispose(); throw; }
    }
    private void Stop()
    {
        StreamSubscription[] copy;
        lock (subscriptions) copy = subscriptions.ToArray();
        foreach (var subscription in copy) subscription.Dispose();
    }
    public override ValueTask DisconnectAsync(CancellationToken token) { Stop(); return base.DisconnectAsync(token); }
    public override void Dispose() { Stop(); base.Dispose(); }

    private readonly record struct Header(ulong Instance, ulong First, ulong Last, ulong Next)
    {
        internal static Header Read(XElement root)
        {
            var header = root.Elements().FirstOrDefault(x => x.Name.LocalName == "Header") ?? throw new InvalidDataException("缺少 MTConnect Header。");
            ulong ReadNumber(string name) => ulong.TryParse((string?)header.Attribute(name), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n :
                throw new InvalidDataException("缺少或无效的 MTConnect " + name);
            var result = new Header(ReadNumber("instanceId"), ReadNumber("firstSequence"), ReadNumber("lastSequence"), ReadNumber("nextSequence"));
            if (result.First == 0 || result.Next < result.First || result.Next - 1 > result.Last) throw new InvalidDataException("MTConnect 缓冲区范围无效。");
            return result;
        }
    }
    private sealed class StreamSubscription(MtConnectSampleClient owner, IList<PlcSubscriptionRequest> requests, PlcSubscriptionOptions config,
        Func<PlcSubscriptionUpdate, ValueTask> update) : IPlcSubscription
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly SemaphoreSlim pass = new(1);
        private volatile PlcSubscriptionRequest[] items = requests.ToArray();
        private ILookup<string, PlcSubscriptionRequest> index = Index(requests);
        private readonly Dictionary<string, ulong> firstForNew = new(StringComparer.Ordinal);
        private int interval = Math.Clamp(config.PublishingIntervalMs, 50, 5000);
        private ulong instance, next;
        private Task? worker;
        public bool IsActive => !lifetime.IsCancellationRequested && owner.IsConnected && worker is { IsCompleted: false };
        public IReadOnlyCollection<string> MonitoredKeys => items.Select(x => x.Key).ToArray();
        private static ILookup<string, PlcSubscriptionRequest> Index(IEnumerable<PlcSubscriptionRequest> values) =>
            values.ToLookup(x => x.Address.Split('@')[0].Trim(), StringComparer.Ordinal);
        internal async Task StartAsync(XElement current, CancellationToken token)
        {
            var header = Header.Read(current); instance = header.Instance; next = header.Next;
            await Seed(current, items, token);
            worker = RunAsync(lifetime.Token);
        }
        private async Task Seed(XElement current, IEnumerable<PlcSubscriptionRequest> values, CancellationToken token)
        {
            var byId = Observations(current).ToLookup(x => (string)x.Attribute("dataItemId")!, StringComparer.Ordinal);
            foreach (var request in values)
            {
                token.ThrowIfCancellationRequested();
                await Deliver(request, byId[request.Address.Split('@')[0].Trim()].ToArray());
            }
        }
        private ValueTask Deliver(PlcSubscriptionRequest request, XElement[] observations)
        {
            var result = owner.Decode(request.ToBatchReadRequest(), observations);
            return update(result.Success ? PlcSubscriptionUpdate.FromSuccess(request, result.Result!) :
                PlcSubscriptionUpdate.FromFailure(request, result.ErrorMessage, result.FailureScope));
        }
        private async Task RunAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await pass.WaitAsync(token);
                    bool more;
                    try { more = await ReadPage(token); } finally { pass.Release(); }
                    await Task.Delay(more ? 10 : interval, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                foreach (var item in items) await update(PlcSubscriptionUpdate.FromFailure(item, error.Message, PlcReadFailureScope.Session));
            }
        }
        private async Task<bool> ReadPage(CancellationToken token)
        {
            XElement root;
            try { root = await owner.Fetch(FormattableString.Invariant($"sample?from={next}&count=512"), "MTConnectStreams", token); }
            catch (CursorOutOfRange)
            {
                var fresh = Header.Read(await owner.Fetch("current", "MTConnectStreams", token));
                // Some Agents return OUT_OF_RANGE at the live edge, others return an empty sample.
                if (fresh.Instance == instance && next >= fresh.First && next == fresh.Next) return false;
                // The live edge may advance between the sample error and current. Retry at the normal rate.
                if (fresh.Instance == instance && next >= fresh.First && next < fresh.Next) return false;
                await Reset(fresh);
                return true;
            }
            var header = Header.Read(root);
            if (header.Instance != instance || next < header.First || next > header.Next) { await Reset(header); return true; }
            // Agent groups observations under Components and DataItems. Restore global acquisition order.
            var ordered = Observations(root).Select(x => (Node: x, Sequence: (ulong?)x.Attribute("sequence") ??
                throw new InvalidDataException("MTConnect sample 缺少序号。"))).OrderBy(x => x.Sequence);
            ulong previous = 0;
            foreach (var observation in ordered)
            {
                token.ThrowIfCancellationRequested();
                if (observation.Sequence < next || observation.Sequence >= header.Next || observation.Sequence == previous)
                    throw new InvalidDataException("MTConnect sample 序号越界或重复。");
                previous = observation.Sequence;
                foreach (var item in index[(string)observation.Node.Attribute("dataItemId")!])
                {
                    if (firstForNew.TryGetValue(item.Key, out var floor) && observation.Sequence < floor) continue;
                    firstForNew.Remove(item.Key);
                    await Deliver(item, [observation.Node]);
                }
            }
            bool more = header.Next > next && header.Next <= header.Last;
            next = header.Next;
            return more;
        }
        private async Task Reset(Header fresh)
        {
            string error = fresh.Instance != instance ? "MTConnect Agent 实例已更换，正在从新实例最早保留的观测恢复。" :
                $"MTConnect 观测序列不连续，所需序号 {next}，最早可用 {fresh.First}。";
            foreach (var item in items) await update(PlcSubscriptionUpdate.FromFailure(item, error, PlcReadFailureScope.Tag));
            instance = fresh.Instance; next = fresh.First; firstForNew.Clear();
        }
        public async ValueTask UpdateAsync(IList<PlcSubscriptionRequest> values, PlcSubscriptionOptions config, CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            await pass.WaitAsync(linked.Token);
            try
            {
                var old = items.ToDictionary(x => x.Key, StringComparer.Ordinal);
                var added = values.Where(x => !old.TryGetValue(x.Key, out var prev) || x.Address != prev.Address || x.DataType != prev.DataType ||
                    x.ElementCount != prev.ElementCount || x.ElementOffset != prev.ElementOffset).ToArray();
                XElement? current = added.Length > 0 ? await owner.Fetch("current", "MTConnectStreams", linked.Token) : null;
                items = values.ToArray(); index = Index(items); interval = Math.Clamp(config.PublishingIntervalMs, 50, 5000);
                foreach (string key in firstForNew.Keys.Except(items.Select(x => x.Key)).ToArray()) firstForNew.Remove(key);
                if (current != null)
                {
                    var header = Header.Read(current);
                    if (header.Instance != instance) await Reset(header);
                    foreach (var x in added) firstForNew[x.Key] = header.Next;
                    await Seed(current, added, linked.Token);
                }
            }
            finally { pass.Release(); }
        }
        public void Dispose()
        {
            lock (owner.subscriptions) { if (!owner.subscriptions.Remove(this)) return; }
            lifetime.Cancel();
        }
    }
}
