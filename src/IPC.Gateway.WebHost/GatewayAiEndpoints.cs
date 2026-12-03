using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPC.Gateway.Ai;
using IPC.Gateway.Core.Domain.Users;
using IPC.Gateway.Core.Gateway;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace IPC.Gateway.WebHost;

internal static class GatewayAiAccess
{
    public const string Use = GatewayPermissions.UseAiAssistant;
    public const string Manage = GatewayPermissions.ManageAiConnections;
    public const string Cloud = GatewayPermissions.UseCloudAi;

    public static bool Has(ClaimsPrincipal user, string permission) =>
        user.Identity?.IsAuthenticated == true && user.Identity.AuthenticationType != "GatewayApiToken" &&
        (GatewayAuthEndpoints.IsAdmin(user) || GatewayAuthEndpoints.HasPermission(user, permission));

    public static bool AllowsCloud(ClaimsPrincipal user) => Has(user, Cloud);
    internal static string ReplayStamp(ClaimsPrincipal user)
    {
        var grants = user.Claims.Where(claim => claim.Type is "permission" or ClaimTypes.Role)
            .Select(claim => (claim.Type, claim.Value)).Distinct().OrderBy(claim => claim.Type, StringComparer.Ordinal)
            .ThenBy(claim => claim.Value, StringComparer.Ordinal).Select(claim => new[] { claim.Type, claim.Value });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(grants))));
    }
    public static bool CanReadEvidence(ClaimsPrincipal user, string kind) => kind switch
    {
        "alarm" or "alarm-query" or "history" => GatewayAuthEndpoints.CanViewHistory(user),
        "audit" => GatewayAuthEndpoints.CanViewAudit(user),
        "script-database" => GatewayAuthEndpoints.CanViewScripts(user),
        "trend" or "trend-query" => GatewayAuthEndpoints.CanViewHistory(user) && GatewayAuthEndpoints.CanViewDevices(user),
        "config" or "diagnostic" or "tag" => GatewayAuthEndpoints.CanViewDevices(user),
        "knowledge" or "web" => Has(user, Use),
        _ => false
    };
    public static bool CanReadEvidence(ClaimsPrincipal user, AiEvidence item) => item.Kind == "module"
        ? GatewayAiReadTools.CanReadModule(user, item.SourceId) : CanReadEvidence(user, item.Kind);
}

internal static partial class GatewayAiEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int OperationConfirmationLimit = 100 * 1024;
    private static readonly JsonSerializerOptions ConfirmationJson = new(Json)
    {
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    public static IEndpointRouteBuilder MapGatewayAi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/ai");
        group.MapGet("/presets", (HttpContext ctx) => Execute(ctx, GatewayAiAccess.Manage, () => AiProviders.Presets));
        group.MapGet("/config", (HttpContext ctx, GatewayAiConfig store) =>
            Execute(ctx, GatewayAiAccess.Manage, () => GatewayAiConfig.Public(store.Read())));
        group.MapPut("/config", (HttpContext ctx, GatewayAiConfig store, AiConfig command, IGatewayAuditLogStore audit) =>
            ChangeAsync(ctx, audit, () =>
            {
                if (command.Policy is { Enabled: true, AutoAlarmSummary: true, NetworkMode: "cloud" } policy &&
                    command.Providers?.Any(p => p is { Scope: "cloud" } && p.Id == policy.AlarmModelId) == true &&
                    !GatewayAiAccess.AllowsCloud(ctx.User))
                    throw new GatewayAiException("AI_CLOUD_FORBIDDEN", "启用云端自动报警摘要需要云端模型权限。", 403);
                return store.Save(command);
            }))
            .WithMetadata(new RequestSizeLimitAttribute(1024 * 1024));
        group.MapPost("/test", (HttpContext ctx, GatewayAiChat chat, AiTestRequest request) =>
            ExecuteAsync(ctx, GatewayAiAccess.Manage, async () => Ok(await chat.TestAsync(request, ctx.User, ctx.RequestAborted))))
            .WithMetadata(new RequestSizeLimitAttribute(96 * 1024));
        group.MapGet("/usage", (HttpContext ctx, GatewayAiConversationStore store) =>
            Execute(ctx, GatewayAiAccess.Manage, store.Usage));
        group.MapGet("/available", (HttpContext ctx, GatewayAiConfig store, GatewayAiPluginCompatibility plugins,
            GatewayAiMcpPackages packages, GatewayAiMcpServers mcp) =>
            Execute(ctx, GatewayAiAccess.Use, () => Availability(ctx.User, store.Read(), plugins, packages, mcp)));
        MapPluginEndpoints(group);
        MapMcpEndpoints(group);
        group.MapGet("/sessions", (HttpContext ctx, GatewayAiConversationStore store) =>
            Execute(ctx, GatewayAiAccess.Use, () => store.List(Owner(ctx), GatewayAiAccess.ReplayStamp(ctx.User))
                .Select(s => new { s.Id, Title = GatewayAiDatabaseChatCredentials.Redact(s.Title), s.UpdatedAt, s.PendingClarificationId }).ToArray()));
        group.MapGet("/sessions/{id}", (HttpContext ctx, GatewayAiConversationStore store, GatewayAiOperations operations, GatewayAiFiles files, string id) =>
            Execute(ctx, GatewayAiAccess.Use, () =>
            {
                var owner = Owner(ctx);
                var session = store.Read(owner, id) ?? throw Missing("AI_SESSION_NOT_FOUND", "该会话不存在。");
                string access = GatewayAiAccess.ReplayStamp(ctx.User);
                return session with { Title = GatewayAiDatabaseChatCredentials.Redact(session.Title), Messages = session.Messages.Where(m => (m.AccessStamp == null || m.AccessStamp == access) &&
                        m.Evidence.All(item => GatewayAiAccess.CanReadEvidence(ctx.User, item)))
                    .Select(GatewayAiChat.RedactDatabaseCredentials)
                    .Select(m => m with { AccessStamp = null, ClarificationContext = null, Attachments = m.Attachments == null || !AiFilePlan.Allowed(ctx.User) ? null :
                        m.Attachments.Select(item=>files.ForMessage(ctx.User,owner,item)).ToArray() })
                    .Select(m => m.Operations is not { Length: > 0 } ? m : m with
                    {
                        Operations = m.Operations.Select(op => operations.SavedPreview(ctx.User, owner, op)).OfType<AiOperation>().ToArray()
                    }).ToArray() };
            }));
        group.MapPost("/sessions/{id}/clarifications/{clarificationId}/cancel",
            (HttpContext ctx, GatewayAiConversationStore store, TimeProvider clock, string id, string clarificationId) =>
                Execute(ctx, GatewayAiAccess.Use, () => store.CancelClarification(Owner(ctx), id, clarificationId,
                    GatewayAiAccess.ReplayStamp(ctx.User), clock.GetUtcNow())));
        group.MapDelete("/sessions/{id}", (HttpContext ctx, GatewayAiConversationStore store, GatewayAiOperations operations, string id) =>
            Execute(ctx, GatewayAiAccess.Use, () =>
            {
                var owner = Owner(ctx);
                if (!store.Delete(owner, id)) throw Missing("AI_SESSION_NOT_FOUND", "该会话不存在。");
                operations.Forget(owner, GatewayAiConversationStore.NormalizeId(id));
                return true;
            }));
        group.MapPost("/chat/stream", StreamAsync).WithMetadata(new RequestSizeLimitAttribute(6 * 1024 * 1024));
        group.MapGet("/files/{id}", (HttpContext ctx,GatewayAiFiles files,string id) =>
            Execute(ctx,GatewayAiAccess.Use,()=>files.Status(ctx.User,Owner(ctx),id)));
        group.MapGet("/files/{id}/preview", (HttpContext ctx,GatewayAiFiles files,string id) =>
            Execute(ctx,GatewayAiAccess.Use,()=>files.Preview(ctx.User,Owner(ctx),id)));
        group.MapGet("/files/{id}/download", async (HttpContext ctx,GatewayAiFiles files,string id) =>
        {
            try
            {
                Require(ctx,GatewayAiAccess.Use);
                await files.DownloadAsync(ctx,Owner(ctx),id);
            }
            catch(OperationCanceledException) when(ctx.RequestAborted.IsCancellationRequested) { }
            catch(Exception error) when(!ctx.Response.HasStarted) { await Error(Normalize(error)).ExecuteAsync(ctx); }
        });
        group.MapGet("/operations/{id}", (HttpContext ctx, GatewayAiOperations operations, string id) =>
            Execute(ctx, GatewayAiAccess.Use, () => operations.Read(ctx.User, Owner(ctx), id)));
        group.MapPost("/operations/{id}/execute", (HttpContext ctx, GatewayAiOperations operations, string id) =>
            ExecuteAsync(ctx, GatewayAiAccess.Use, async () =>
            {
                string owner = Owner(ctx);
                var confirmation = await ReadOperationConfirmationAsync(ctx);
                return Ok(await operations.ExecuteWithConfirmationAsync(ctx, owner, id, confirmation));
            })).WithMetadata(new RequestSizeLimitAttribute(OperationConfirmationLimit));
        group.MapGet("/knowledge", (HttpContext ctx, GatewayAiKnowledge store) =>
            Execute(ctx, GatewayAiAccess.Use, store.List, GatewayAiAccess.Manage));
        group.MapGet("/knowledge/{id}", (HttpContext ctx, GatewayAiKnowledge store, string id) =>
            Execute(ctx, GatewayAiAccess.Use, () => store.Get(id) ?? throw Missing("AI_KNOWLEDGE_NOT_FOUND", "该资料不存在。"), GatewayAiAccess.Manage));
        group.MapPost("/knowledge", (HttpContext ctx, GatewayAiKnowledge store, AiKnowledgeUpload command, IGatewayAuditLogStore audit) =>
            ChangeAsync(ctx, audit, () => store.Save(command.Title, command.Text)))
            .WithMetadata(new RequestSizeLimitAttribute(1024 * 1024));
        group.MapPut("/knowledge/{id}", (HttpContext ctx, GatewayAiKnowledge store, string id, AiKnowledgeUpload command, IGatewayAuditLogStore audit) =>
            ChangeAsync(ctx, audit, () => store.Update(id, command.Title, command.Text) ?? throw Missing("AI_KNOWLEDGE_NOT_FOUND", "该资料不存在。")))
            .WithMetadata(new RequestSizeLimitAttribute(1024 * 1024));
        group.MapDelete("/knowledge/{id}", (HttpContext ctx, GatewayAiKnowledge store, string id, IGatewayAuditLogStore audit) =>
            ChangeAsync(ctx, audit, () => store.Delete(id) ? true : throw Missing("AI_KNOWLEDGE_NOT_FOUND", "该资料不存在。")));
        group.MapGet("/alarm-summaries/{id}", (HttpContext ctx, GatewayAiConversationStore store, string id) =>
            Execute(ctx, GatewayAiAccess.Use, () =>
            {
                if (!GatewayAuthEndpoints.CanViewHistory(ctx.User)) throw Forbidden();
                return id.Length <= 128 && store.ReadSummary(id) is { } summary ? summary :
                    throw Missing("AI_ALARM_SUMMARY_NOT_FOUND", "该报警暂时没有模型摘要。");
            }));
        return app;
    }

    private static async Task<AiOperationConfirmation?> ReadOperationConfirmationAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.ContentLength == 0 || context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false) return null;
        if (request.ContentLength > OperationConfirmationLimit) throw new GatewayAiException("AI_OPERATION_INPUT", "操作确认数据超出长度限制。", 413);
        if (!request.HasJsonContentType()) throw new GatewayAiException("AI_OPERATION_INPUT", "操作确认数据必须为 JSON。", 415);
        try
        {
            return await request.ReadFromJsonAsync<AiOperationConfirmation>(ConfirmationJson, context.RequestAborted);
        }
        catch (Exception error) when (error is JsonException or BadHttpRequestException)
        {
            throw new GatewayAiException("AI_OPERATION_INPUT", "操作确认数据格式无效。", 400);
        }
    }

    private static object Availability(ClaimsPrincipal user, AiConfig config, GatewayAiPluginCompatibility plugins,
        GatewayAiMcpPackages packages, GatewayAiMcpServers mcp)
    {
        var policy = config.Policy;
        var providers = config.Providers.Where(p => p.Enabled && GatewayAiChat.CanUse(policy, p, GatewayAiAccess.AllowsCloud(user))).ToArray();
        var diagnosis = providers.FirstOrDefault(p => p.Id == policy.DiagnosisModelId);
        var alarm = string.IsNullOrEmpty(policy.AlarmModelId) ? diagnosis :
            providers.FirstOrDefault(p => p.Id == policy.AlarmModelId);
        bool Vision(AiProviderSetting? p) => p?.Capabilities.Vision == true;
        bool Thinking(AiProviderSetting? p) => p != null && GatewayAiChat.ThinkingProfile(p) != null;
        var installed = policy.Enabled && AiFilePlan.Allowed(user) ? plugins.Installed() : [];
        var remoteTools = policy.Enabled ? mcp.Matched(user, policy) : [];
        bool excelMcp = policy.Enabled && AiFilePlan.Allowed(user) && packages.IsExcelEnabled;
        return new
        {
            policy.Enabled, policy.NetworkMode, diagnosisAvailable = policy.Enabled && diagnosis is not null,
            vision = Vision(diagnosis), structured = diagnosis?.Capabilities.Json == true, defaultScope = diagnosis?.Scope,
            alarmAvailable = policy.Enabled && alarm is not null, alarmScope = alarm?.Scope,
            alarmVision = Vision(alarm), alarmStructured = alarm?.Capabilities.Json == true,
            thinking = Thinking(diagnosis), alarmThinking = Thinking(alarm),
            webSearch = GatewayAiChat.SupportsWebSearch(diagnosis), alarmWebSearch = GatewayAiChat.SupportsWebSearch(alarm),
            knowledge = policy.Enabled, defaultModelId = diagnosis?.Id, alarmModelId = alarm?.Id,
            models = providers.Select(p => new
            {
                p.Id, p.Name, p.Model, p.Scope, thinking = Thinking(p), webSearch = GatewayAiChat.SupportsWebSearch(p),
                capabilities = p.Capabilities with { Vision = Vision(p) },
                plugins = MatchedTools(p)
            }).ToArray()
        };

        object[] MatchedTools(AiProviderSetting provider)
        {
            bool mcpCapable = GatewayAiMcpServers.CanCall(provider);
            var documentTools = plugins.Match(provider, installed)
                .Where(plugin => !excelMcp || !mcpCapable || plugin.Manifest.Format != "xlsx")
                .Select(plugin => (object)new { plugin.Manifest.Id, plugin.Manifest.Name, plugin.Manifest.Format });
            if (!mcpCapable) return documentTools.ToArray();
            if (excelMcp) documentTools = documentTools.Append(new { id = GatewayAiMcpPackages.ExcelId, name = "Excel MCP Server", format = "xlsx" });
            return [.. documentTools, .. remoteTools];
        }
    }

    private static async Task StreamAsync(HttpContext context, GatewayAiChat chat, AiChatRequest request)
    {
        var response = context.Response;
        var token = context.RequestAborted;
        using var writing = new SemaphoreSlim(1);
        using var streaming = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task heartbeat = Task.CompletedTask;
        try
        {
            Require(context, GatewayAiAccess.Use);
            var preferences = request with { ResponseLanguage = PreferredResponseLanguage(context.Request) };
            await chat.RunAsync(context.User, Owner(context), preferences, SendAsync, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            var fault = Normalize(error);
            if (!response.HasStarted) await Error(fault).ExecuteAsync(context);
            else await SendAsync("error", new { message = fault.Message, code = fault.Code }, token);
        }
        finally
        {
            await streaming.CancelAsync();
            await heartbeat;
        }

        async ValueTask SendAsync(string name, object data, CancellationToken signal)
        {
            await writing.WaitAsync(signal);
            try
            {
                if (!response.HasStarted)
                {
                    response.ContentType = "text/event-stream; charset=utf-8";
                    response.Headers.CacheControl = "no-cache, no-transform";
                    response.Headers["X-Accel-Buffering"] = "no";
                    context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                }
                await response.WriteAsync($"event: {name}\ndata: {JsonSerializer.Serialize(data, Json)}\n\n", signal);
                await response.Body.FlushAsync(signal);
                if (name == "session") heartbeat = HeartbeatAsync();
            }
            finally { writing.Release(); }
        }

        async Task HeartbeatAsync()
        {
            var signal = streaming.Token;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(12));
            try
            {
                while (await timer.WaitForNextTickAsync(signal))
                {
                    await writing.WaitAsync(signal);
                    try { await response.WriteAsync(": keep-alive\n\n", signal); await response.Body.FlushAsync(signal); }
                    finally { writing.Release(); }
                }
            }
            catch (OperationCanceledException) when (signal.IsCancellationRequested) { }
            catch (IOException) { }
        }
    }

    internal static AiResponseLanguage? PreferredResponseLanguage(HttpRequest request)
    {
        foreach (var preference in request.GetTypedHeaders().AcceptLanguage
            .Where(item => item.Quality is null or > 0).OrderByDescending(item => item.Quality ?? 1))
        {
            string language = preference.Value.ToString();
            if (language.Equals("zh", StringComparison.OrdinalIgnoreCase) || language.StartsWith("zh-", StringComparison.OrdinalIgnoreCase))
                return AiResponseLanguage.Chinese;
            if (language.Equals("en", StringComparison.OrdinalIgnoreCase) || language.StartsWith("en-", StringComparison.OrdinalIgnoreCase))
                return AiResponseLanguage.English;
        }
        return null;
    }

    private static IResult Execute<T>(HttpContext context, string permission, Func<T> action, string? alternate = null)
    {
        try { if (alternate is null || !GatewayAiAccess.Has(context.User, alternate)) Require(context, permission); return Ok(action()); }
        catch (Exception error) { return Error(Normalize(error)); }
    }

    private static async Task<IResult> ExecuteAsync(HttpContext context, string permission, Func<Task<IResult>> action)
    {
        try { Require(context, permission); return await action(); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.StatusCode(499); }
        catch (Exception error) { return Error(Normalize(error)); }
    }

    private static Task<IResult> ChangeAsync<T>(HttpContext context, IGatewayAuditLogStore audit, Func<T> action) =>
        ExecuteAsync(context, GatewayAiAccess.Manage, async () =>
        {
            var result = action();
            var record = GatewayConfigurationEndpoints.CreateConfigurationAuditEvent(context, "Success", "");
            record.Target = "智能助手配置";
            await GatewayAuditLog.WriteConfigurationChangeAsync(record, audit);
            return Ok(result);
        });

    private static string Owner(HttpContext ctx) => ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw Forbidden();
    private static void Require(HttpContext ctx, string permission)
    {
        if (!GatewayAiAccess.Has(ctx.User, permission)) throw Forbidden();
    }

    private static GatewayAiException Normalize(Exception error) => error switch
    {
        GatewayAiException known => known,
        ArgumentException arg => new("AI_INPUT_INVALID", arg.Message),
        InvalidOperationException { Message: "HA_NOT_ACTIVE" } => new("AI_HA_CHANGED", "网关主备角色已变化，请重试。", 409),
        _ => new("AI_SERVICE_UNAVAILABLE", "智能助手暂时不可用，请检查网关配置、存储和模型连接。", 503)
    };
    private static GatewayAiException Forbidden() => new("AI_FORBIDDEN", "当前账号没有执行此操作的权限。", 403);
    private static GatewayAiException Missing(string code, string message) => new(code, message, 404);
    private static IResult Ok<T>(T data) => Results.Ok(new { success = true, data });
    private static IResult Error(GatewayAiException fault) => Results.Json(new { success = false, errorCode = fault.Code, errorMessage = fault.Message }, statusCode: fault.Status);
}
