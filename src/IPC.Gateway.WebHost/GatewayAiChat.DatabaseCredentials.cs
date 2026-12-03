using Microsoft.Extensions.Caching.Memory;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiChat
{
    private readonly MemoryCache _databasePasswordContinuations = new(new MemoryCacheOptions { SizeLimit = 128 });

    private sealed record DatabasePasswordContinuation(string Owner, string Session, string Access, long Policy, long Epoch, string Question);

    private static (string? Password, string? Preview) ReadLegacyDatabasePassword(AiConversation? session, string access)
    {
        if (session?.Messages is not [.., { Role: "user" } question, { Role: "assistant" } answer] ||
            question.AccessStamp != access || answer.AccessStamp != access ||
            answer.Operations is not [var operation] || operation.Kind is not ("script-connection-create" or "script-connection-update") ||
            operation.ConnectionCredentialFields?.Contains("password") != true)
            return default;

        string? preview = operation.Details.FirstOrDefault(detail => detail.Label is "连接字符串预览" or "Connection string preview")?.After;
        if (preview == null) return default;
        GatewayAiDatabaseChatCredentials.Redact(question.Text, out string? password);
        return password == null ? default : (password, preview);
    }

    internal static AiConversationMessage RedactDatabaseCredentials(AiConversationMessage message) => message with
    {
        Text = GatewayAiDatabaseChatCredentials.Redact(message.Text),
        ClarificationContext = message.ClarificationContext is { } context
            ? context with { OriginalRequest = GatewayAiDatabaseChatCredentials.Redact(context.OriginalRequest) }
            : null
    };

    public void Dispose() => _databasePasswordContinuations.Dispose();
}
