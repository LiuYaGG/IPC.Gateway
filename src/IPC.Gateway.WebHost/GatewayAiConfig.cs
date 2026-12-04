using System.Text.Json;
using IPC.Gateway.Ai;
using IPC.Gateway.Core.Gateway;
using IPC.Gateway.Core.Infrastructure.Persistence;
using IPC.Gateway.HighAvailability;

namespace IPC.Gateway.WebHost;

internal sealed class GatewayAiConfig(GatewaySharedArtifactRepository repository,
    GatewaySecretProtectionOptions protection, GatewayHaClient ha) : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Protocols = ["openai-chat", "openai-responses", "anthropic-messages", "gemini", "vertex-gemini", "azure-openai", "bedrock-converse"];
    private static readonly string[] AuthTypes = ["bearer", "api-key", "none", "google-oauth", "aws-sigv4", "azure-api-key"];
    private readonly GatewaySecretProtector _protector = new(new GatewaySecretProtectionOptions
    {
        Enabled = true, MasterKey = protection.MasterKey, EnvironmentVariableName = protection.EnvironmentVariableName
    });
    private readonly object _alarmGate = new();
    private CancellationTokenSource _changed = new();
    private AiConfig? _alarmConfig;
    private long _alarmCacheUntil;
    private long _alarmEpoch;

    public CancellationToken ConfigurationChanged
    {
        get { lock (_alarmGate) return _changed.Token; }
    }

    public AiConfig ReadForAlarm()
    {
        lock (_alarmGate)
        {
            long epoch = ha.Epoch, now = Environment.TickCount64;
            if (_alarmConfig is null || _alarmEpoch != epoch || _alarmCacheUntil <= now)
            {
                _alarmConfig = Read();
                _alarmEpoch = epoch;
                _alarmCacheUntil = now + 2000;
            }
            return _alarmConfig;
        }
    }

    public AiConfig Read()
    {
        var snapshot = repository.Read("ai");
        if (snapshot is null) return new(0, new AiPolicy(), []);
        return (JsonSerializer.Deserialize<AiConfig>(snapshot.Payload, Json)
            ?? throw new InvalidDataException("AI configuration is invalid.")) with { Revision = snapshot.Revision };
    }

    public static AiConfig Public(AiConfig config) => config with
    {
        Providers = config.Providers.Select(p => p with { HasSecret = !string.IsNullOrEmpty(p.Secret), Secret = null, ClearSecret = false }).ToArray()
    };

    public AiConfig Save(AiConfig command)
    {
        if (command.Policy is null || command.Providers is null || command.Providers.Length > 32)
            throw Invalid("模型连接最多 32 项，且需要配置运行策略。");
        var old = Read();
        if (old.Revision != command.Revision) throw new GatewayAiException("AI_CONFIG_CONFLICT", "配置已更新，请刷新后再保存。", 409);
        var policy = command.Policy;
        if (policy.NetworkMode is not ("local" or "cloud") || policy.Concurrency is < 1 or > 16 ||
            policy.MaxRequestsPerMinute is < 1 or > 600 || policy.MaxHistoryMinutes is < 1 or > 10080)
            throw Invalid("模型运行策略无效，请检查网络、并发、请求频率和查询范围。");

        var providers = command.Providers.Select(item =>
        {
            if (item is null) throw Invalid("模型连接不能为空。");
            var previous = old.Providers.FirstOrDefault(p => p.Id == item.Id);
            var provider = Validate(item);
            string? secret = null;
            if (!provider.ClearSecret)
            {
                if (!string.IsNullOrWhiteSpace(provider.Secret)) secret = Protect(provider.Secret);
                else if (previous?.Secret is { Length: > 0 } && provider.AuthType != "none")
                {
                    EnsureSecretDestination(provider, previous);
                    secret = previous.Secret;
                }
            }
            if (provider.Enabled && NeedsSecret(provider) && secret is null)
                throw Invalid($"{provider.Name} 需要配置模型服务凭据。");
            return provider with { Secret = secret, ClearSecret = false, HasSecret = secret is not null };
        }).ToArray();
        if (providers.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != providers.Length)
            throw Invalid("模型连接标识不能重复。");
        CheckRoute(policy.DiagnosisModelId, policy.DiagnosisFallbackId);
        CheckRoute(policy.AlarmModelId, policy.AlarmFallbackId);

        var next = new AiConfig(command.Revision, policy, providers);
        long revision;
        try { revision = repository.Save("ai", command.Revision, JsonSerializer.SerializeToUtf8Bytes(next, Json)); }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("共享配置", StringComparison.Ordinal))
        { throw new GatewayAiException("AI_CONFIG_CONFLICT", "配置已更新，请刷新后再保存。", 409); }
        next = next with { Revision = revision };
        CancellationTokenSource oldSignal;
        lock (_alarmGate)
        {
            _alarmConfig = null;
            oldSignal = _changed;
            _changed = new();
        }
        oldSignal.Cancel();
        oldSignal.Dispose();
        return Public(next);

        void CheckRoute(string? primary, string? fallback)
        {
            if (!string.IsNullOrEmpty(primary) && !providers.Any(p => p.Id == primary && p.Enabled))
                throw Invalid("默认模型需要是已启用的连接。");
            if (!string.IsNullOrEmpty(fallback) &&
                (string.IsNullOrEmpty(primary) || primary == fallback ||
                 !providers.Any(p => p.Id == fallback && p.Enabled && p.Scope == providers.First(p => p.Id == primary).Scope)))
                throw Invalid("备用模型须启用、与默认模型不同，并处于同一网络范围。");
            if (policy.Enabled && policy.NetworkMode == "local" && !string.IsNullOrEmpty(primary) &&
                providers.First(p => p.Id == primary).Scope != "local")
                throw Invalid("仅内网模式需要选择内网模型。");
        }
    }

    public AiProviderSetting ForTest(AiProviderSetting input, AiConfig config)
    {
        var provider = Validate(input);
        if (provider.ClearSecret || provider.AuthType == "none") return provider with { Secret = null };
        if (!string.IsNullOrEmpty(provider.Secret)) return provider;
        var previous = config.Providers.FirstOrDefault(p => p.Id == provider.Id);
        if (previous?.Secret is not { Length: > 0 }) return provider;
        EnsureSecretDestination(provider, previous);
        return provider with { Secret = Decrypt(previous.Secret) };
    }

    public AiProviderSetting ForRequest(AiProviderSetting provider) =>
        provider with { Secret = string.IsNullOrEmpty(provider.Secret) ? null : Decrypt(provider.Secret) };

    internal string Protect(string secret)
    {
        if (secret.StartsWith(GatewaySecretProtector.Prefix, StringComparison.Ordinal))
            throw Invalid("请填写原始服务凭据。");
        if (ha.IsCluster && string.IsNullOrWhiteSpace(protection.MasterKey) &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(string.IsNullOrWhiteSpace(protection.EnvironmentVariableName)
                ? "IPC_GATEWAY_SECRET_KEY" : protection.EnvironmentVariableName)))
            throw Invalid("双机热备需要在两个节点配置相同的业务加密主密钥后，再保存模型凭据。");
        return _protector.Protect(secret);
    }

    internal string Decrypt(string secret)
    {
        var value = _protector.Unprotect(secret);
        if (!_protector.IsProtected(secret) || string.Equals(secret, value, StringComparison.Ordinal))
            throw new GatewayAiException("AI_SECRET_UNAVAILABLE", "模型凭据解密失败，请检查网关的业务加密主密钥。", 503);
        return value;
    }

    private static bool NeedsSecret(AiProviderSetting provider) => provider.AuthType != "none";

    private static void EnsureSecretDestination(AiProviderSetting next, AiProviderSetting old)
    {
        if (next.Endpoint != old.Endpoint || next.Scope != old.Scope || next.AuthType != old.AuthType || next.Protocol != old.Protocol ||
            !next.Options.OrderBy(p => p.Key).SequenceEqual(old.Options.OrderBy(p => p.Key)))
            throw Invalid("更换模型接口地址、认证或专用连接参数后，请重新填写凭据。");
    }

    private static AiProviderSetting Validate(AiProviderSetting provider)
    {
        if (provider.Id is not { Length: > 0 and <= 80 } || !provider.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            string.IsNullOrWhiteSpace(provider.Name) || provider.Name.Length > 100 || string.IsNullOrWhiteSpace(provider.Model) ||
            provider.Model.Length > 240 || provider.Model.Any(char.IsControl) || provider.Scope is not ("local" or "cloud") ||
            provider.Protocol is null || !Protocols.Contains(provider.Protocol) || provider.AuthType is null || !AuthTypes.Contains(provider.AuthType) ||
            provider.TimeoutSeconds is < 2 or > 300 || provider.Secret?.Length > 24000 || provider.Capabilities is null ||
            provider.Options is null || provider.Options.Count > 12 ||
            provider.Options.Any(p => p.Key is not ("project" or "location" or "region" or "accessKeyId" or "apiVersion" or "maxTokens" or "temperature" or "includeUsage" or "thinkingProfile") ||
                                      p.Value is null || p.Value.Length > 250 || p.Value.Any(char.IsControl)))
            throw Invalid("模型连接配置无效，请检查名称、模型、超时和专用连接参数。");
        Uri endpoint = GatewayAiTransport.ParseEndpoint(provider.Endpoint, provider.Scope);
        Uri? proxy = GatewayAiTransport.ParseProxy(provider.ProxyUrl, endpoint, provider.Scope);
        if (provider.Options.TryGetValue("thinkingProfile", out var thinking) &&
            !IPC.Gateway.Ai.AiThinking.IsCompatibleProfile(thinking, provider.Protocol))
            throw Invalid("深度思考参数与所选调用协议不兼容。");
        if ((provider.AuthType == "google-oauth" && (provider.Protocol != "vertex-gemini" || !GatewayAiTransport.IsVertexHost(endpoint.IdnHost))) ||
            (provider.AuthType == "aws-sigv4" && (provider.Protocol != "bedrock-converse" || !GatewayAiTransport.IsBedrockHost(endpoint.IdnHost))))
            throw Invalid("企业云认证需要使用对应厂商的官方服务地址。");
        return provider with
        {
            Name = provider.Name.Trim(), Model = provider.Model.Trim(), Endpoint = endpoint.AbsoluteUri.TrimEnd('/'),
            ProxyUrl = proxy?.GetLeftPart(UriPartial.Authority),
            Secret = provider.AuthType == "none" ? null : provider.Secret?.Trim()
        };
    }

    internal static GatewayAiException Invalid(string message) => new("AI_CONFIG_INVALID", message);

    public void Dispose()
    {
        lock (_alarmGate) _changed.Dispose();
    }
}
