namespace IPC.Gateway.Ai;

public enum AiWebSearchProfile { DeepSeek, OpenAiResponses, Claude, Gemini, CompatibleResponses }

public static class AiWebSearch
{
    public static AiWebSearchProfile? Resolve(string protocol, string endpoint, string model)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var address) || address.Scheme != "https" || address.Port != 443)
            return null;
        model = model.Trim().ToLowerInvariant();
        string host = address.IdnHost.ToLowerInvariant();
        if (host == "api.deepseek.com" && model == "deepseek-flash" &&
            protocol is "openai-chat" or "openai-responses")
            return AiWebSearchProfile.DeepSeek;
        if (protocol is "openai-chat" or "openai-responses" &&
            (host == "api.deepseek.com" && model == "deepseek-v4-pro" ||
             host == "api.x.ai" && model.StartsWith("grok-4", StringComparison.Ordinal) &&
             !model.Contains("image") && !model.Contains("video")))
            return AiWebSearchProfile.CompatibleResponses;
        if (host == "api.openai.com" && protocol == "openai-responses" &&
            (model is "gpt-4.1" or "gpt-4.1-mini" or "gpt-4o" or "gpt-4o-mini" ||
             model.StartsWith("gpt-5", StringComparison.Ordinal) && !model.Contains("nano") && !model.Contains("codex") &&
             !model.Contains("search") && !model.Contains("chat-latest") ||
             model.StartsWith("gpt-6", StringComparison.Ordinal)))
            return AiWebSearchProfile.OpenAiResponses;
        if (host == "api.anthropic.com" && protocol == "anthropic-messages" &&
            (model.StartsWith("claude-3-7-sonnet", StringComparison.Ordinal) ||
             model.StartsWith("claude-sonnet-4", StringComparison.Ordinal) ||
             model.StartsWith("claude-opus-4", StringComparison.Ordinal) ||
             model.StartsWith("claude-haiku-4", StringComparison.Ordinal) ||
             model.StartsWith("claude-sonnet-5", StringComparison.Ordinal) ||
             model.StartsWith("claude-opus-5", StringComparison.Ordinal) ||
             model.StartsWith("claude-haiku-5", StringComparison.Ordinal)))
            return AiWebSearchProfile.Claude;
        if ((host == "generativelanguage.googleapis.com" && protocol == "gemini" ||
             (host == "aiplatform.googleapis.com" || host.EndsWith("-aiplatform.googleapis.com", StringComparison.Ordinal)) &&
             protocol == "vertex-gemini") &&
            (model.StartsWith("gemini-2.5-flash", StringComparison.Ordinal) ||
             model.StartsWith("gemini-2.5-pro", StringComparison.Ordinal) ||
             model.StartsWith("gemini-3", StringComparison.Ordinal) &&
             (model.Contains("-flash", StringComparison.Ordinal) || model.Contains("-pro", StringComparison.Ordinal))) &&
            !model.Contains("image") && !model.Contains("tts") && !model.Contains("native-audio") && !model.Contains("live"))
            return AiWebSearchProfile.Gemini;
        if (protocol is "openai-chat" or "openai-responses" && (host == "dashscope.aliyuncs.com" ||
             host.EndsWith(".dashscope.aliyuncs.com", StringComparison.Ordinal) ||
             host.EndsWith(".maas.aliyuncs.com", StringComparison.Ordinal)) &&
            (model.StartsWith("qwen3.5-plus", StringComparison.Ordinal) || model.StartsWith("qwen3.5-flash", StringComparison.Ordinal) ||
             model.StartsWith("qwen3.6-plus", StringComparison.Ordinal) || model.StartsWith("qwen3.6-flash", StringComparison.Ordinal) ||
             model.StartsWith("qwen3.7-", StringComparison.Ordinal) || model.StartsWith("qwen3.8-", StringComparison.Ordinal) ||
             model.StartsWith("qwen4-", StringComparison.Ordinal)))
            return AiWebSearchProfile.CompatibleResponses;
        return null;
    }
}
