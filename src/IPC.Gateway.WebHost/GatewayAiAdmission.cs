namespace IPC.Gateway.WebHost;

internal sealed class GatewayAiAdmission
{
    private readonly object _gate = new();
    private readonly Queue<long> _started = new();
    private int _active;
    private int _pending;

    public async Task<IDisposable> EnterAsync(AiPolicy policy, CancellationToken token)
    {
        long until = Environment.TickCount64 + 10000;
        lock (_gate)
        {
            if (_pending == 16) throw Busy();
            _pending++;
        }
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    long now = Environment.TickCount64;
                    while (_started.TryPeek(out long time) && now - time >= 60000) _started.Dequeue();
                    if (_started.Count >= policy.MaxRequestsPerMinute)
                        throw new GatewayAiException("AI_RATE_LIMIT", "模型请求已达到每分钟上限，请稍后重试。", 429);
                    if (_active < policy.Concurrency)
                    {
                        _started.Enqueue(now);
                        _active++;
                        return new Lease(this);
                    }
                    if (now >= until) throw Busy();
                }
                await Task.Delay(75, token).ConfigureAwait(false);
            }
        }
        finally { lock (_gate) _pending--; }
    }

    private static GatewayAiException Busy() => new("AI_BUSY", "模型请求队列繁忙，请稍后重试。", 429);

    private sealed class Lease(GatewayAiAdmission owner) : IDisposable
    {
        public void Dispose() { lock (owner._gate) owner._active--; }
    }
}
