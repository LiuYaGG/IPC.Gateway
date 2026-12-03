using System.Net;
using System.Text;
using System.Text.Json;

namespace IPC.Gateway.WebHost;

internal sealed class AiMcpHttpWire : AiMcpWire
{
    private readonly HttpClient _client;
    private readonly Uri _endpoint;
    private readonly string? _token;
    private string? _session;
    private string? _version;

    public AiMcpHttpWire(AiMcpTarget target)
    {
        if (target.Scope is not ("local" or "cloud") ||
            target.Token is { Length: > 4096 } || target.Token?.Any(c => c < '!' || c > '~') == true)
            throw GatewayAiMcpClient.Invalid("MCP 服务范围或凭据无效。");
        try
        {
            _endpoint = GatewayAiTransport.ParseEndpoint(target.Endpoint, target.Scope);
            _client = GatewayAiTransport.Create(new AiProviderSetting { Endpoint = _endpoint.AbsoluteUri, Scope = target.Scope });
        }
        catch (GatewayAiException)
        { throw GatewayAiMcpClient.Invalid("请填写有效的 MCP 服务地址。内网使用内网地址，云端使用公网 HTTPS。"); }
        _token = target.Token;
    }

    public override void SetProtocolVersion(string? version)
    {
        _version = version;
        if (version == null) _session = null;
    }

    public override async Task<JsonElement> SendAsync(byte[] json, int? id, CancellationToken ct, AiMcpRequestHeaders? headers = null)
    {
        using var request = CreateRequest(HttpMethod.Post, json, headers);
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                throw new GatewayAiException("AI_MCP_AUTH", "MCP 服务拒绝了当前凭据。", 502);
            if (headers?.Method == "server/discover" && (int)response.StatusCode is >= 400 and < 500)
            {
                if (response.Content.Headers.ContentType?.MediaType == "application/json")
                {
                    using var content = await response.Content.ReadAsStreamAsync(ct);
                    using var errors = new StreamReader(content, AiMcpTextReader.Utf8, detectEncodingFromByteOrderMarks: false);
                    try
                    {
                        var errorPacket = ParsePacket(await new AiMcpTextReader(errors).ReadAllAsync(16384, ct));
                        if (errorPacket.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                            error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number &&
                            code.TryGetInt32(out int value) && value is -32020 or -32021 or -32022 &&
                            !(value == -32022 && GatewayAiMcpClient.OffersHandshake(error)))
                            throw new GatewayAiException("AI_MCP_VERSION", "MCP 服务拒绝了当前协议或能力设置。", 502);
                    }
                    catch (JsonException) { }
                }
                throw new GatewayAiException("AI_MCP_LEGACY_ENDPOINT", "MCP 服务需要初始化握手。", 502);
            }
            throw new GatewayAiException("AI_MCP_HTTP", $"MCP 服务返回 HTTP {(int)response.StatusCode}。", 502);
        }
        if (headers == null && response.Headers.TryGetValues("Mcp-Session-Id", out var values))
        {
            var sessionIds = values.ToArray();
            if (sessionIds.Length != 1 || sessionIds[0].Length is < 1 or > 1024 || sessionIds[0].Any(c => c < '!' || c > '~') ||
                _version != null && sessionIds[0] != _session) throw GatewayAiMcpClient.ProtocolError();
            _session = sessionIds[0];
        }
        if (id == null)
        {
            if (response.StatusCode is not (HttpStatusCode.Accepted or HttpStatusCode.NoContent))
                throw GatewayAiMcpClient.ProtocolError();
            return default;
        }
        const int limit = GatewayAiMcpClient.MaxMessageBytes;
        if (response.Content.Headers.ContentLength > limit &&
            response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw GatewayAiMcpClient.MessageTooLarge();
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        using var input = new StreamReader(body, AiMcpTextReader.Utf8, detectEncodingFromByteOrderMarks: false);
        var reader = new AiMcpTextReader(input);
        switch (response.Content.Headers.ContentType?.MediaType)
        {
            case "application/json":
            {
                var packet = ParsePacket(await reader.ReadAllAsync(limit, ct));
                if (MatchesResponse(packet, id.Value)) return packet;
                break;
            }
            case "text/event-stream":
                return await ReadEventsAsync(reader, id.Value, ct);
        }
        throw GatewayAiMcpClient.ProtocolError();
    }

    private async Task<JsonElement> ReadEventsAsync(AiMcpTextReader reader, int id, CancellationToken ct)
    {
        int remaining = GatewayAiMcpClient.MaxMessageBytes;
        var data = new StringBuilder();
        while (remaining > 0)
        {
            string? line = await reader.ReadLineAsync(remaining, ct);
            if (line == null) throw GatewayAiMcpClient.ProtocolError();
            remaining -= Encoding.UTF8.GetByteCount(line) + 1;
            if (remaining < 0) break;
            if (line.Length == 0 && data.Length > 0)
            {
                var packet = ParsePacket(data.ToString());
                data.Clear();
                if (MatchesResponse(packet, id)) return packet;
                if (_version != GatewayAiMcpClient.ModernProtocol && ServerRequestResponse(packet) is { } reply)
                    await SendAsync(reply, null, ct);
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var start = line.Length > 5 && line[5] == ' ' ? 6 : 5;
                if (data.Length > 0) data.Append('\n');
                data.Append(line, start, line.Length - start);
            }
        }
        throw GatewayAiMcpClient.MessageTooLarge();
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, byte[]? json = null, AiMcpRequestHeaders? headers = null)
    {
        var request = new HttpRequestMessage(method, _endpoint);
        if (_version != null) request.Headers.Add("MCP-Protocol-Version", _version);
        if (_session != null) request.Headers.Add("Mcp-Session-Id", _session);
        if (!string.IsNullOrEmpty(_token)) request.Headers.Authorization = new("Bearer", _token);
        if (headers != null)
        {
            request.Headers.Add("Mcp-Method", headers.Method);
            if (headers.ToolName != null) request.Headers.Add("Mcp-Name", AiMcpMirroredHeader.Encode(headers.ToolName));
            if (headers.ToolParameters != null)
                foreach (var (name, value) in headers.ToolParameters) request.Headers.Add("Mcp-Param-" + name, value);
        }
        if (json != null)
        {
            request.Headers.Accept.Add(new("application/json"));
            request.Headers.Accept.Add(new("text/event-stream"));
            request.Content = new ByteArrayContent(json);
            request.Content.Headers.ContentType = new("application/json");
        }
        return request;
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            if (_session == null) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var request = CreateRequest(HttpMethod.Delete);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException) { }
        finally { _client.Dispose(); }
    }
}
