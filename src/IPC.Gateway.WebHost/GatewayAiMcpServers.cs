using System.Security.Claims;
using System.Text.Json;
using IPC.Gateway.Ai;

namespace IPC.Gateway.WebHost;

internal sealed record AiMcpServerCommand(string Name, string Endpoint, string Scope, bool Enabled, string? Token,
    bool ClearToken, string[]? AllowedTools);

internal sealed class GatewayAiMcpServers(IConfiguration configuration, GatewayAiConfig aiConfig, GatewayAiMcpClient client)
{
    private sealed record Server(string Id, string Name, string Endpoint, string Scope, bool Enabled, string? Token,
        AiMcpTool[] Tools, string[] AllowedTools, long Revision);
    private readonly string _file = Path.GetFullPath(configuration["Gateway:Ai:McpServersFile"] ??
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configuration["Gateway:History:Directory"] ?? "Data/History",
            AppContext.BaseDirectory))!, "Ai", "mcp-servers.json"), AppContext.BaseDirectory);
    private readonly object _sync = new();
    private Server[]? _servers;
    private static JsonSerializerOptions Json => GatewayAiFileGenerators.Json;

    public object[] List()
    {
        lock (_sync) return Read().Select(View).ToArray();
    }

    public object Save(string id, AiMcpServerCommand command)
    {
        if (!ValidId(id) || string.IsNullOrWhiteSpace(command.Name) || command.Name.Length > 100 ||
            command.Name.Any(char.IsControl) || command.Scope is not ("local" or "cloud") ||
            command.Token?.Length > 4096 || command.Token?.Any(c => c < '!' || c > '~') == true ||
            command.ClearToken && !string.IsNullOrEmpty(command.Token) || command.AllowedTools is { Length: > 64 })
            throw Invalid("请检查 MCP 服务名称、地址、凭据和工具设置。");
        string endpoint = GatewayAiTransport.ParseEndpoint(command.Endpoint, command.Scope).AbsoluteUri;
        lock (_sync)
        {
            var old = Read();
            var previous = old.FirstOrDefault(s => s.Id == id);
            if (previous == null && old.Length >= 16) throw Invalid("最多配置 16 个 MCP 服务。");
            bool sameAddress = previous?.Endpoint == endpoint && previous.Scope == command.Scope;
            string? credential = command.ClearToken ? null : !string.IsNullOrWhiteSpace(command.Token) ?
                aiConfig.Protect(command.Token) : sameAddress ? previous!.Token : null;
            if (!sameAddress && previous?.Token != null && credential == null && !command.ClearToken)
                throw Invalid("MCP 地址已变更，请重新填写凭据或明确清除凭据。");
            bool sameConnection = sameAddress && credential == previous!.Token;
            var tools = sameConnection ? previous!.Tools : [];
            var allowed = sameConnection ? command.AllowedTools ?? [] : [];
            if (allowed.Distinct(StringComparer.Ordinal).Count() != allowed.Length ||
                allowed.Any(name => !tools.Any(tool => tool.Name == name)))
                throw Invalid("请先检测服务，再选择已发现的 MCP 工具。");
            var next = new Server(id, command.Name.Trim(), endpoint, command.Scope,
                command.Enabled && allowed.Length > 0, credential, tools, allowed, (previous?.Revision ?? 0) + 1);
            Write([.. old.Where(s => s.Id != id), next]);
            return View(next);
        }
    }

    public async Task<object> DiscoverAsync(string id, ClaimsPrincipal user, AiPolicy policy, CancellationToken token)
    {
        Server server = Get(id);
        EnsureScope(user, policy, server);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            await using var session = await client.OpenAsync(Target(server), deadline.Token);
            var discovered = (await session.ListToolsAsync(deadline.Token)).ToArray();
            if (discovered.Sum(tool => tool.InputSchema.GetRawText().Length + tool.Description.Length) > 512 * 1024 ||
                discovered.Any(tool => tool.InputSchema.GetRawText().Length > 24_000))
                throw Invalid("MCP 服务的工具定义超过允许的大小。");
            deadline.Token.ThrowIfCancellationRequested();
            lock (_sync)
            {
                var all = Read();
                var current = all.SingleOrDefault(s => s.Id == id);
                if (!ReferenceEquals(server, current)) throw new GatewayAiException("AI_MCP_CHANGED", "MCP 服务配置已变更，请重新检测。", 409);
                string[] allowed = server.AllowedTools.Where(name => discovered.Any(tool => tool.Name == name &&
                    server.Tools.Any(old => old.Name == name && old.ReadOnly == tool.ReadOnly &&
                        JsonElement.DeepEquals(old.InputSchema, tool.InputSchema)))).ToArray();
                var next = server with { Tools = discovered, Enabled = server.Enabled && allowed.Length > 0,
                    AllowedTools = allowed, Revision = server.Revision + 1 };
                Write([.. all.Where(s => s.Id != id), next]);
                return View(next);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new GatewayAiException("AI_MCP_TIMEOUT", "检测 MCP 服务超时，请检查网络和服务状态。", 504); }
    }

    public bool Delete(string id)
    {
        lock (_sync)
        {
            var current = Read();
            var remaining = current.Where(s => s.Id != id).ToArray();
            if (remaining.Length == current.Length) throw Missing();
            Write(remaining);
            return true;
        }
    }

    public static bool CanCall(AiProviderSetting provider) => provider.Capabilities.Tools || provider.Capabilities.Json;

    public object[] Matched(ClaimsPrincipal user, AiPolicy policy)
    {
        if (!GatewayAuthEndpoints.IsAdmin(user)) return [];
        lock (_sync) return Read().Where(s => Visible(s, user, policy))
            .Select(s => (object)new { s.Id, s.Name, format = "MCP" }).ToArray();
    }

    public object Search(ClaimsPrincipal user, AiPolicy policy, string query, int offset)
    {
        if (!GatewayAuthEndpoints.IsAdmin(user) || offset is < 0 or > 1024)
            throw Invalid("MCP 工具搜索参数无效或账号无权使用。");
        string[] terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(8).ToArray();
        var hits = new List<object>();
        int skipped = 0, size = 0;
        lock (_sync)
        {
            foreach (var server in Read().Where(s => Visible(s, user, policy)))
            {
                foreach (var tool in server.Tools.Where(t => server.AllowedTools.Contains(t.Name, StringComparer.Ordinal)))
                {
                    string target = $"{server.Name} {tool.Name} {tool.Description}";
                    if (terms.Length > 0 && !terms.Any(term => target.Contains(term, StringComparison.OrdinalIgnoreCase))) continue;
                    if (skipped++ < offset) continue;
                    size += tool.InputSchema.GetRawText().Length + tool.Description.Length + 256;
                    if (hits.Count >= 6 || hits.Count > 0 && size > 24000)
                        return new { tools = hits.ToArray(), nextOffset = offset + hits.Count };
                    hits.Add(new { serverId = server.Id, serverName = server.Name, tool.Name, tool.Description,
                        tool.ReadOnly, tool.InputSchema });
                }
            }
        }
        return new { tools = hits.ToArray(), nextOffset = (int?)null };
    }

    public async Task<JsonElement> InvokeAsync(ClaimsPrincipal user, AiPolicy policy, string id, string name, JsonElement arguments,
        Dictionary<string, AiMcpSession> sessions, CancellationToken token, Action? onWrite = null)
    {
        if (!GatewayAuthEndpoints.IsAdmin(user) || arguments.ValueKind != JsonValueKind.Object ||
            arguments.GetRawText().Length > 12000)
            throw Invalid("MCP 工具参数无效或账号无权调用。");
        var server = Get(id);
        EnsureScope(user, policy, server);
        var approved = server.Tools.FirstOrDefault(tool => tool.Name == name);
        if (!server.Enabled || !server.AllowedTools.Contains(name, StringComparer.Ordinal) || approved == null)
            throw new GatewayAiException("AI_MCP_TOOL_DENIED", "此 MCP 工具未启用或未获准使用。", 403);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        string key = $"{id}:{server.Revision}";
        if (!sessions.TryGetValue(key, out var session))
        {
            session = await client.OpenAsync(Target(server), deadline.Token);
            sessions.Add(key, session);
        }
        // Re-read schemas in the actual session. A remote deployment can change tools after approval.
        var current = (await session.ListToolsAsync(deadline.Token)).FirstOrDefault(tool => tool.Name == name);
        if (current == null || current.ReadOnly != approved.ReadOnly ||
            !JsonElement.DeepEquals(current.InputSchema, approved.InputSchema) || !ReferenceEquals(server, Get(id)))
            throw new GatewayAiException("AI_MCP_TOOL_CHANGED", "MCP 工具已变化，请重新检测并选择该工具。", 409);
        if (!current.ReadOnly) onWrite?.Invoke();
        return await session.CallAsync(name, arguments, deadline.Token);
    }

    private Server Get(string id)
    {
        lock (_sync) return Read().FirstOrDefault(s => s.Id == id) ?? throw Missing();
    }

    private AiMcpTarget Target(Server server) => new("http", server.Endpoint, server.Scope,
        server.Token == null ? null : aiConfig.Decrypt(server.Token));

    private static bool Visible(Server server, ClaimsPrincipal user, AiPolicy policy) =>
        server.Enabled && server.AllowedTools.Length > 0 &&
        (server.Scope == "local" || policy.NetworkMode == "cloud" && GatewayAiAccess.AllowsCloud(user));

    private static void EnsureScope(ClaimsPrincipal user, AiPolicy policy, Server server)
    {
        if (server.Scope == "cloud" && (policy.NetworkMode != "cloud" || !GatewayAiAccess.AllowsCloud(user)))
            throw new GatewayAiException("AI_MCP_NETWORK", "当前网络策略或账号权限不允许连接公网 MCP 服务。", 403);
    }

    private static object View(Server s) => new { s.Id, s.Name, s.Endpoint, s.Scope, s.Enabled,
        hasToken = s.Token != null, tools = s.Tools.Select(t => new { t.Name, t.Description, t.ReadOnly }).ToArray(), s.AllowedTools };

    private Server[] Read() => _servers ??= !File.Exists(_file) ? [] :
        JsonSerializer.Deserialize<Server[]>(File.ReadAllBytes(_file), Json) ?? throw Invalid("MCP 服务配置无法读取。");

    private void Write(Server[] next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        string stage = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(stage, JsonSerializer.SerializeToUtf8Bytes(next, Json));
            File.Move(stage, _file, overwrite: true);
            _servers = next;
        }
        finally { if (File.Exists(stage)) File.Delete(stage); }
    }

    private static bool ValidId(string text) => text is { Length: > 0 and <= 48 } &&
        text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static GatewayAiException Invalid(string message) => new("AI_MCP_INPUT", message, 422);
    private static GatewayAiException Missing() => new("AI_MCP_NOT_FOUND", "MCP 服务不存在。", 404);
}
