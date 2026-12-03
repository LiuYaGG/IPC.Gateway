using System.Text;
using System.Text.Json;

namespace IPC.Gateway.Ai;

public sealed partial class AiProviderClient
{
    private static IEnumerable<AiReplyEvent> ParseReply(string protocol, JsonElement root, int geminiCallIndex = 0,
        int previousCallCount = 0)
    {
        var type = Text(root, "type");
        var error = Property(root, "error");
        if (error.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            || type is "error" or "response.failed"
            || (Count(root, "error_code") ?? 0) != 0
            || (Count(Property(root, "base_resp"), "status_code") ?? 0) != 0
            || (Count(root, "code") ?? 0) != 0)
            throw new AiProviderException("模型服务在处理请求时返回错误。");

        var reply = protocol switch
        {
            "openai-chat" or "azure-openai" => ChatReply(root),
            "openai-responses" => ResponsesReply(root, type),
            "anthropic-messages" => ClaudeReply(root, type),
            "gemini" or "vertex-gemini" => GeminiReply(root, geminiCallIndex, previousCallCount),
            "bedrock-converse" => BedrockReply(root),
            _ => new AiReplyEvent("")
        };
        if (reply.Delta.Length != 0 || reply.InputTokens is not null || reply.OutputTokens is not null
            || reply.ToolCalls is { Count: > 0 } || reply.ProviderData is { Count: > 0 } || reply.ThinkingText is { Length: > 0 })
            yield return reply;
    }

    private static AiReplyEvent ChatReply(JsonElement root)
    {
        var choice = Items(root, "choices").FirstOrDefault();
        var message = Property(choice, "delta");
        if (message.ValueKind == JsonValueKind.Undefined)
            message = Property(choice, "message");
        string text = Text(message, "content") ?? Text(message, "refusal") ?? "";
        var usage = Property(root, "usage");
        var calls = Items(message, "tool_calls").Select((call, position) =>
        {
            var function = Property(call, "function");
            return new AiToolCallDelta(Count(call, "index") ?? position, NonEmptyText(call, "id"),
                NonEmptyText(function, "name"), Text(function, "arguments"));
        }).ToArray();
        string? nativeReasoning = NonEmptyText(message, "reasoning");
        string? reasoning = nativeReasoning ?? NonEmptyText(message, "reasoning_content");
        string? encrypted = NonEmptyText(message, "encrypted_content");
        return new(text, Count(usage, "prompt_tokens"), Count(usage, "completion_tokens"), calls,
            EncodeChatContinuation(reasoning, encrypted, native: nativeReasoning != null), ThinkingText: reasoning);
    }

    private static AiReplyEvent ResponsesReply(JsonElement root, string? type)
    {
        switch (type)
        {
            case "response.output_text.delta":
            case "response.refusal.delta":
                return new(Text(root, "delta") ?? "");
            case "response.reasoning_summary_text.delta":
                return new("", ThinkingText: Text(root, "delta"));
            case "response.output_item.added":
                var item = Property(root, "item");
                if (Text(item, "type") == "function_call")
                    return new("", ToolCalls: [ResponseTool(item, Count(root, "output_index") ?? 0)]);
                break;
            case "response.output_item.done":
                if (ResponseReasoning(Property(root, "item")) is { } continuation)
                    return new("", ProviderData: [continuation]);
                break;
            case "response.function_call_arguments.delta":
                return new("", ToolCalls: [new(Count(root, "output_index") ?? 0, null, null, Text(root, "delta"))]);
            case "response.completed":
            case "response.incomplete":
                var usage = Property(Property(root, "response"), "usage");
                return new("", Count(usage, "input_tokens"), Count(usage, "output_tokens"));
        }

        var resultUsage = Property(root, "usage");
        var output = Items(root, "output").ToArray();
        return new(JoinTexts(output.SelectMany(item => Items(item, "content")), "text", "refusal"),
            Count(resultUsage, "input_tokens"), Count(resultUsage, "output_tokens"),
            output.Select((item, index) => (item, index))
                .Where(pair => Text(pair.item, "type") == "function_call")
                .Select(pair => ResponseTool(pair.item, pair.index)).ToArray(),
            output.Select(ResponseReasoning).OfType<string>().ToArray(),
            ThinkingText: JoinTexts(output.Where(item => Text(item, "type") == "reasoning")
                .SelectMany(item => Items(item, "summary")).Where(item => Text(item, "type") == "summary_text"), "text"));
    }

    private static AiToolCallDelta ResponseTool(JsonElement item, int index) =>
        new(index, Text(item, "call_id"), Text(item, "name"), Text(item, "arguments"));

    private static string? ResponseReasoning(JsonElement item) =>
        Text(item, "type") == "reasoning" && Text(item, "encrypted_content") is { Length: > 0 }
            ? item.GetRawText()
            : null;

    private static AiReplyEvent ClaudeReply(JsonElement root, string? type)
    {
        int index = Count(root, "index") ?? 0;
        switch (type)
        {
            case "message_start":
                var initialUsage = Property(Property(root, "message"), "usage");
                return new("", AnthropicInputTokens(initialUsage), Count(initialUsage, "output_tokens"));
            case "content_block_start":
                var content = Property(root, "content_block");
                if (Text(content, "type") == "tool_use")
                    return new("", ToolCalls: [ClaudeTool(content, index, streaming: true)]);
                return ClaudeBlockReply(content, index);
            case "content_block_delta":
                var delta = Property(root, "delta");
                return Text(delta, "type") switch
                {
                    "input_json_delta" => new("", ToolCalls: [new(index, null, null, Text(delta, "partial_json"))]),
                    "thinking_delta" or "signature_delta" => ClaudeThinkingBlock(index, Text(delta, "thinking"), Text(delta, "signature")),
                    _ => ClaudeTextBlock(index, Text(delta, "text"))
                };
            case "message_delta":
                var updatedUsage = Property(root, "usage");
                return new("", AnthropicInputTokens(updatedUsage), Count(updatedUsage, "output_tokens"));
            case "message":
            case null:
                var resultUsage = Property(root, "usage");
                var parts = Items(root, "content").ToArray();
                var blocks = parts.Select((part, index) => ClaudeBlockReply(part, index)).ToArray();
                return new(string.Concat(blocks.Select(block => block.Delta)), AnthropicInputTokens(resultUsage), Count(resultUsage, "output_tokens"),
                    parts.Select((part, position) => (part, position))
                        .Where(pair => Text(pair.part, "type") == "tool_use")
                        .Select(pair => ClaudeTool(pair.part, pair.position, streaming: false)).ToArray(),
                    ProviderData: blocks.SelectMany(block => block.ProviderData ?? []).ToArray(),
                    ThinkingText: string.Concat(blocks.Select(block => block.ThinkingText)));
            default:
                return new("");
        }
    }

    private static AiToolCallDelta ClaudeTool(JsonElement content, int index, bool streaming) =>
        new(index, Text(content, "id"), Text(content, "name"), ObjectJson(content, "input", emptyAsNull: streaming));

    private static AiReplyEvent ClaudeBlockReply(JsonElement block, int index) => Text(block, "type") switch
    {
        "thinking" => ClaudeThinkingBlock(index, Text(block, "thinking"), Text(block, "signature")),
        "redacted_thinking" => new("", ProviderData:
            [JsonSerializer.Serialize(new { index, type = "redacted_thinking", data = Text(block, "data") }, JsonOptions)]),
        "text" or null => ClaudeTextBlock(index, Text(block, "text")),
        _ => new("")
    };

    private static AiReplyEvent ClaudeThinkingBlock(int index, string? thinking, string? signature) =>
        new("", ProviderData:
            [JsonSerializer.Serialize(new { index, type = "thinking", thinking, signature }, JsonOptions)], ThinkingText: thinking);

    private static AiReplyEvent ClaudeTextBlock(int index, string? text) => string.IsNullOrEmpty(text)
        ? new("")
        : new(text, ProviderData: [JsonSerializer.Serialize(new { index, type = "text", text }, JsonOptions)]);

    private static int? AnthropicInputTokens(JsonElement usage)
    {
        int? count = Count(usage, "input_tokens");
        if (count is null)
            return null;
        long total = (long)count + (Count(usage, "cache_creation_input_tokens") ?? 0) + (Count(usage, "cache_read_input_tokens") ?? 0);
        return (int)Math.Min(int.MaxValue, total);
    }

    private static AiReplyEvent GeminiReply(JsonElement root, int callIndex, int previousCallCount)
    {
        var candidate = Items(root, "candidates").FirstOrDefault();
        var parts = Items(Property(candidate, "content"), "parts").ToArray();
        var calls = parts.Select(part => (call: Property(part, "functionCall"), part))
            .Where(pair => pair.call.ValueKind == JsonValueKind.Object)
            .Select((pair, position) => new AiToolCallDelta(callIndex + position,
                NonEmptyText(pair.call, "id") ?? GeneratedGeminiIdPrefix + (previousCallCount + callIndex + position),
                Text(pair.call, "name"), ObjectJson(pair.call, "args") ?? "{}", Text(pair.part, "thoughtSignature"))).ToArray();
        var usage = Property(root, "usageMetadata");
        int? output = Count(usage, "candidatesTokenCount");
        if (Count(usage, "thoughtsTokenCount") is int thoughts)
            output = (int)Math.Min(int.MaxValue, (long)(output ?? 0) + thoughts);
        return new(JoinTexts(parts.Where(part => Property(part, "thought").ValueKind != JsonValueKind.True), "text"),
            Count(usage, "promptTokenCount"), output, calls,
            ThinkingText: JoinTexts(parts.Where(part => Property(part, "thought").ValueKind == JsonValueKind.True), "text"));
    }

    private static AiReplyEvent BedrockReply(JsonElement root)
    {
        var usage = Property(root, "usage");
        var content = Items(Property(Property(root, "output"), "message"), "content").ToArray();
        var calls = content.Select((part, index) => (call: Property(part, "toolUse"), index))
            .Where(pair => pair.call.ValueKind == JsonValueKind.Object)
            .Select(pair => new AiToolCallDelta(pair.index, Text(pair.call, "toolUseId"),
                Text(pair.call, "name"), ObjectJson(pair.call, "input"))).ToArray();
        var continuation = content.Select((part, index) =>
            BedrockReasoning(Property(part, "reasoningContent"), index, streaming: false)).OfType<string>().ToArray();
        return new(JoinTexts(content, "text"), Count(usage, "inputTokens"), Count(usage, "outputTokens"), calls, continuation,
            ThinkingText: JoinTexts(content.Select(part => Property(Property(part, "reasoningContent"), "reasoningText")), "text"));
    }

    private static string? BedrockReasoning(JsonElement reasoning, int index, bool streaming)
    {
        if (reasoning.ValueKind != JsonValueKind.Object)
            return null;
        var text = streaming ? reasoning : Property(reasoning, "reasoningText");
        return JsonSerializer.Serialize(new
        {
            index,
            text = Text(text, "text"),
            signature = Text(text, "signature"),
            redactedContent = Text(reasoning, "redactedContent")
        }, JsonOptions);
    }

    private static string JoinTexts(IEnumerable<JsonElement> parts, params string[] keys)
    {
        var text = new StringBuilder();
        foreach (var item in parts)
            foreach (var key in keys)
                text.Append(Text(item, key));
        return text.ToString();
    }

    private static JsonElement Property(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement element, string key) =>
        Property(element, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static string? NonEmptyText(JsonElement element, string key) =>
        Text(element, key) is { Length: > 0 } value ? value : null;

    private static int? Count(JsonElement element, string key) =>
        Property(element, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out int count) && count >= 0
            ? count
            : null;

    private static IEnumerable<JsonElement> Items(JsonElement element, string key) =>
        Property(element, key) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray() : [];

    private static string? ObjectJson(JsonElement element, string key, bool emptyAsNull = false) =>
        Property(element, key) is { ValueKind: JsonValueKind.Object } value && (!emptyAsNull || value.EnumerateObject().Any())
            ? value.GetRawText()
            : null;
}
