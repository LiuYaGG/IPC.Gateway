using System.Security.Claims;
using System.Text;
using System.Text.Json;
using IPC.Gateway.Ai;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiChat
{
    public async Task<AiPluginProbeResult> ProbePluginModelAsync(string providerId, ClaimsPrincipal user, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(providerId) || providerId.Length > 80)
            throw GatewayAiConfig.Invalid("请选择已保存的模型。");
        var changed = configuration.ConfigurationChanged;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, changed);
        var config = configuration.Read();
        var saved = Find(config, providerId);
        var provider = configuration.ForRequest(saved);
        EnsureScope(config.Policy, provider, GatewayAiAccess.AllowsCloud(user));
        operation.CancelAfter(TimeSpan.FromSeconds(Math.Min(provider.TimeoutSeconds, 30)));
        var ct = operation.Token;
        using var permit = await admission.EnterAsync(config.Policy, ct);
        using var http = GatewayAiTransport.Create(provider);
        var client = new AiProviderClient(http);
        var profile = ThinkingProfile(provider);
        var target = new AiModelConnection(provider.Protocol, provider.Endpoint, provider.Model, provider.Secret ?? "",
            provider.AuthType, provider.Options, provider.Capabilities, ThinkingProfile: profile, DeepThinking: profile == null ? null : false);
        string value = Guid.NewGuid().ToString("N");
        const string toolName = "gateway_plugin_probe";
        bool native = provider.Capabilities.Tools;
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object", properties = new { value = new { type = "string" } },
            required = new[] { "value" }, additionalProperties = false
        });
        var input = new AiMessage("user", native ? $"Call {toolName} now once with parameter value set to {value}." :
            $"Return exactly one JSON object, with no additional text: {{\"tool\":\"{toolName}\",\"arguments\":{{\"value\":\"{value}\"}}}}");
        var text = new StringBuilder();
        AiToolCallDelta? call = null;
        try
        {
            await foreach (var part in client.StreamAsync(target, [input], !native, ct,
                native ? [new AiToolDefinition(toolName, "A no-op compatibility check. Echo the supplied value.", schema)] : null))
            {
                text.Append(part.Delta);
                foreach (var delta in part.ToolCalls ?? [])
                {
                    if (call != null && delta.Index != call.Index)
                        return Save(false);
                    call = delta with { Id = delta.Id ?? call?.Id, Name = delta.Name ?? call?.Name,
                        ArgumentsDelta = (call?.ArgumentsDelta ?? "") + delta.ArgumentsDelta };
                }
                if (text.Length > 4096 || call?.ArgumentsDelta is { Length: > 4096 }) return Save(false);
            }

            if (native)
                return Save(call?.Name == toolName && !string.IsNullOrEmpty(call.Id) && EchoesValue(call.ArgumentsDelta));
            using var json = JsonDocument.Parse(text.ToString());
            var root = json.RootElement;
            return Save(root.ValueKind == JsonValueKind.Object && root.TryGetProperty("tool", out var tool) &&
                tool.ValueKind == JsonValueKind.String && tool.GetString() == toolName &&
                root.TryGetProperty("arguments", out var args) && EchoesValue(args.GetRawText()));
        }
        catch (JsonException) { return Save(false); }
        catch (AiProviderException ex)
        {
            throw new GatewayAiException("AI_PLUGIN_PROBE_FAILED", ex.Message, 422);
        }
        catch (HttpRequestException)
        {
            throw new GatewayAiException("AI_PLUGIN_PROBE_FAILED", "无法连接模型服务，请检查模型地址和网络。", 502);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (changed.IsCancellationRequested) throw ConfigurationChanged();
            throw new GatewayAiException("AI_PLUGIN_PROBE_TIMEOUT", "模型工具调用测试超时，请重试。", 504);
        }

        bool EchoesValue(string? arguments)
        {
            if (string.IsNullOrEmpty(arguments)) return false;
            using var json = JsonDocument.Parse(arguments);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("value", out var item) &&
                item.ValueKind == JsonValueKind.String && item.GetString() == value;
        }

        AiPluginProbeResult Save(bool verified)
        {
            ct.ThrowIfCancellationRequested();
            var result = new AiPluginProbeResult(native && verified, !native && verified);
            pluginCompatibility.Record(saved, result);
            return result;
        }
    }
}
