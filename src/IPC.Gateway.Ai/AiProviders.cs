using System.Net;
using System.Text.Json;

namespace IPC.Gateway.Ai;

public sealed record AiCapabilities(bool Stream, bool Tools, bool Json, bool Vision);

public sealed record AiProviderPreset(
    string Id,
    string Name,
    string Protocol,
    string Endpoint,
    string Scope,
    string AuthType,
    AiCapabilities Capabilities,
    string Category = "international");

public sealed record AiModelConnection(
    string Protocol,
    string Endpoint,
    string Model,
    string Secret,
    string AuthType,
    Dictionary<string, string> Options,
    AiCapabilities Capabilities,
    string? ThinkingProfile = null,
    bool? DeepThinking = null);

public sealed record AiMessage(
    string Role,
    string Text,
    AiImage? Image = null,
    IReadOnlyList<AiToolCallDelta>? ToolCalls = null,
    string? ToolCallId = null,
    IReadOnlyList<string>? ProviderData = null,
    string? DocumentId = null);

public sealed record AiImage(string MediaType, string Base64);

public sealed record AiToolDefinition(string Name, string Description, JsonElement Parameters);

public sealed record AiToolCallDelta(int Index, string? Id, string? Name, string? ArgumentsDelta, string? ProviderData = null);

public sealed record AiReplyEvent(
    string Delta,
    int? InputTokens = null,
    int? OutputTokens = null,
    IReadOnlyList<AiToolCallDelta>? ToolCalls = null,
    IReadOnlyList<string>? ProviderData = null,
    string? ThinkingText = null);
public sealed class AiProviderException(string message, HttpStatusCode? statusCode = null) : Exception(message)
{
    public HttpStatusCode? StatusCode { get; } = statusCode;
}

public static class AiProviders
{
    private static readonly AiCapabilities All = new(true, true, true, true);
    private static readonly AiCapabilities Text = new(true, true, true, false);

    public static IReadOnlyList<AiProviderPreset> Presets { get; } = Array.AsReadOnly<AiProviderPreset>([
        new("deepseek", "DeepSeek", "openai-chat", "https://api.deepseek.com/v1", "cloud", "bearer", Text, "domestic"),
        new("qwen", "通义千问 / Qwen", "openai-chat", "https://dashscope.aliyuncs.com/compatible-mode/v1", "cloud", "bearer", All, "domestic"),
        new("doubao", "豆包 / 火山方舟", "openai-chat", "https://ark.cn-beijing.volces.com/api/v3", "cloud", "bearer", All, "domestic"),
        new("kimi", "Kimi / 月之暗面", "openai-chat", "https://api.moonshot.cn/v1", "cloud", "bearer", All, "domestic"),
        new("glm", "智谱 GLM", "openai-chat", "https://open.bigmodel.cn/api/paas/v4", "cloud", "bearer", All, "domestic"),
        new("baidu", "百度千帆", "openai-chat", "https://qianfan.baidubce.com/v2", "cloud", "bearer", All, "domestic"),
        new("hunyuan", "腾讯混元", "openai-chat", "https://api.hunyuan.cloud.tencent.com/v1", "cloud", "bearer", new(true, true, false, true), "domestic"),
        new("minimax", "MiniMax", "openai-chat", "https://api.minimax.cn/v1", "cloud", "bearer", new(true, true, false, true), "domestic"),
        new("spark", "讯飞星火", "openai-chat", "https://spark-api-open.xf-yun.com/v1", "cloud", "bearer", new(true, true, false, false), "domestic"),
        new("openai", "OpenAI Chat Completions", "openai-chat", "https://api.openai.com/v1", "cloud", "bearer", All),
        new("openai-responses", "OpenAI Responses", "openai-responses", "https://api.openai.com/v1", "cloud", "bearer", All),
        new("claude", "Anthropic Claude", "anthropic-messages", "https://api.anthropic.com/v1", "cloud", "api-key", All),
        new("gemini", "Google Gemini", "gemini", "https://generativelanguage.googleapis.com/v1beta", "cloud", "api-key", All),
        new("mistral", "Mistral", "openai-chat", "https://api.mistral.ai/v1", "cloud", "bearer", All),
        new("xai", "xAI Grok", "openai-chat", "https://api.x.ai/v1", "cloud", "bearer", All),
        new("ollama", "Ollama", "openai-chat", "http://127.0.0.1:11434/v1", "local", "none", All, "local"),
        new("vllm", "vLLM", "openai-chat", "http://127.0.0.1:8000/v1", "local", "none", All, "local"),
        new("lmstudio", "LM Studio", "openai-chat", "http://127.0.0.1:1234/v1", "local", "none", All, "local"),
        new("llamacpp", "llama.cpp", "openai-chat", "http://127.0.0.1:8080/v1", "local", "none", All, "local"),
        new("azure", "Azure OpenAI", "azure-openai", "", "cloud", "azure-api-key", All, "enterprise"),
        new("vertex", "Google Vertex AI", "vertex-gemini", "https://aiplatform.googleapis.com/v1", "cloud", "google-oauth", All, "enterprise"),
        new("bedrock", "AWS Bedrock", "bedrock-converse", "https://bedrock-runtime.us-east-1.amazonaws.com", "cloud", "aws-sigv4", All, "enterprise"),
        new("openai-compatible", "OpenAI Compatible", "openai-chat", "", "cloud", "bearer", Text)
    ]);
}
