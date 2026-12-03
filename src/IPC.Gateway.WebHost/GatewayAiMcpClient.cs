using System.Text;
using System.Text.Json;

namespace IPC.Gateway.WebHost;

internal sealed record AiMcpTarget(string Transport, string? Endpoint = null, string Scope = "local", string? Token = null,
    string? Executable = null, string[]? Arguments = null, string? WorkingDirectory = null);

internal sealed record AiMcpTool(string Name, string Description, JsonElement InputSchema, bool ReadOnly);

internal sealed class GatewayAiMcpClient
{
    internal const int MaxMessageBytes = 8 * 1024 * 1024;
    internal const string ModernProtocol = "2026-07-28";
    private const string HandshakeProtocol = "2025-11-25";

    public async Task<AiMcpSession> OpenAsync(AiMcpTarget target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        AiMcpWire wire = target.Transport switch
        {
            "stdio" => new AiMcpStdioWire(target),
            "http" or "streamable-http" => new AiMcpHttpWire(target),
            _ => throw Invalid("MCP 连接方式无效。")
        };
        var session = new AiMcpSession(wire);
        try
        {
            if (!await session.TryDiscoverAsync(ct)) await session.InitializeAsync(HandshakeProtocol, ct);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    internal static GatewayAiException Invalid(string message, int status = 422) => new("AI_MCP_INVALID", message, status);
    internal static GatewayAiException ProtocolError() => new("AI_MCP_PROTOCOL", "MCP 服务返回了无法识别的协议响应。", 502);
    internal static GatewayAiException MessageTooLarge() => new("AI_MCP_LIMIT", "MCP 消息超过大小限制。", 502);
    internal static bool IsHandshakeProtocol(string? value) => value is ("2025-11-25" or "2025-06-18" or "2025-03-26" or "2024-11-05");

    internal static bool OffersHandshake(JsonElement error) => error.TryGetProperty("data", out var data) &&
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty("supported", out var supported) &&
        supported.ValueKind == JsonValueKind.Array && supported.EnumerateArray().Any(version =>
            version.ValueKind == JsonValueKind.String && IsHandshakeProtocol(version.GetString()));
}

internal sealed class AiMcpSession(AiMcpWire wire) : IAsyncDisposable
{
    private const int MaxTools = 128;
    private const int MaxPages = 16;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private IReadOnlyDictionary<string, AiMcpMirroredHeader[]>? _toolHeaders;
    private int _nextId;
    private int _disposed;
    private bool _modern;

    internal async Task<bool> TryDiscoverAsync(CancellationToken ct)
    {
        _modern = true;
        wire.SetProtocolVersion(GatewayAiMcpClient.ModernProtocol);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Older stdio servers may ignore the discovery request while waiting for initialize.
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var result = await RequestAsync("server/discover", null, deadline.Token);
            if (result.TryGetProperty("supportedVersions", out var supported) && supported.ValueKind == JsonValueKind.Array &&
                supported.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String &&
                    item.GetString() == GatewayAiMcpClient.ModernProtocol)) return true;
        }
        catch (GatewayAiException error) when (error.Code == "AI_MCP_RPC" || error.Code == "AI_MCP_LEGACY_ENDPOINT") { }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        _modern = false;
        wire.SetProtocolVersion(null);
        return false;
    }

    internal async Task InitializeAsync(string preferredVersion, CancellationToken ct)
    {
        var result = await RequestAsync("initialize", new
        {
            protocolVersion = preferredVersion,
            capabilities = new { },
            clientInfo = new { name = "IPC Gateway", version = "1.0" }
        }, ct: ct);
        if (!TryString(result, "protocolVersion", out var version) || !GatewayAiMcpClient.IsHandshakeProtocol(version))
            throw new GatewayAiException("AI_MCP_VERSION", "MCP 服务协商了当前网关不支持的协议版本。", 502);
        wire.SetProtocolVersion(version);
        await SendAsync("notifications/initialized", null, notification: true, ct);
    }

    public async Task<IReadOnlyList<AiMcpTool>> ListToolsAsync(CancellationToken ct)
    {
        var tools = new List<AiMcpTool>();
        var headers = new Dictionary<string, AiMcpMirroredHeader[]>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (int page = 0; page < MaxPages; page++)
        {
            var result = await RequestAsync("tools/list", cursor == null ? null : new { cursor }, ct);
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("tools", out var list) || list.ValueKind != JsonValueKind.Array)
                throw GatewayAiMcpClient.ProtocolError();
            foreach (var item in list.EnumerateArray())
            {
                if (names.Count >= MaxTools)
                    throw new GatewayAiException("AI_MCP_TOOL_LIMIT", "MCP 服务提供的工具过多。", 422);
                if (!TryString(item, "name", out var name) || name.Length is < 1 or > 128 || name.Any(char.IsControl) ||
                    !names.Add(name) || !item.TryGetProperty("inputSchema", out var schema) || schema.ValueKind != JsonValueKind.Object)
                    throw GatewayAiMcpClient.ProtocolError();
                if (schema.GetRawText().Length > 64 * 1024) throw GatewayAiMcpClient.MessageTooLarge();
                if (_modern && wire is AiMcpHttpWire)
                {
                    if (!AiMcpMirroredHeader.TryRead(schema, out var metadata)) continue;
                    headers.Add(name, metadata);
                }
                TryString(item, "description", out var description);
                bool readOnly = item.TryGetProperty("annotations", out var annotations) && annotations.ValueKind == JsonValueKind.Object &&
                    annotations.TryGetProperty("readOnlyHint", out var hint) && hint.ValueKind == JsonValueKind.True;
                tools.Add(new(name, description.Length > 2048 ? description[..2048] : description, schema.Clone(), readOnly));
            }
            if (!TryString(result, "nextCursor", out cursor) || cursor.Length == 0)
            {
                _toolHeaders = headers;
                return tools;
            }
            if (cursor.Length > 1024 || !cursors.Add(cursor)) throw GatewayAiMcpClient.ProtocolError();
        }
        throw new GatewayAiException("AI_MCP_TOOL_LIMIT", "MCP 服务的工具分页超过限制。", 422);
    }

    public async Task<JsonElement> CallAsync(string name, JsonElement arguments, CancellationToken ct)
    {
        if (name.Length is < 1 or > 128 || name.Any(char.IsControl) || arguments.ValueKind != JsonValueKind.Object)
            throw GatewayAiMcpClient.Invalid("MCP 工具名或参数无效。");
        AiMcpMirroredHeader[] headers = [];
        if (_modern && wire is AiMcpHttpWire)
        {
            if (_toolHeaders == null) await ListToolsAsync(ct);
            if (!_toolHeaders!.TryGetValue(name, out headers!))
                throw GatewayAiMcpClient.Invalid("MCP 服务未提供此工具，或工具的 HTTP 参数声明无效。");
        }
        var result = await SendAsync("tools/call", new { name, arguments }, notification: false, ct,
            toolName: name, headers: AiMcpMirroredHeader.Values(headers, arguments));
        if (TryString(result, "resultType", out var kind) && kind != "complete")
            throw new GatewayAiException("AI_MCP_INTERACTIVE", "此 MCP 工具要求进一步的交互输入。", 422);
        return result;
    }

    private Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken ct) =>
        SendAsync(method, parameters, notification: false, ct);

    private async Task<JsonElement> SendAsync(string method, object? parameters, bool notification, CancellationToken ct,
        string? toolName = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        bool entered = false;
        try
        {
            await _serial.WaitAsync(token);
            entered = true;
            int? id = notification ? null : ++_nextId;
            var message = new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["method"] = method };
            if (id.HasValue) message.Add("id", id.Value);
            if (_modern)
            {
                var fields = parameters == null ? new Dictionary<string, JsonElement>(StringComparer.Ordinal) :
                    JsonSerializer.SerializeToElement(parameters).EnumerateObject()
                        .ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
                fields.Add("_meta", JsonSerializer.SerializeToElement(new Dictionary<string, object>
                {
                    ["io.modelcontextprotocol/protocolVersion"] = GatewayAiMcpClient.ModernProtocol,
                    ["io.modelcontextprotocol/clientInfo"] = new { name = "IPC Gateway", version = "1.0" },
                    ["io.modelcontextprotocol/clientCapabilities"] = new { }
                }));
                message.Add("params", fields);
            }
            else if (parameters != null) message.Add("params", parameters);
            var json = JsonSerializer.SerializeToUtf8Bytes(message);
            if (json.Length > GatewayAiMcpClient.MaxMessageBytes) throw GatewayAiMcpClient.MessageTooLarge();
            var response = await wire.SendAsync(json, id, token, _modern ? new(method, toolName, headers) : null);
            if (notification) return default;
            if (response.TryGetProperty("error", out var error))
            {
                if (_modern && error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code) &&
                    code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out int value) && value == -32022)
                {
                    if (method == "server/discover" && GatewayAiMcpClient.OffersHandshake(error))
                        throw new GatewayAiException("AI_MCP_LEGACY_ENDPOINT", "MCP 服务需要初始化握手。", 502);
                    throw new GatewayAiException("AI_MCP_VERSION", "MCP 服务不支持网关当前的协议版本。", 502);
                }
                throw new GatewayAiException("AI_MCP_RPC", "MCP 服务拒绝了请求。", 502);
            }
            return response.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
                ? result : throw GatewayAiMcpClient.ProtocolError();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new GatewayAiException("AI_MCP_TIMEOUT", "MCP 服务响应超时。", 504); }
        catch (JsonException) { throw GatewayAiMcpClient.ProtocolError(); }
        catch (DecoderFallbackException) { throw GatewayAiMcpClient.ProtocolError(); }
        catch (HttpRequestException) { throw new GatewayAiException("AI_MCP_CONNECTION", "无法连接 MCP 服务，请检查地址和网络。", 502); }
        catch (IOException) { throw new GatewayAiException("AI_MCP_CONNECTION", "MCP 连接在完成请求前中断。", 502); }
        finally { if (entered) _serial.Release(); }
    }

    private static bool TryString(JsonElement value, string name, out string text)
    {
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String)
        {
            text = property.GetString()!;
            return true;
        }
        text = "";
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) await wire.DisposeAsync();
    }
}

internal abstract class AiMcpWire : IAsyncDisposable
{
    public abstract Task<JsonElement> SendAsync(byte[] json, int? id, CancellationToken ct, AiMcpRequestHeaders? headers = null);
    public virtual void SetProtocolVersion(string? version) { }
    public abstract ValueTask DisposeAsync();

    protected static JsonElement ParsePacket(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > GatewayAiMcpClient.MaxMessageBytes) throw GatewayAiMcpClient.MessageTooLarge();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var packet = doc.RootElement;
        if (packet.ValueKind != JsonValueKind.Object || !packet.TryGetProperty("jsonrpc", out var version) ||
            version.ValueKind != JsonValueKind.String || version.GetString() != "2.0") throw GatewayAiMcpClient.ProtocolError();
        return packet.Clone();
    }

    protected static bool MatchesResponse(JsonElement packet, int id) =>
        packet.TryGetProperty("id", out var candidate) && candidate.ValueKind == JsonValueKind.Number &&
        candidate.TryGetInt32(out int value) && value == id && !packet.TryGetProperty("method", out _);

    protected static byte[]? ServerRequestResponse(JsonElement packet)
    {
        if (!packet.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String ||
            !packet.TryGetProperty("id", out var id) || id.ValueKind is not (JsonValueKind.Number or JsonValueKind.String))
            return null;
        if (method.GetString() == "ping")
            return JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, result = new { } });
        return JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found" } });
    }
}

internal sealed record AiMcpRequestHeaders(string Method, string? ToolName, IReadOnlyDictionary<string, string>? ToolParameters);
