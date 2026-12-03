using System.Security.Claims;
using System.Text.Json;
using IPC.Gateway.Ai;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiChat
{
    private const string AskUserToolName = "ask_gateway_user";
    private static readonly AiToolDefinition AskUserTool = new(AskUserToolName,
        "Pause the conversation and ask one concise question when a required detail or the user's choice is missing. " +
        "Use up to four distinct short choices when helpful; the user can also type a reply. Never ask for credentials, keys, or tokens. " +
        "Use this tool before performing changes, rather than asking for approval to execute staged operations. It ends this reply.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object", required = new[] { "question" }, additionalProperties = false,
            properties = new
            {
                question = new { type = "string", minLength = 1, maxLength = 1000 },
                choices = new { type = "array", maxItems = 4, items = new { type = "string", minLength = 1, maxLength = 140 } }
            }
        }));

    private static AiClarification ParseClarification(string arguments, DateTimeOffset now)
    {
        using var payload = ReadObject(arguments);
        var root = payload.RootElement;
        if (!root.TryGetProperty("question", out var query) || ReadText(query, 1000) is not { } question ||
            root.EnumerateObject().Any(p => p.Name is not ("question" or "choices"))) throw InvalidClarification();

        string[] choices = [];
        if (root.TryGetProperty("choices", out var options))
        {
            if (options.ValueKind != JsonValueKind.Array || options.GetArrayLength() > 4) throw InvalidClarification();
            choices = options.EnumerateArray().Select(item => ReadText(item, 140) ?? throw InvalidClarification()).ToArray();
            if (choices.Distinct(StringComparer.OrdinalIgnoreCase).Count() != choices.Length) throw InvalidClarification();
        }
        return new(Guid.NewGuid().ToString("N"), question, choices, "pending", now);

        static string? ReadText(JsonElement item, int max) => item.ValueKind == JsonValueKind.String &&
            item.GetString()?.Trim() is { Length: > 0 } value && value.Length <= max &&
            !value.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) && GatewayAiModelData.CleanText(value) == value
                ? value : null;
    }

    private static GatewayAiException InvalidClarification() =>
        new("AI_CLARIFICATION_INVALID", "模型提出的待回复问题格式无效，请重试。", 422);

    private static AiConversationMessage? GetClarificationToAnswer(AiConversation? session, AiChatRequest request,
        ClaimsPrincipal user, string access)
    {
        var available = session?.PendingQuestion is { AccessStamp: { } stamp } pending && stamp == access &&
            pending.Evidence.All(item => GatewayAiAccess.CanReadEvidence(user, item)) ? pending : null;
        if (request.ClarificationId != null && request.ClarificationId != available?.Clarification?.Id)
            throw GatewayAiConversationStore.StaleClarification();

        if (available?.Clarification?.AttachmentKind is { } kind &&
            (kind == "image" && request.Image == null || kind == "table" && request.Table == null))
            throw new GatewayAiException("AI_CLARIFICATION_ATTACHMENT", "请重新附上原任务所需的附件，再回复这条待确认问题。", 422);
        return available;
    }
}
