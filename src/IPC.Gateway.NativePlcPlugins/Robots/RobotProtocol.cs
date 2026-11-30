using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Robots;

public abstract class RobotDriver(string id, string name, int port, NetworkTransport transport, bool writable = false, bool snapshots = false)
    : IProtocolDriver, IProtocolDriverMetadata, IPlcTagDefinitionValidator, IPlcClientCapabilityProvider
{
    public string DriverId => id;
    public string DisplayName => name;
    internal NetworkTransport Transport => transport;
    public PlcProtocol Protocol => PlcProtocol.Plugin;
    public bool Supports(PlcConnectionOptions o) => o.Protocol == Protocol && string.Equals(o.DriverId, id, StringComparison.OrdinalIgnoreCase);
    public abstract IPlcClient CreateClient(PlcConnectionOptions options);
    public abstract IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples();
    internal abstract void Check(PlcConnectionOptions o, string address, PlcDataType type, int count, int offset);
    public PlcTagValidationResult ValidateTag(PlcConnectionOptions o, string address, PlcDataType type, int count, int offset)
    {
        if (string.IsNullOrWhiteSpace(address)) return PlcTagValidationResult.Invalid("", "地址不能为空。");
        try { Check(o, address, type, count, offset); return PlcTagValidationResult.Valid(address); }
        catch (PlcTagException e) { return PlcTagValidationResult.Invalid(address, e.Message); }
    }
    public PlcClientCapabilities GetCapabilities() => new()
    {
        SupportsRead = true,
        SupportsWrite = writable,
        SupportsNativeAsync = true,
        AsyncKind = PlcClientAsyncKind.NativeIo,
        RequiresSerializedAccess = true,
        SupportsAddressValidation = true,
        SupportsBatchRead = snapshots,
        MaxBatchItems = snapshots ? 512 : 1,
        PreferredReadMode = snapshots ? PlcPreferredReadMode.Batch : PlcPreferredReadMode.Single
    };
    public virtual IList<PlcConnectionParameterDefinition> GetConnectionParameters() =>
    [
        new() { Key = "host", Label = "控制器地址", ParameterType = "text", Required = true },
        new() { Key = "port", Label = "端口", ParameterType = "number", Min = 1, Max = 65535, DefaultValue = port.ToString(CultureInfo.InvariantCulture) },
        new() { Key = "transport", Label = "传输", ParameterType = "select", Options = [transport.ToString()], DefaultValue = transport.ToString(), ReadOnly = true },
        new() { Key = "timeoutMilliseconds", Label = "超时", Unit = "ms", ParameterType = "number", Min = 100, Max = 60000, DefaultValue = "3000" }
    ];
    internal static string Option(PlcConnectionOptions options, string key, string fallback)
    {
        if (string.IsNullOrWhiteSpace(options.DriverOptionsJson)) return fallback;
        try
        {
            using var doc = JsonDocument.Parse(options.DriverOptionsJson);
            return doc.RootElement.TryGetProperty(key, out var v) ? v.ToString() : fallback;
        }
        catch (JsonException e) { throw new ArgumentException("Invalid robot driver configuration.", e); }
    }
}

internal abstract class RobotSession(PlcConnectionOptions options, RobotDriver driver) : IPlcClient, IAsyncPlcClient, IPlcClientCapabilityProvider
{
    protected PlcConnectionOptions Options { get; } = options;
    protected void CheckTag(string address, PlcDataType type, int count, int offset) => driver.Check(Options, address, type, count, offset);
    private readonly SemaphoreSlim gate = new(1);
    private volatile bool connected;
    private bool disposed;
    public PlcProtocol Protocol => PlcProtocol.Plugin;
    public bool IsConnected => connected;
    public bool AllowsDiagnosticFrameCapture => driver is YaskawaHsesDriver or DobotDashboardDriver or FanucHmiDriver or UrRtdeDriver or DobotFeedbackProfile;
    public PlcClientCapabilities GetCapabilities() => driver.GetCapabilities();
    public void Connect() => ConnectAsync(default).AsTask().GetAwaiter().GetResult();
    public void Disconnect() => DisconnectAsync(default).AsTask().GetAwaiter().GetResult();
    public PlcReadResult Read(string a, PlcDataType t, int n, int o) => ReadAsync(a, t, n, o, default).AsTask().GetAwaiter().GetResult();
    public void Write(string a, PlcDataType t, string v, int o) => WriteAsync(a, t, v, o, default).AsTask().GetAwaiter().GetResult();

    protected abstract ValueTask Open(CancellationToken token);
    protected abstract void Close();
    protected abstract ValueTask<object> ReadValue(string address, PlcDataType type, int count, int offset, CancellationToken token);
    protected virtual ValueTask SetValue(string address, PlcDataType type, string text, CancellationToken token) =>
        ValueTask.FromException(new PlcTagException("该地址仅支持读取。"));
    protected static async ValueTask<TcpClient> OpenTcp(PlcConnectionOptions o, CancellationToken token)
    {
        var socket = new TcpClient { NoDelay = true };
        try { await socket.ConnectAsync(o.Host, o.Port, token); return socket; }
        catch { socket.Dispose(); throw; }
    }
    public async ValueTask ConnectAsync(CancellationToken token)
    {
        await Execute(async ct =>
        {
            if (connected) return;
            if (Options.Transport != driver.Transport) throw new ArgumentException($"This driver requires {driver.Transport}.");
            if (string.IsNullOrWhiteSpace(Options.Host) || Options.Port is < 1 or > 65535)
                throw new ArgumentException("Invalid robot host or port.");
            try { await Open(ct); connected = true; }
            catch { Reset(); throw; }
        }, token);
    }
    public async ValueTask DisconnectAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try { Reset(); } finally { gate.Release(); }
    }
    public async ValueTask<PlcReadResult> ReadAsync(string a, PlcDataType t, int n, int o, CancellationToken token)
    {
        driver.Check(Options, a, t, n, o);
        object? value = null;
        await Execute(async ct => { EnsureConnected(); value = await ReadValue(a, t, n, o, ct); }, token);
        return new(0, t.ToString(), value!);
    }
    public async ValueTask WriteAsync(string a, PlcDataType t, string v, int o, CancellationToken token)
    {
        driver.Check(Options, a, t, 1, o);
        var address = GetWriteAddress(a, t, o);
        await Execute(async ct => { EnsureConnected(); await SetValue(address, t, v, ct); }, token);
    }
    protected virtual string GetWriteAddress(string address, PlcDataType type, int offset) =>
        offset == 0 ? address : throw new PlcTagException("该驱动的写入偏移必须为 0。");
    protected async ValueTask Execute(Func<CancellationToken, ValueTask> action, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(Math.Clamp(Options.TimeoutMilliseconds, 100, 60000));
            try { await action(deadline.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { Reset(); throw new TimeoutException("Robot response timed out."); }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or HttpRequestException or InvalidDataException)
            { Reset(); throw; }
        }
        finally { gate.Release(); }
    }
    protected void EnsureConnected() { if (!connected) throw new IOException("Robot session is closed."); }
    private void Reset() { connected = false; Close(); }
    public void Dispose()
    {
        gate.Wait();
        try { disposed = true; Reset(); } finally { gate.Release(); }
    }

    internal static object ParseScalar(string value, PlcDataType t)
    {
        try
        {
            return t switch
            {
                PlcDataType.String => value,
                PlcDataType.Bool => value.Trim().ToUpperInvariant() switch { "1" or "TRUE" => true, "0" or "FALSE" => false, _ => throw new FormatException() },
                PlcDataType.Int32 => int.Parse(value, CultureInfo.InvariantCulture),
                PlcDataType.Float => float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture),
                PlcDataType.Double => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture),
                _ => throw new PlcTagException("不支持该数据类型。")
            };
        }
        catch (Exception e) when (e is FormatException or OverflowException) { throw new PlcTagException($"返回值与 {t} 不匹配。"); }
    }
}
