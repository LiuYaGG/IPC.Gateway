using System.Text.Json.Serialization;
using IPC.Gateway.Ai;

namespace IPC.Gateway.WebHost;

internal sealed record AiPolicy
{
    public bool Enabled { get; init; }
    public bool AllowGeneralChat { get; init; }
    public string NetworkMode { get; init; } = "local";
    public string? DiagnosisModelId { get; init; }
    public string? DiagnosisFallbackId { get; init; }
    public string? AlarmModelId { get; init; }
    public string? AlarmFallbackId { get; init; }
    public bool AutoAlarmSummary { get; init; }
    public int Concurrency { get; init; } = 2;
    public int MaxRequestsPerMinute { get; init; } = 30;
    public int MaxHistoryMinutes { get; init; } = 1440;
}

internal sealed record AiProviderSetting
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string PresetId { get; init; } = "custom";
    public string Protocol { get; init; } = "openai-chat";
    public string Endpoint { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProxyUrl { get; init; }
    public string Model { get; init; } = "";
    public string Scope { get; init; } = "local";
    public string AuthType { get; init; } = "none";
    public bool Enabled { get; init; } = true;
    public int TimeoutSeconds { get; init; } = 60;
    public AiCapabilities Capabilities { get; init; } = new(true, false, false, false);
    public Dictionary<string, string> Options { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public bool HasSecret { get; init; }
    public string? Secret { get; init; }
    public bool ClearSecret { get; init; }
}

internal sealed record AiConfig(long Revision, AiPolicy Policy, AiProviderSetting[] Providers);
internal sealed record AiTestRequest(AiProviderSetting Provider);
internal enum AiResponseLanguage { Chinese, English }

internal sealed record AiChatRequest
{
    public string? SessionId { get; init; }
    public string? ClarificationId { get; init; }
    public string? ProviderId { get; init; }
    public string? TimeZone { get; init; }
    public string Text { get; init; } = "";
    public string? DeviceId { get; init; }
    public string[] TagIds { get; init; } = [];
    public string? AlarmId { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    public bool UseKnowledge { get; init; } = true;
    public bool DeepThinking { get; init; }
    public bool WebSearch { get; init; }
    public bool Structured { get; init; }
    public AiImage? Image { get; init; }
    public AiTableInput? Table { get; init; }
    internal AiResponseLanguage? ResponseLanguage { get; init; }
}

internal sealed record AiTableInput(string FileName, string Base64);

internal sealed record AiClarification(string Id, string Question, string[] Choices, string Status, DateTimeOffset CreatedAt,
    string? NeedsAttachment = null, string? AttachmentKind = null);

internal sealed record AiEvidence(string Kind, string Title, string SourceId, DateTimeOffset? Timestamp,
    string? Path = null, string? DeviceId = null, string? TagId = null, string? Href = null, string Text = "", string? Reference = null,
    string? ChannelId = null, string? GroupId = null);

internal sealed record AiAlarmEntry(string Id, string Title, string Text, DateTimeOffset Timestamp);
internal sealed record AiAlarmSummary(string Id, string Text, string Model, string Scope, DateTimeOffset At);
internal sealed record AiKnowledgeUpload(string Title, string Text);
internal sealed record AiUsage(string Provider, string Model, DateTimeOffset At, long ElapsedMs,
    int? InputTokens, int? OutputTokens, string Status);

internal sealed class GatewayAiException(string code, string message, int status = 400) : Exception(message)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
}
