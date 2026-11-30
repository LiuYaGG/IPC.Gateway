using IPC.Gateway.NativePlcPlugins.Factory;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.GeEgd;

internal sealed class GeEgdClient(GeEgdDriver driver, PlcConnectionOptions options, EgdSettings settings)
    : FactoryTelemetryClient(driver, options)
{
    private sealed class Session
    {
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal EgdReceiver.Registration? Receiver;
        internal EgdFrame? Frame;
        internal string? Error;
        internal bool SocketFailed;
    }

    private readonly object gate = new();
    private Session? current;
    private EgdFrame? lastAccepted;
    private EgdFrame? resetCandidate;

    public override bool IsConnected
    {
        get { lock (gate) return current is { SocketFailed: false, Frame: { } frame } && Environment.TickCount64 - frame.ReceivedTick < TimeoutMs; }
    }

    public override async ValueTask ConnectAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Session session;
        lock (gate)
        {
            if (current is { SocketFailed: true } || current?.Frame is { } frame && Environment.TickCount64 - frame.ReceivedTick >= TimeoutMs)
                Stop(current!);
            if (current == null)
            {
                session = current = new();
                try
                {
                    session.Receiver = EgdReceiver.Open(Options.Port, settings,
                        frame => Accept(session, frame), error => Fail(session, error));
                }
                catch { current = null; throw; }
            }
            else session = current;
        }
        try { await session.Ready.Task.WaitAsync(TimeSpan.FromMilliseconds(TimeoutMs), token).ConfigureAwait(false); }
        catch (TimeoutException error)
        {
            lock (gate) Stop(session);
            throw new PlcProtocolException(PlcReadFailureScope.Transport,
                $"在 {TimeoutMs} ms 内未收到 EGD 生产者 {settings.Producer}、交换 {settings.Exchange} 的新数据。", innerException: error);
        }
        catch { lock (gate) Stop(session); throw; }
    }

    private void Accept(Session session, EgdFrame frame)
    {
        lock (gate)
        {
            if (current != session || session.SocketFailed || !Advance(frame)) return;
            session.Frame = lastAccepted = frame;
            resetCandidate = null;
            session.Error = frame.Status != 1 ? $"EGD 生产者状态 {frame.Status}（0x{frame.Status:X8}），预期 1。" :
                settings.Signature is uint expected && frame.Signature != expected ?
                    $"EGD 配置签名不匹配，预期 0x{expected:X8}，收到 0x{frame.Signature:X8}。" :
                frame.InvalidTimestamp ? "EGD 生产者时间戳纳秒无效。" : null;
            if (session.Error is string message) session.Ready.TrySetException(new PlcProtocolException(PlcReadFailureScope.Device, message));
            else session.Ready.TrySetResult();
        }
    }

    private bool Advance(EgdFrame frame)
    {
        if (lastAccepted is not { } last) return true;
        if (frame.SourceUtc < last.SourceUtc) return false;
        int advance = unchecked((ushort)(frame.Sequence - last.Sequence));
        if (advance == 0) return false;
        if (advance < 32768) return true;
        if (frame.ReceivedTick - last.ReceivedTick < TimeoutMs) return false;
        // After a prolonged silence the producer may have rebooted or we may have missed
        // half a sequence space. A single delayed packet must not establish a new baseline.
        if (frame.SourceUtc != null && last.SourceUtc != null)
            return frame.SourceUtc > last.SourceUtc;
        var prior = resetCandidate;
        if (prior != null && frame.Sequence == prior.Sequence) return false;
        resetCandidate = frame;
        return prior != null && frame.ReceivedTick - prior.ReceivedTick < TimeoutMs &&
            unchecked((ushort)(frame.Sequence - prior.Sequence)) == 1;
    }

    private void Fail(Session session, Exception error)
    {
        lock (gate)
        {
            if (session != current) return;
            session.SocketFailed = true;
            session.Error = $"EGD UDP 接收失败：{error.Message}";
            session.Ready.TrySetException(new PlcProtocolException(PlcReadFailureScope.Transport, session.Error, innerException: error));
        }
    }

    private void Stop(Session session)
    {
        if (current != session) return;
        current = null;
        session.Ready.TrySetCanceled();
        session.Receiver?.Dispose();
    }

    public override ValueTask DisconnectAsync(CancellationToken token)
    {
        lock (gate) { if (current != null) Stop(current); }
        return ValueTask.CompletedTask;
    }

    public override ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        EgdFrame? frame;
        string? error;
        PlcReadFailureScope scope = PlcReadFailureScope.Device;
        lock (gate)
        {
            var session = current;
            frame = session?.Frame;
            if (session == null || session.SocketFailed || frame == null)
            {
                error = session?.Error ?? "尚未接收到 EGD 交换数据。";
                scope = PlcReadFailureScope.Transport;
            }
            else if (Environment.TickCount64 - frame.ReceivedTick >= TimeoutMs)
            {
                error = $"EGD 交换 {settings.Exchange} 超过 {TimeoutMs} ms 未收到新序列。";
                scope = PlcReadFailureScope.Transport;
            }
            else error = session.Error;
        }
        var results = new List<PlcBatchReadResult>(requests.Count);
        foreach (var request in requests)
        {
            token.ThrowIfCancellationRequested();
            if (error != null) { results.Add(PlcBatchReadResult.FromFailure(request, error, scope)); continue; }
            try
            {
                var field = EgdField.Parse(request.Address, request.DataType, request.ElementCount, request.ElementOffset);
                results.Add(PlcBatchReadResult.FromSuccess(request, field.Read(frame!)));
            }
            catch (PlcTagException e) { results.Add(PlcBatchReadResult.FromFailure(request, e.Message, PlcReadFailureScope.Tag)); }
        }
        return ValueTask.FromResult<IList<PlcBatchReadResult>>(results);
    }
}
