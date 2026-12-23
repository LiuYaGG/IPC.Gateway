using System.Globalization;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Factory;

internal sealed class AtlasOpenProtocolClient(AtlasOpenProtocolDriver driver, PlcConnectionOptions options, bool alarms, int[] traces, string traceFormat, string traceRevision)
    : FactoryTelemetryClient(driver, options), IAsyncPlcSubscriptionClient
{
    private TcpClient? client;
    private CancellationTokenSource? lifetime;
    private Task? pump;
    private readonly SemaphoreSlim lifecycle = new(1);
    private readonly SemaphoreSlim delivery = new(1);
    private readonly ConcurrentDictionary<Subscription, byte> subscriptions = new();
    private sealed record Snapshot(string Group, Dictionary<string, object> Fields, DateTime Received);
    private readonly ConcurrentDictionary<string, Snapshot> latest = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> unavailable = new(StringComparer.OrdinalIgnoreCase);
    private volatile string? failure;
    public override bool IsConnected => Volatile.Read(ref client)?.Connected == true && failure == null;

    public override async ValueTask ConnectAsync(CancellationToken token)
    {
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (IsConnected) return;
            await StopAsync().ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeoutMs);
            var socket = new TcpClient { NoDelay = true };
            try
            {
                await socket.ConnectAsync(Options.Host, Options.Port, deadline.Token).ConfigureAwait(false);
                var stream = socket.GetStream();
                await SendAsync(stream, "0001", "001", deadline.Token).ConfigureAwait(false);
                Require(await ReceiveAsync(stream, deadline.Token).ConfigureAwait(false), "0002");
                await SubscribeMid(stream, "0060", "0060", "", deadline.Token).ConfigureAwait(false);
                if (alarms)
                {
                    var reason = await SubscribeMid(stream, "0070", "0070", "", deadline.Token).ConfigureAwait(false);
                    if (reason != null) unavailable["Alarm"] = reason;
                }
                if (traces.Length > 0)
                {
                    var reason = await SubscribeMid(stream, "0008", "0900", AtlasCurve.SubscriptionData(traces, traceRevision), deadline.Token).ConfigureAwait(false);
                    if (reason != null)
                        foreach (var type in traces) unavailable["Trace." + AtlasCurve.Names[type]] = reason;
                }
                failure = null;
                lifetime = new CancellationTokenSource();
                client = socket;
                pump = PumpAsync(stream, lifetime.Token);
            }
            catch { socket.Dispose(); throw; }
        }
        finally { lifecycle.Release(); }
    }
    public override async ValueTask DisconnectAsync(CancellationToken token)
    {
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try { await StopAsync().ConfigureAwait(false); }
        finally { lifecycle.Release(); }
    }
    private async Task StopAsync()
    {
        lifetime?.Cancel();
        Interlocked.Exchange(ref client, null)?.Dispose();
        if (pump != null) await pump.ConfigureAwait(false);
        pump = null;
        lifetime?.Dispose();
        lifetime = null;
        foreach (var listener in subscriptions.Keys) listener.Dispose();
        latest.Clear();
        unavailable.Clear();
    }
    private async Task PumpAsync(NetworkStream stream, CancellationToken token)
    {
        try
        {
            while (true)
            {
                using var frameTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                var receive = ReceiveAsync(stream, frameTimeout.Token);
                // Never cancel an outstanding partial frame just to send a heartbeat.
                try { await receive.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    frameTimeout.CancelAfter(TimeoutMs);
                    await SendAsync(stream, "9999", "   ", frameTimeout.Token).ConfigureAwait(false);
                }
                string frame = await receive.ConfigureAwait(false);
                using var ackTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                ackTimeout.CancelAfter(TimeoutMs);
                await HandlePush(stream, frame, ackTimeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            failure = ex.Message;
            client?.Dispose();
            foreach (var current in subscriptions.Keys)
            {
                try { await current.NotifyFailure(ex.Message).ConfigureAwait(false); }
                catch (Exception callbackError) { System.Diagnostics.Trace.TraceError(callbackError.ToString()); }
                finally { current.Dispose(); }
            }
        }
    }
    private async Task<string?> SubscribeMid(NetworkStream stream, string command, string target, string body, CancellationToken token)
    {
        await SendAsync(stream, command, "001", token, body).ConfigureAwait(false);
        while (true)
        {
            var frame = await ReceiveAsync(stream, token).ConfigureAwait(false);
            var mid = frame.Substring(4, 4);
            if (mid is "0004" or "0005")
            {
                if (frame.Length < 24 || (frame.Substring(20, 4) != target && frame.Substring(20, 4) != command))
                    throw new InvalidDataException("收到与订阅不对应的应答。");
                if (mid == "0005") return null;
                var error = "Open Protocol MID 0004: " + frame[20..];
                if (command == "0060") throw new InvalidDataException(error);
                return error;
            }
            await HandlePush(stream, frame, token).ConfigureAwait(false);
        }
    }
    private async Task HandlePush(NetworkStream stream, string frame, CancellationToken token)
    {
        string mid = frame.Substring(4, 4);
        if (mid == "9999") return;
        (string group, Dictionary<string, object> fields, string ack, string data) = mid switch
        {
            "0061" => ("Result", AtlasOpenProtocolDriver.Decode(frame), "0062", ""),
            "0071" or "0074" or "0076" => ("Alarm", AtlasCurve.Alarm(frame), mid == "0071" ? "0072" : mid == "0074" ? "0075" : "0077", ""),
            "0900" => DecodeTrace(),
            _ => throw new InvalidDataException($"未预期的 Open Protocol MID {mid}。")
        };
        (string, Dictionary<string, object>, string, string) DecodeTrace()
        {
            var trace = AtlasCurve.Decode(frame, traceFormat);
            return (trace.Group, trace.Fields, "0005", "0900");
        }
        var next = new Snapshot(group, fields, DateTime.UtcNow);
        if (frame[11] != '1') await SendAsync(stream, ack, "   ", token, data).ConfigureAwait(false);
        await delivery.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (group == "Result" && latest.TryGetValue(group, out var last) && Equals(last.Fields["ResultJson"], fields["ResultJson"])) return;
            latest[group] = next;
            foreach (var listener in subscriptions.Keys) await listener.Deliver(next).ConfigureAwait(false);
        }
        finally { delivery.Release(); }
    }
    private static void Require(string frame, string expected)
    {
        string mid = frame.Substring(4, 4);
        if (mid == "0004") throw new InvalidDataException("Open Protocol MID 0004: " + frame[20..]);
        if (mid != expected) throw new InvalidDataException($"预期 MID {expected}，收到 {mid}。");
    }
    private static async Task SendAsync(NetworkStream stream, string mid, string revision, CancellationToken token, string body = "")
    {
        byte[] frame = Encoding.ASCII.GetBytes((20 + body.Length).ToString("D4", CultureInfo.InvariantCulture) + mid + revision + "         " + body + "\0");
        await stream.WriteAsync(frame, token).ConfigureAwait(false);
        PlcDiagnosticTrace.Record("TX", frame);
    }
    private static async Task<string> ReceiveAsync(NetworkStream stream, CancellationToken token)
    {
        StringBuilder? linked = null;
        string? identity = null;
        int part = 1;
        while (true)
        {
            byte[] header = new byte[20];
            await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
            string head = Encoding.ASCII.GetString(header);
            if (!int.TryParse(head.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out int size) || size < 20)
                throw new InvalidDataException("Open Protocol 帧长度无效。");
            bool binary = head.Substring(4, 4) == "0900";
            byte[] bytes = new byte[size + (binary ? 0 : 1)];
            header.CopyTo(bytes, 0);
            await stream.ReadExactlyAsync(bytes.AsMemory(20), token).ConfigureAwait(false);
            PlcDiagnosticTrace.Record("RX", bytes);
            if (!binary && bytes[^1] != 0) throw new InvalidDataException("Open Protocol 缺少 NUL 帧尾。");
            string frame = Encoding.Latin1.GetString(bytes, 0, size);
            if (linked == null && head[18] is ' ' or '0' or '1') return frame;
            if (!binary || head[18] is < '2' or > '9' || head[19] != '0' + part)
                throw new InvalidDataException("Open Protocol 链接帧序号无效。");
            var key = head.Substring(4, 15);
            if (identity != null && identity != key) throw new InvalidDataException("曲线链接帧标识不一致。");
            identity = key;
            if (linked == null) linked = new StringBuilder(frame);
            else linked.Append(frame, 20, frame.Length - 20);
            if (part++ == head[18] - '0') return linked.ToString();
        }
    }
    private PlcBatchReadResult Project(PlcBatchReadRequest request, Snapshot? data)
    {
        var validation = driver.ValidateTag(Options, request.Address, request.DataType, request.ElementCount, request.ElementOffset);
        if (!validation.IsValid) return PlcBatchReadResult.FromFailure(request, validation.ErrorMessage, PlcReadFailureScope.Tag);
        var key = validation.NormalizedAddress;
        var group = GetGroup(key);
        if (data == null)
            return PlcBatchReadResult.FromFailure(request, UnavailableReason(group) ?? "等待控制器上报该类数据。", PlcReadFailureScope.Tag);
        if (!data.Fields.TryGetValue(key[(key.LastIndexOf('.') + 1)..], out var value))
            return PlcBatchReadResult.FromFailure(request, "控制器未提供此字段，曲线数值需要配置采样编码并有换算系数。", PlcReadFailureScope.Tag);
        if (value is Array array)
        {
            int start = request.ElementOffset, count = request.ElementCount;
            if ((long)start + count > array.Length) return PlcBatchReadResult.FromFailure(request, "范围超过本次曲线的实际长度。", PlcReadFailureScope.Tag);
            value = array is byte[] bytes ? (object)bytes.AsSpan(start, count).ToArray() : ((double[])array).AsSpan(start, count).ToArray();
        }
        return PlcBatchReadResult.FromSuccess(request, new(0, request.DataType.ToString(), value) { SourceTimestampUtc = data.Received });
    }
    private static string GetGroup(string key)
    {
        int dot = key.LastIndexOf('.');
        return dot < 0 ? "Result" : key[..dot];
    }
    private string? UnavailableReason(string group)
    {
        if (unavailable.TryGetValue(group, out var reason)) return reason;
        if (group.Equals("Alarm", StringComparison.OrdinalIgnoreCase) && !alarms) return "设备未开启报警订阅。";
        if (group.StartsWith("Trace.", StringComparison.OrdinalIgnoreCase) && !traces.Any(t => group.Equals("Trace." + AtlasCurve.Names[t], StringComparison.OrdinalIgnoreCase)))
            return "设备未订阅此曲线类型。";
        return null;
    }
    public override ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsConnected) throw new IOException(failure ?? "Open Protocol 未连接。");
        // One read must never combine a previous tightening ID and a new torque.
        // Snapshots are replaced, never mutated, so this shallow copy also pins absent groups.
        var batch = latest.ToArray().ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        var results = new PlcBatchReadResult[requests.Count];
        for (int i = 0; i < results.Length; i++)
        {
            var request = requests[i];
            batch.TryGetValue(GetGroup(request.Address.Trim()), out var data);
            results[i] = Project(request, data);
        }
        return ValueTask.FromResult<IList<PlcBatchReadResult>>(results);
    }
    public async ValueTask<IPlcSubscription> SubscribeAsync(IList<PlcSubscriptionRequest> requests, PlcSubscriptionOptions options,
        Func<PlcSubscriptionUpdate, ValueTask> onUpdate, CancellationToken token)
    {
        await delivery.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!IsConnected) throw new IOException(failure ?? "Open Protocol 未连接。");
            var next = new Subscription(this, requests, onUpdate);
            subscriptions.TryAdd(next, 0);
            try { await next.Initial(requests).ConfigureAwait(false); }
            catch { next.Dispose(); throw; }
            return next;
        }
        finally { delivery.Release(); }
    }
    private sealed class Subscription(AtlasOpenProtocolClient owner, IList<PlcSubscriptionRequest> requests,
        Func<PlcSubscriptionUpdate, ValueTask> publish) : IPlcSubscription
    {
        private PlcSubscriptionRequest[] entries = requests.ToArray();
        private volatile bool active = true;
        public bool IsActive => active;
        public IReadOnlyCollection<string> MonitoredKeys => Volatile.Read(ref entries).Select(r => r.Key).ToArray();
        public async ValueTask UpdateAsync(IList<PlcSubscriptionRequest> targets, PlcSubscriptionOptions options, CancellationToken token)
        {
            await owner.delivery.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var previous = Volatile.Read(ref entries);
                Volatile.Write(ref entries, targets.ToArray());
                await Initial(targets.Where(r => !previous.Contains(r))).ConfigureAwait(false);
            }
            finally { owner.delivery.Release(); }
        }
        public async ValueTask Initial(IEnumerable<PlcSubscriptionRequest> targets)
        {
            foreach (var req in targets)
            {
                string group = GetGroup(req.Address.Trim());
                if (owner.latest.TryGetValue(group, out var snapshot) || owner.UnavailableReason(group) != null)
                    await Publish(req, snapshot).ConfigureAwait(false);
            }
        }
        private ValueTask Publish(PlcSubscriptionRequest req, Snapshot? data)
        {
            var item = owner.Project(req.ToBatchReadRequest(), data);
            return publish(item.Success ? PlcSubscriptionUpdate.FromSuccess(req, item.Result!) :
                PlcSubscriptionUpdate.FromFailure(req, item.ErrorMessage, item.FailureScope));
        }
        public async ValueTask Deliver(Snapshot data)
        {
            foreach (var req in Volatile.Read(ref entries))
            {
                if (!active) return;
                if (GetGroup(req.Address.Trim()).Equals(data.Group, StringComparison.OrdinalIgnoreCase)) await Publish(req, data).ConfigureAwait(false);
            }
        }
        public async ValueTask NotifyFailure(string message)
        {
            foreach (var req in Volatile.Read(ref entries))
                if (active) await publish(PlcSubscriptionUpdate.FromFailure(req, message, PlcReadFailureScope.Session)).ConfigureAwait(false);
        }
        public void Dispose() { active = false; owner.subscriptions.TryRemove(this, out _); }
    }
}
