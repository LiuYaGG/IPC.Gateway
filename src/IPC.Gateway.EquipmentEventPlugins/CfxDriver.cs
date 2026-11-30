using System.IO.Compression;
using System.Text.Json;
using Amqp;
using Amqp.Framing;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.EquipmentEventPlugins;

public sealed class CfxDriver() : EquipmentDriver("equipment.ipc-cfx", "IPC-CFX / AMQP 1.0", 5671)
{
    public override IPlcClient CreateClient(PlcConnectionOptions options) => new CfxClient(options, this);
    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var list = base.GetConnectionParameters();
        list.Add(new() { Key = "driverOptions.cfxTransport", Label = "代理传输", ParameterType = "select", Options = ["amqps", "amqp"], DefaultValue = "amqps" });
        list.Add(new() { Key = "driverOptions.queue", Label = "专用订阅队列", ParameterType = "text", Required = true, Placeholder = "ipc-gateway-cfx" });
        list.Add(new() { Key = "driverOptions.source", Label = "来源设备 CFX Handle", ParameterType = "text" });
        list.Add(new() { Key = "username", Label = "用户名", ParameterType = "text" });
        list.Add(new() { Key = "password", Label = "密码", ParameterType = "password", Secret = true });
        return list;
    }
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => Enum.GetValues<PlcDataType>()
        .Where(Supported).ToDictionary(x => x, x => x == PlcDataType.String ? "CFX.Production.WorkStarted" : "CFX.Production.WorkStarted#/MessageBody/Lane");
    protected override bool ValidAddress(string value, PlcDataType type)
    {
        var (name, pointer) = EventClient.Split(value);
        return name.StartsWith("CFX.", StringComparison.Ordinal) && name.Length > 4 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '.') &&
            (pointer.Length == 0 ? type == PlcDataType.String : pointer.StartsWith('/'));
    }
}

internal sealed class CfxClient(PlcConnectionOptions options, CfxDriver driver) : EventClient(options, driver)
{
    private const int MaxPayload = 1024 * 1024;
    private Connection? connection;
    private ReceiverLink? receiver;
    private CancellationTokenSource? lifetime;
    private Task? reader;
    public override bool IsConnected => receiver is { IsClosed: false } && connection is { IsClosed: false } && reader is { IsCompleted: false };
    public override async ValueTask ConnectAsync(CancellationToken token)
    {
        if (IsConnected) return;
        await DisconnectAsync(token);
        string queue = Option("queue", "").Trim();
        string transport = Option("cfxTransport", "amqps");
        if (queue.Length == 0 || transport is not ("amqp" or "amqps")) throw new ArgumentException("指定 CFX 专用订阅队列及 AMQP 传输。");
        var broker = new Address(Options.Host, Options.Port, string.IsNullOrEmpty(Options.Username) ? null : Options.Username,
            string.IsNullOrEmpty(Options.Username) ? null : Options.Password, "/", transport);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeoutMs);
        try
        {
            var factory = new ConnectionFactory();
            connection = await factory.CreateAsync(broker, deadline.Token);
            var session = new Session(connection);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            receiver = new ReceiverLink(session, "ipc-cfx-" + Guid.NewGuid().ToString("N"), new Attach
            {
                Source = new Source { Address = queue },
                Target = new Target(),
                MaxMessageSize = MaxPayload
            }, (_, attach) => { if (attach.Source is not null) ready.TrySetResult(); else ready.TrySetException(new IOException("代理拒绝 CFX 订阅队列。")); });
            receiver.AddClosedCallback((_, error) => ready.TrySetException(new IOException($"CFX 订阅通道已关闭 {error?.Condition}")));
            await ready.Task.WaitAsync(deadline.Token);
            receiver.SetCredit(8, true);
            lifetime = new CancellationTokenSource();
            reader = ReceiveAsync(receiver, Option("source", "").Trim(), lifetime.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { await DisconnectAsync(default); throw new TimeoutException("连接 CFX 订阅队列超时。"); }
        catch { await DisconnectAsync(default); throw; }
    }
    private async Task ReceiveAsync(ReceiverLink link, string source, CancellationToken token)
    {
        while (!token.IsCancellationRequested && !link.IsClosed)
        {
            using var message = await link.ReceiveAsync(TimeSpan.FromSeconds(1));
            if (message == null) continue;
            try
            {
                using var doc = Decode(message);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    foreach (var envelope in doc.RootElement.EnumerateArray()) await PublishEnvelope(envelope, source);
                else await PublishEnvelope(doc.RootElement, source);
                link.Accept(message);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException or InvalidOperationException)
            { link.Reject(message, new Error("amqp:decode-error") { Description = "Invalid CFX envelope." }); }
        }
    }
    internal static JsonDocument Decode(Message message)
    {
        if (message.Body is not byte[] bytes || bytes.Length > MaxPayload) throw new InvalidDataException("CFX 消息长度或内容无效。");
        string? codec = message.Properties?.ContentEncoding;
        if (string.IsNullOrEmpty(codec) || codec.Equals("identity", StringComparison.OrdinalIgnoreCase)) return JsonDocument.Parse(bytes);
        if (!codec.Equals("gzip", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("CFX 压缩格式不受支持。");
        using var input = new MemoryStream(bytes);
        using var zip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] block = new byte[8192];
        int size;
        while ((size = zip.Read(block)) > 0)
        {
            if (output.Length + size > MaxPayload) throw new InvalidDataException("CFX 解压后超出消息上限。");
            output.Write(block, 0, size);
        }
        return JsonDocument.Parse(output.GetBuffer().AsMemory(0, (int)output.Length));
    }
    private async ValueTask PublishEnvelope(JsonElement env, string source)
    {
        if (!env.TryGetProperty("MessageName", out var name) || !env.TryGetProperty("TimeStamp", out var time) ||
            !time.TryGetDateTimeOffset(out var stamp) || !env.TryGetProperty("Source", out var handle) ||
            !env.TryGetProperty("MessageBody", out _) || name.GetString() is not { } key || !key.StartsWith("CFX.", StringComparison.Ordinal))
            throw new InvalidDataException("CFX 信封缺少必要字段。");
        if (source.Length == 0 || source.Equals(handle.GetString(), StringComparison.Ordinal))
            await PostAsync(key, new(env.Clone(), stamp.UtcDateTime));
    }
    public override ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType type, int count, int offset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Validate(address, type, count, offset);
        return ValueTask.FromResult(ReadEvent(address, type, count, offset));
    }
    public override async ValueTask DisconnectAsync(CancellationToken token)
    {
        lifetime?.Cancel();
        try
        {
            if (connection != null) await connection.CloseAsync(TimeSpan.FromSeconds(1), null);
        }
        finally
        {
            if (reader != null) { try { await reader; } catch (Exception) when (lifetime?.IsCancellationRequested == true) { } }
            lifetime?.Dispose(); lifetime = null; receiver = null; connection = null; reader = null; StopMonitors();
        }
    }
}
