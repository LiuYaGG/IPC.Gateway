using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPC.Gateway.Core.Infrastructure.Persistence;

namespace IPC.Gateway.WebHost;

internal sealed record AiConversationMessage(string Role, string Text, AiEvidence[] Evidence, AiOperation[]? Operations = null,
    string? AccessStamp = null, AiFileAttachment[]? Attachments = null, AiClarification? Clarification = null,
    AiClarificationContext? ClarificationContext = null);
internal sealed record AiClarificationContext(string OriginalRequest, DateTimeOffset RequestedAt, string? DeviceId,
    string[] TagIds, string? AlarmId, DateTimeOffset? From, DateTimeOffset? To, string? TimeZone);
internal sealed record AiConversation(string Id, string Title, DateTimeOffset UpdatedAt, string Scope,
    long PolicyRevision, AiConversationMessage[] Messages)
{
    internal AiConversationMessage? PendingQuestion => Messages.LastOrDefault() is { Clarification.Status: "pending" } message ? message : null;

    internal AiConversation ResolveQuestion(string status) => PendingQuestion is { Clarification: { } question } message
        ? this with { Messages = [.. Messages[..^1], message with { Clarification = question with { Status = status }, ClarificationContext = null }] }
        : this;
}

internal sealed class GatewayAiConversationStore(IConfiguration configuration, GatewayAiArchive archive)
{
    private const int MaxRecordBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root = ResolveStorage(configuration);
    private readonly ConcurrentDictionary<string, byte> _busy = new();
    private readonly object _usageGate = new();
    private readonly Queue<AiUsage> _usage = new();
    private readonly object _diskGate = new();

    private static string ResolveStorage(IConfiguration configuration)
    {
        string? configured = configuration["Gateway:Ai:ConversationDirectory"];
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured, AppContext.BaseDirectory);
        string history = Path.GetFullPath(configuration["Gateway:History:Directory"] ?? "Data/History", AppContext.BaseDirectory);
        return Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(history)) ?? AppContext.BaseDirectory, "Ai");
    }

    internal static string NormalizeId(string? id)
    {
        if (!Guid.TryParse(id, out var guid) || guid == Guid.Empty)
            throw new GatewayAiException("AI_SESSION_INVALID", "会话标识无效。");
        return guid.ToString("N");
    }

    public AiConversation? Read(string user, string id)
    {
        string key = NormalizeId(id);
        var payload = archive.ReadSession(Hash(user), key);
        if (payload == null && File.Exists(SessionPath(user, key)))
        {
            ImportLegacy(Hash(user), SessionPath(user, key));
            payload = archive.ReadSession(Hash(user), key);
        }
        return payload == null ? null : JsonSerializer.Deserialize<AiConversation>(payload, Json);
    }

    internal IReadOnlyList<(string Id, string Title, DateTimeOffset UpdatedAt, string? PendingClarificationId)> List(string user, string accessStamp)
    {
        string account = Hash(user);
        string path = UserPath(user);
        if (Directory.Exists(path))
            foreach (string file in Directory.EnumerateFiles(path, "*.json")) ImportLegacy(account, file);
        return archive.SessionHeadersWithClarifications(account, accessStamp);
    }

    internal void ImportLegacyFiles(CancellationToken ct)
    {
        string root = Path.Combine(_root, "Conversations");
        if (!Directory.Exists(root)) return;
        foreach (string directory in Directory.EnumerateDirectories(root))
        {
            string owner = Path.GetFileName(directory);
            if (owner.Length != 64 || !owner.All(Uri.IsHexDigit)) continue;
            foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
            {
                ct.ThrowIfCancellationRequested();
                ImportLegacy(owner, file);
            }
        }
    }

    private void ImportLegacy(string account, string file)
    {
        lock (_diskGate)
        {
            var old = ReadFile<AiConversation>(file);
            if (old == null || !string.Equals(NormalizeId(old.Id), Path.GetFileNameWithoutExtension(file), StringComparison.OrdinalIgnoreCase)) return;
            archive.SaveSession(account, NormalizeId(old.Id), old.Title, old.UpdatedAt.ToUnixTimeMilliseconds(),
                JsonSerializer.SerializeToUtf8Bytes(old,Json), import:true);
            File.Move(file, file + ".migrated", overwrite:true);
        }
    }

    public IDisposable Begin(string user, string id)
    {
        var path = SessionPath(user, id);
        if (!_busy.TryAdd(path, 0))
            throw new GatewayAiException("AI_SESSION_BUSY", "该会话正在生成回复。", 409);
        return new SessionLock(_busy, path);
    }

    public void Save(string user, AiConversation data)
    {
        lock (_diskGate)
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(data, Json);
            while (payload.Length > MaxRecordBytes && data.Messages.Length > 2)
            {
                data = data with { Messages = data.Messages[2..] };
                payload = JsonSerializer.SerializeToUtf8Bytes(data, Json);
            }
            if (payload.Length > MaxRecordBytes)
                throw new GatewayAiException("AI_SESSION_LIMIT", "本次会话记录超过存储上限。");
            try
            {
                var marker = data.PendingQuestion is { Clarification: { } question, AccessStamp: { } stamp }
                    ? new AiArchiveClarification(question.Id, stamp) : null;
                archive.SaveSession(Hash(user), NormalizeId(data.Id), data.Title, data.UpdatedAt.ToUnixTimeMilliseconds(), payload,
                    clarification: marker);
            }
            catch (InvalidOperationException ex) when (ex.Message == "AI_SESSION_LIMIT")
            { throw new GatewayAiException("AI_SESSION_LIMIT","会话数量已达到 200，请删除不需要的会话再新建。",409); }
        }
    }

    public bool Delete(string user, string id)
    {
        using var lease = Begin(user, id);
        var file = SessionPath(user,id);
        if (File.Exists(file)) ImportLegacy(Hash(user),file);
        return archive.DeleteSession(Hash(user),NormalizeId(id));
    }

    internal AiClarification CancelClarification(string owner, string sessionId, string clarificationId, string accessStamp,
        DateTimeOffset now)
    {
        using var lease = Begin(owner, sessionId);
        var session = Read(owner, sessionId) ?? throw new GatewayAiException("AI_SESSION_NOT_FOUND", "该会话不存在。", 404);
        if (session.Messages.LastOrDefault() is not { Clarification: { } question } message ||
            message.AccessStamp != accessStamp || question.Id != clarificationId || question.Status == "answered")
            throw StaleClarification();
        if (question.Status == "canceled") return question;
        Save(owner, session.ResolveQuestion("canceled") with { UpdatedAt = now });
        return question with { Status = "canceled" };
    }

    internal static GatewayAiException StaleClarification() =>
        new("AI_CLARIFICATION_STALE", "这条待回复问题已处理或已失效，请刷新会话。", 409);

    public AiAlarmSummary? ReadSummary(string id) => ReadFile<AiAlarmSummary>(AlarmPath(id));
    public void SaveSummary(AiAlarmSummary summary)
    {
        lock (_diskGate)
        {
            string path = AlarmPath(summary.Id);
            WriteFile(path, JsonSerializer.SerializeToUtf8Bytes(summary, Json));
            foreach (var old in new DirectoryInfo(Path.GetDirectoryName(path)!).EnumerateFiles("*.json")
                         .OrderByDescending(f => f.LastWriteTimeUtc).Skip(1000))
                old.Delete();
        }
    }

    public AiUsage[] Usage()
    {
        lock (_usageGate) return _usage.Reverse().ToArray();
    }

    public void AddUsage(AiUsage usage)
    {
        lock (_usageGate)
        {
            _usage.Enqueue(usage);
            if (_usage.Count > 200) _usage.Dequeue();
        }
    }

    private string SessionPath(string user, string id) => Path.Combine(UserPath(user), NormalizeId(id) + ".json");
    private string UserPath(string user) => Path.Combine(_root, "Conversations", Hash(user));
    private string AlarmPath(string id) => Path.Combine(_root, "AlarmSummaries", Hash(id) + ".json");
    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static T? ReadFile<T>(string path) where T : class
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > MaxRecordBytes) throw new InvalidDataException("AI record exceeds the supported size.");
            return JsonSerializer.Deserialize<T>(file, Json);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void WriteFile(string path, byte[] payload)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(payload);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private sealed class SessionLock(ConcurrentDictionary<string, byte> busy, string path) : IDisposable
    {
        public void Dispose() => busy.TryRemove(path, out _);
    }
}
