namespace IPC.Gateway.Ai;

public static class AiThinking
{
    public const string OptionName = "thinkingProfile";
    internal const string DeepSeek = "deepseek";
    internal const string Qwen = "qwen";
    internal const string ChatThinking = "chat-thinking";
    internal const string TemplateThinking = "template-thinking";
    internal const string OpenAiEffort = "openai-effort";
    internal const string GeminiBudget = "gemini-budget";
    internal const string ClaudeAdaptive = "claude-adaptive";

    public static bool IsCompatibleProfile(string profile, string protocol) => profile switch
    {
        DeepSeek or Qwen or ChatThinking or TemplateThinking => protocol == "openai-chat",
        OpenAiEffort => protocol is "openai-chat" or "openai-responses" or "azure-openai",
        GeminiBudget => protocol is "gemini" or "vertex-gemini",
        ClaudeAdaptive => protocol == "anthropic-messages",
        _ => false
    };

    public static string? Resolve(string? presetId, string protocol, string model, IReadOnlyDictionary<string, string>? options)
    {
        if (options?.TryGetValue(OptionName, out string? configured) == true && !string.IsNullOrWhiteSpace(configured))
        {
            string profile = configured.Trim();
            return IsCompatibleProfile(profile, protocol) ? profile : null;
        }

        string? detected = presetId switch
        {
            "deepseek" when model is "deepseek-flash" or "deepseek-v4-flash" or "deepseek-v4-pro" => DeepSeek,
            "qwen" when model == "qwen-plus-latest" || MatchesFamily(model, "qwen3.5-plus", "qwen3.5-flash", "qwen3.6-plus", "qwen3.6-flash") ||
                MatchesSnapshot(model, "qwen-plus", new DateOnly(2025, 4, 28)) ||
                MatchesSnapshot(model, "qwen-flash", new DateOnly(2025, 7, 28)) => Qwen,
            "doubao" when model == "doubao-seed-2-1-pro-260915" => ChatThinking,
            "kimi" when model == "kimi-k2.6" => ChatThinking,
            "glm" when model is "glm-4.5" or "glm-4.6" or "glm-4.7" or "glm-5" or "glm-5.1" or "glm-5.2" => ChatThinking,
            "vllm" when model is "Qwen/Qwen3-0.6B" or "Qwen/Qwen3-1.7B" or "Qwen/Qwen3-4B" or "Qwen/Qwen3-8B" or
                "Qwen/Qwen3-14B" or "Qwen/Qwen3-32B" or "Qwen/Qwen3-30B-A3B" or "Qwen/Qwen3-235B-A22B" => TemplateThinking,
            "ollama" when model == "qwen3:8b" => OpenAiEffort,
            "openai" or "openai-responses" or "azure" when MatchesFamily(model, "gpt-5.1", "gpt-5.2", "gpt-5.5") => OpenAiEffort,
            "gemini" or "vertex" when model is "gemini-2.5-flash" or "gemini-2.5-flash-lite" => GeminiBudget,
            "claude" when model is "claude-sonnet-4-6" or "claude-opus-4-6" or "claude-opus-5-5" or
                "claude-sonnet-5" or "claude-sonnet-5-5" or "claude-haiku-5-5" or "claude-fable-5-1" or "claude-fable-5-2" => ClaudeAdaptive,
            _ => null
        };
        return detected != null && IsCompatibleProfile(detected, protocol) ? detected : null;
    }

    private static bool MatchesFamily(string model, params string[] names) => names.Any(name => MatchesSnapshot(model, name));

    private static bool MatchesSnapshot(string model, string name, DateOnly earliest = default) =>
        model == name || model.Length == name.Length + 11 && model.StartsWith(name + "-", StringComparison.Ordinal) &&
        DateOnly.TryParseExact(model.AsSpan(name.Length + 1), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var date) && date >= earliest;
}
