using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using IPC.Gateway.Core.Domain.Users;
using IPC.Gateway.Core.Gateway;
using IPC.Gateway.HighAvailability;
using IPC.Gateway.Scripting.Application;
using IPC.Plc.Communication.Core;
using IPC.Runtime.Configuration;

namespace IPC.Gateway.WebHost;

internal sealed record AiOperationDetail(string Label, string? Before = null, string? After = null);
internal sealed record AiOperation(string Id, string Kind, string Title, string Summary, string? Target, string Status,
    string Mode, string? View, DateTimeOffset ExpiresAt, AiOperationDetail[] Details, object? Data = null, object? Result = null,
    string? ReplacesId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ConnectionCredentialFields = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? SqlServerTrustCertificate = null);

internal sealed class AiOperationConfirmation
{
    public string? UserName { get; init; }
    public bool? TrustServerCertificate { get; init; }
}

internal sealed partial class GatewayAiOperations(IServiceProvider services, GatewayAiConfig configuration,
    GatewayHaClient ha, TimeProvider clock, ILogger<GatewayAiOperations> logger)
{
    private const int MaxPendingPerUser = 30;
    private const int MaxStored = 500;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private GatewayCoreService Gateway => services.GetRequiredService<GatewayCoreService>();

    private sealed record ActionTarget(string ChannelId, string DeviceId, string? GroupId, string? TagId, string Revision);
    private sealed record Entry(string Owner, string Session, long Epoch, long PolicyRevision, AiOperation Operation,
        Func<ClaimsPrincipal, bool> Authorized, ActionTarget? Target, int? ScanRate, bool English,
        GatewayAiDraftRevision? Draft = null, string? DraftProjectRevision = null, string? ReplacesId = null,
        Func<HttpContext, CancellationToken, Task<IResult>>? Handler = null,
        Func<string, CancellationToken, Task<IResult>>? ConnectionHandler = null,
        PreparedScriptConnection? ConnectionPlan = null);

    private sealed record Destination(string View, string Chinese, string English, Func<ClaimsPrincipal, bool> Permission);

    private static readonly Destination[] Destinations =
    [
        new("devices", "设备管理", "Device management", GatewayAuthEndpoints.CanViewDevices),
        new("flowRules", "规则引擎", "Rule engine", GatewayAuthEndpoints.CanViewFlowRules),
        new("scripts", "脚本中心", "Scripts", GatewayAuthEndpoints.CanViewScripts),
        new("protocolDiagnostics", "协议诊断", "Protocol diagnostics", GatewayAuthEndpoints.CanRunProtocolDiagnostics),
        new("mqtt", "MQTT", "MQTT", GatewayAuthEndpoints.CanViewMqtt),
        new("opcUa", "OPC UA", "OPC UA", GatewayAuthEndpoints.CanViewOpcUa),
        new("history", "历史库", "History", GatewayAuthEndpoints.CanViewHistory),
        new("audit", "审计日志", "Audit log", GatewayAuthEndpoints.CanViewAudit),
        new("maintenance", "安装升级", "Maintenance", GatewayAuthEndpoints.CanViewMaintenance),
        new("highAvailability", "高可用", "High availability", u => GatewayAiAccess.Has(u, GatewayPermissions.ViewHa)),
        new("users", "人员管理", "Users", GatewayAuthEndpoints.CanViewUsers),
        new("roles", "角色管理", "Roles", GatewayAuthEndpoints.CanViewRoles),
        new("permissions", "权限分配", "Permissions", GatewayAuthEndpoints.CanViewPermissions),
        new("security", "工业安全", "Security", GatewayAuthEndpoints.CanViewSecurity),
        new("models", "模型中心", "Model center", GatewayAuthEndpoints.CanViewModels),
        new("aiConfig", "大模型配置", "AI settings", u => GatewayAiAccess.Has(u, GatewayAiAccess.Manage)),
        new("dashboard", "运行总览", "Dashboard", GatewayAuthEndpoints.CanViewDashboard),
        new("topology", "设备拓扑", "Topology", GatewayAuthEndpoints.CanViewTopology),
        new("bigScreen", "大屏总览", "Overview screen", GatewayAuthEndpoints.CanViewBigScreen)
    ];

    public AiOperation AddDraft(ClaimsPrincipal user, string owner, string session, long policyRevision,
        string kind, GatewayAiDraft draft, bool english, string? replacesId = null)
    {
        bool Allowed(ClaimsPrincipal u) => kind switch
        {
            "rule-draft" => GatewayAuthEndpoints.CanViewFlowRules(u) && GatewayAuthEndpoints.CanCreateFlowRule(u) &&
                GatewayAuthEndpoints.CanViewDevices(u),
            "script-draft" => GatewayAuthEndpoints.CanViewScripts(u) && GatewayAuthEndpoints.CanEditScripts(u),
            _ => false
        };
        if (!Allowed(user)) throw Forbidden();
        lock (_gate)
        {
            if (draft.ProjectRevision is { } projectRevision && Gateway.ProjectRevision != projectRevision) throw Stale();
            Entry? previous = replacesId == null ? null : RevisionEntry(user, owner, session, kind, replacesId);
            if (replacesId != null && previous == null) throw Stale();
            if (previous != null)
                _entries[previous.Operation.Id] = previous with { Operation = previous.Operation with { Status = "superseded" } };
            try
            {
                return Store(owner, session, policyRevision, Create(kind, draft.Title, draft.Summary, null, "draft",
                    draft.View, draft.Details.Select(detail => new AiOperationDetail(detail)).ToArray(), draft.Data) with
                    { ReplacesId = previous?.Operation.Id },
                    Allowed, null, null, english, draft.Revision, draft.ProjectRevision, previous?.Operation.Id);
            }
            catch
            {
                if (previous != null) _entries[previous.Operation.Id] = previous;
                throw;
            }
        }
    }

    public GatewayAiDraftRevision? GetDraftForRevision(ClaimsPrincipal user, string owner, string session, string kind,
        string latestOperationId)
    {
        lock (_gate) return RevisionEntry(user, owner, session, kind, latestOperationId)?.Draft;
    }

    private Entry? RevisionEntry(ClaimsPrincipal user, string owner, string session, string kind, string id) =>
        _entries.TryGetValue(id, out var entry) && entry.Owner == owner && entry.Session == session &&
        entry.Operation.Kind == kind && entry.Operation.Status == "ready" && entry.Authorized(user) && IsCurrent(entry)
            ? entry : null;

    public void DiscardProposals(string owner, string session, IEnumerable<string> ids)
    {
        lock (_gate)
        {
            foreach (string id in ids.Reverse())
            {
                if (!_entries.TryGetValue(id, out var entry) || entry.Owner != owner || entry.Session != session ||
                    entry.Operation.Status != "ready") continue;
                _entries.Remove(id);
                if (entry.ReplacesId is { } previousId && _entries.TryGetValue(previousId, out var previous) &&
                    previous.Owner == owner && previous.Session == session && previous.Operation.Status == "superseded")
                    _entries[previousId] = previous with { Operation = previous.Operation with { Status = "ready" } };
            }
        }
    }

    public AiOperation Read(ClaimsPrincipal user, string owner, string id)
    {
        var entry = Find(owner, id);
        if (!entry.Authorized(user)) throw Forbidden();
        if (entry.Operation.Status == "ready" && !IsCurrent(entry)) return Expired(entry.Operation);
        return Public(entry.Operation);
    }

    public AiOperation? SavedPreview(ClaimsPrincipal user, string owner, AiOperation snapshot)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(snapshot.Id, out var entry) || entry.Owner != owner)
                return null;
            if (!entry.Authorized(user)) return null;
            return snapshot with
            {
                Status = entry.Operation.Status == "ready" && !IsCurrent(entry) ? "expired" : entry.Operation.Status,
                SqlServerTrustCertificate = entry.Operation.SqlServerTrustCertificate
            };
        }
    }

    public Task<AiOperation> ExecuteAsync(HttpContext context, string owner, string id) =>
        ExecuteWithConfirmationAsync(context, owner, id, null);

    internal async Task<AiOperation> ExecuteWithConfirmationAsync(HttpContext context, string owner, string id, AiOperationConfirmation? confirmation)
    {
        Entry entry;
        string? connectionString;
        lock (_gate)
        {
            entry = Find(owner, id);
            if (!entry.Authorized(context.User)) throw Forbidden();
            if (entry.Operation.Mode != "execute")
                throw new GatewayAiException("AI_OPERATION_REQUIRES_EDITOR", "请在原有界面检查并保存。", 409);
            if (entry.Operation.Status != "ready") return Public(entry.Operation);
            if (!IsCurrent(entry)) return Expired(entry.Operation);
            connectionString = ResolveConnectionString(entry, confirmation);
            entry = entry with { ConnectionPlan = null };
            if (confirmation?.TrustServerCertificate is { } trust)
                entry = entry with { Operation = entry.Operation with { SqlServerTrustCertificate = trust } };
            _entries[entry.Operation.Id] = entry with { Operation = entry.Operation with { Status = "running" } };
        }

        var audit = GatewayConfigurationEndpoints.CreateConfigurationAuditEvent(context, "Success", "");
        audit.Target = $"AI assistant · {entry.Operation.Kind} · {entry.Operation.Target}";
        if (entry.ConnectionHandler != null)
        {
            audit.RequestBodySha256 = string.Empty;
            audit.RequestContentLength = 0;
        }
        AiOperation result;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        try
        {
            if (!IsCurrent(entry)) throw Stale();
            context.RequestAborted.ThrowIfCancellationRequested();
            if (entry.ConnectionHandler != null)
                result = OperationResult(entry, await entry.ConnectionHandler(connectionString!, timeout.Token));
            else if (entry.Handler != null)
                result = OperationResult(entry, await entry.Handler(context, timeout.Token));
            else
            {
                var project = Gateway.GetProjectWithRevision(out string revision);
                if (revision != entry.Target!.Revision) throw Stale();
                result = entry.ScanRate is { } rate
                    ? await ApplyScanRateAsync(entry, rate, timeout.Token)
                    : await DiagnoseAsync(context, entry, project);
            }
        }
        catch (GatewayAiException ex)
        {
            result = entry.Operation with { Status = "failed", Result = new { ex.Code, ex.Message } };
        }
        catch (ScriptConfigurationChangedException)
        {
            result = entry.Operation with { Status = "failed", Result = new { Stale().Code, Stale().Message } };
        }
        catch (OperationCanceledException)
        {
            result = entry.Operation with { Status = "unknown", Result = new { message = entry.English
                ? "The request was interrupted. Verify the current state before retrying." : "请求已中断，请核对当前状态后再试。" } };
        }
        catch (Exception error)
        {
            logger.LogWarning("Assistant operation {Operation} ended with {ErrorType}.", entry.Operation.Kind, error.GetType().Name);
            result = entry.Operation with { Status = "unknown", Result = new { message = entry.English
                ? "Could not verify the result. Check the corresponding gateway page." : "未能确认结果，请到对应的网关界面核对。" } };
        }
        finally { connectionString = null; }

        lock (_gate) _entries[entry.Operation.Id] = entry with { Operation = result };
        audit.Outcome = result.Status switch { "succeeded" => "Success", "unknown" => "Unknown", _ => "Failed" };
        audit.ErrorMessage = result.Status == "succeeded" ? "" : result.Status;
        try { await GatewayAuditLog.WriteConfigurationChangeAsync(audit, services.GetRequiredService<IGatewayAuditLogStore>()); }
        catch (Exception error) { logger.LogError("Assistant operation audit failed with {ErrorType}.", error.GetType().Name); }
        return Public(result);
    }

    public AiOperation AddConfirmedOperation(string owner, string session, long policyRevision, string kind,
        string title, string summary, string target, string view, AiOperationDetail[] details,
        Func<ClaimsPrincipal, bool> authorized, bool english, string? expectedProjectRevision,
        Func<HttpContext, CancellationToken, Task<IResult>>? execute,
        Func<string, CancellationToken, Task<IResult>>? executeWithConnectionString = null,
        PreparedScriptConnection? connectionPlan = null)
    {
        if (expectedProjectRevision != null && Gateway.ProjectRevision != expectedProjectRevision) throw Stale();
        return Store(owner, session, policyRevision, Create(kind, title, summary, target, "execute", view, details) with
        {
            ConnectionCredentialFields = connectionPlan?.RequiresUserName == true ? ["userName"] : null,
            SqlServerTrustCertificate = connectionPlan?.SqlServerTrustCertificate
        }, authorized, null, null, english, draftProjectRevision: expectedProjectRevision, handler: execute,
            connectionHandler: executeWithConnectionString, connectionPlan: connectionPlan);
    }

    private static string? ResolveConnectionString(Entry entry, AiOperationConfirmation? confirmation)
    {
        string? userName = confirmation?.UserName;
        bool? trust = confirmation?.TrustServerCertificate;
        var plan = entry.ConnectionPlan;
        if (plan != null)
        {
            if ((trust.HasValue && !plan.SqlServerTrustCertificate.HasValue) ||
                (userName != null && !plan.RequiresUserName))
                throw UnexpectedCredentials(entry.English);
            try { return plan.Build(userName, trust); }
            catch (ArgumentException) { throw UnexpectedCredentials(entry.English); }
        }

        if (userName != null || trust.HasValue) throw UnexpectedCredentials(entry.English);
        return null;
    }

    private static GatewayAiException UnexpectedCredentials(bool english) => new("AI_OPERATION_CREDENTIALS_INVALID", english ?
        "Unexpected database credential fields for this operation." : "此操作收到的数据库凭据字段无效。", 422);

    private static AiOperation OperationResult(Entry entry, IResult response)
    {
        int status = (response as IStatusCodeHttpResult)?.StatusCode ?? 200;
        object? body = (response as IValueHttpResult)?.Value;
        return entry.Operation with
        {
            Status = status == 504 ? "unknown" : status < 400 ? "succeeded" : "failed",
            Result = body
        };
    }

    public void Forget(string owner, string session)
    {
        lock (_gate)
            foreach (var item in _entries.Values.Where(e => e.Owner == owner && e.Session == session &&
                         e.Operation.Status != "running").ToArray())
                _entries.Remove(item.Operation.Id);
    }

    private async Task<AiOperation> ApplyScanRateAsync(Entry entry, int rate, CancellationToken token)
    {
        var target = entry.Target!;
        await Gateway.MutateDeviceProjectAsync(project =>
        {
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(entry) || Gateway.ProjectRevision != target.Revision) throw Stale();
            var device = FindDevice(project, target);
            if (target.TagId != null)
            {
                var tag = FindTag(device, target) ?? throw Stale();
                tag.ScanRateMs = rate;
            }
            else if (target.GroupId != null)
            {
                var group = device.Groups.SingleOrDefault(g => g.Id == target.GroupId) ?? throw Stale();
                group.ScanRateMs = rate;
            }
            else device.DefaultScanRateMs = rate;
            return true;
        });
        return entry.Operation with { Status = "succeeded", Result = new { scanRateMs = rate } };
    }

    private async Task<AiOperation> DiagnoseAsync(HttpContext context, Entry entry, ProjectConfig project)
    {
        var device = FindDevice(project, entry.Target!);
        var request = new ProtocolDiagnosticRequest
        {
            Connection = Connection(device),
            Operation = entry.Operation.Kind switch { "plc-read" => "read", "plc-batch" => "batch", _ => "connect" },
            Items = ((ActionTarget[])entry.Operation.Data!).Select(target =>
            {
                var tag = FindTag(device, target);
                if (!CanRead(tag)) throw Stale();
                return new ProtocolDiagnosticItem { Address = tag!.Address, DataType = tag.DataType,
                    ElementCount = tag.ElementCount, ElementOffset = tag.ElementOffset };
            }).ToList()
        };
        if (!IsCurrent(entry)) throw Stale();
        var response = await ProtocolDiagnosticEndpoints.RunAsync(context, request, Gateway, services.GetRequiredService<IGatewayAuditLogStore>());
        var data = (response as IValueHttpResult)?.Value;
        int status = (response as IStatusCodeHttpResult)?.StatusCode ?? 200;
        var payload = JsonSerializer.SerializeToElement(data, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        bool success = status < 400 && payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("data", out var report)
            && report.TryGetProperty("outcome", out var outcome) && outcome.GetString() == "Success";
        return entry.Operation with { Status = status == 504 ? "unknown" : success ? "succeeded" : "failed", Result = payload };
    }

    private static DeviceConfig FindDevice(ProjectConfig project, ActionTarget target) =>
        project.Devices.SingleOrDefault(d => d.Id == target.DeviceId && d.ChannelId == target.ChannelId) ?? throw Stale();
    private static TagConfig? FindTag(DeviceConfig device, ActionTarget target) =>
        (string.IsNullOrEmpty(target.GroupId) ? device.Tags :
            device.Groups.FirstOrDefault(g => g.Id == target.GroupId)?.Tags)?.SingleOrDefault(t => t.Id == target.TagId);
    private static bool CanRead(TagConfig? tag) => tag is { Enabled: true, IsVirtual: false } &&
        tag.AccessMode != TagAccessMode.WriteOnly && !string.IsNullOrWhiteSpace(tag.Address) &&
        string.IsNullOrWhiteSpace(tag.MeterAddress) && string.IsNullOrWhiteSpace(tag.MeterDataIdentifier);
    private static PlcConnectionOptions Connection(DeviceConfig device)
    {
        var connection = device.Connection;
        connection.Protocol = device.Protocol;
        return connection;
    }

    private bool LeaseIsCurrent(Entry entry) =>
        clock.GetUtcNow() < entry.Operation.ExpiresAt && ha.BusinessReady && ha.Epoch == entry.Epoch;
    private bool IsCurrent(Entry entry) => LeaseIsCurrent(entry) &&
        configuration.Read() is { Policy.Enabled: true } config && config.Revision == entry.PolicyRevision &&
        (entry.DraftProjectRevision == null || Gateway.ProjectRevision == entry.DraftProjectRevision);
    private static AiOperation Expired(AiOperation operation) => Public(operation with { Status = "expired", Data = null });
    private static AiOperation Public(AiOperation operation) =>
        operation.Mode == "execute" || operation.Status == "superseded" ? operation with { Data = null } : operation;
    private AiOperation Create(string kind, string title, string summary, string? target, string mode, string view,
        AiOperationDetail[] details, object? data = null) =>
        new(Guid.NewGuid().ToString("N"), kind, title, summary, target, "ready", mode, view, clock.GetUtcNow().AddMinutes(10), details, data);
    private AiOperation Store(string owner, string session, long revision, AiOperation operation, Func<ClaimsPrincipal, bool> allowed,
        ActionTarget? target, int? rate, bool english, GatewayAiDraftRevision? draft = null,
        string? draftProjectRevision = null, string? replacesId = null,
        Func<HttpContext, CancellationToken, Task<IResult>>? handler = null,
        Func<string, CancellationToken, Task<IResult>>? connectionHandler = null,
        PreparedScriptConnection? connectionPlan = null)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            foreach (var entry in _entries.Values.Where(e => e.Operation.ExpiresAt < now &&
                         e.Operation.Status != "running" && (e.Operation.Status == "ready" || e.Operation.ExpiresAt.AddMinutes(20) < now)).ToArray())
                _entries.Remove(entry.Operation.Id);
            if (_entries.Count >= MaxStored || _entries.Values.Count(e => e.Owner == owner && e.Operation.Status == "ready" &&
                    e.Operation.ExpiresAt > now) >= MaxPendingPerUser)
                throw new GatewayAiException("AI_OPERATION_LIMIT", "暂存的操作已达到上限，请稍后重试。", 429);
            _entries.Add(operation.Id, new(owner, session, ha.Epoch, revision, operation, allowed, target, rate, english,
                draft, draftProjectRevision, replacesId, handler, connectionHandler, connectionPlan));
            if (connectionPlan?.HasBoundPassword == true)
                _ = ClearPasswordAtExpiryAsync(operation.Id, operation.ExpiresAt);
            return Public(operation);
        }
    }

    private async Task ClearPasswordAtExpiryAsync(string operationId, DateTimeOffset expiresAt)
    {
        TimeSpan delay = expiresAt - clock.GetUtcNow();
        if (delay > TimeSpan.Zero) await Task.Delay(delay, clock).ConfigureAwait(false);
        lock (_gate)
        {
            if (_entries.TryGetValue(operationId, out var entry) && entry.ConnectionPlan?.HasBoundPassword == true)
                _entries[operationId] = entry with { ConnectionPlan = null, Operation = Expired(entry.Operation) };
        }
    }

    private Entry Find(string owner, string id)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(GatewayAiConversationStore.NormalizeId(id), out var entry) && entry.Owner == owner) return entry;
            throw new GatewayAiException("AI_OPERATION_NOT_FOUND", "操作已过期或不存在，请重新提出请求。", 404);
        }
    }

    private static GatewayAiException Forbidden() => new("AI_OPERATION_FORBIDDEN", "当前账号没有执行这项操作的权限。", 403);
    private static GatewayAiException Stale() => new("AI_OPERATION_STALE", "项目或网关状态已有变化，请重新生成并确认操作。", 409);
}
