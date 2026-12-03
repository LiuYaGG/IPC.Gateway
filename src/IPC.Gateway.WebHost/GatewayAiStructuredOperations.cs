using System.Security.Claims;
using IPC.Runtime.Configuration;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiOperations
{
    public static string[] AvailableViews(ClaimsPrincipal user) =>
        Destinations.Where(page => page.Permission(user)).Select(page => page.View).ToArray();

    public AiOperation ProposeView(ClaimsPrincipal user, string owner, string session, long policyRevision,
        string view, bool english)
    {
        var page = Destinations.FirstOrDefault(candidate => candidate.View == view && candidate.Permission(user)) ??
            throw Forbidden();
        return Store(owner, session, policyRevision,
            Create("open-view", english ? $"Open {page.English}" : $"打开{page.Chinese}",
                english ? "Open the gateway page." : "打开网关页面。", null, "view", page.View, []),
            page.Permission, null, null, english);
    }

    public AiOperation ProposeStructured(ClaimsPrincipal user, string owner, string session, long policyRevision,
        string kind, AiEvidence target, IReadOnlyList<AiEvidence> points, int? intervalMs, bool english)
    {
        if (!GatewayAuthEndpoints.CanViewDevices(user)) throw Forbidden();
        var project = Gateway.GetProjectWithRevision(out string revision);
        var actionTarget = ToTarget(target, revision);
        var device = FindDevice(project, actionTarget);

        if (kind == "scan-rate")
        {
            if (intervalMs is not (>= 0 and <= 86400000) || points.Count > 0)
                throw InvalidTarget("采集周期应为 0 至 86400000 毫秒。");
            return ProposeStructuredRate(user, owner, session, policyRevision, target, actionTarget, device, intervalMs.Value, english);
        }

        if (kind is not ("plc-connect" or "plc-read" or "plc-batch") || intervalMs != null ||
            actionTarget.GroupId != null || actionTarget.TagId != null ||
            (kind == "plc-read" && points.Count != 1) ||
            (kind == "plc-connect" && points.Count > 1) ||
            (kind == "plc-batch" && points.Count is < 1 or > 8))
            throw InvalidTarget("诊断设备或点位数量无效。");
        if (!GatewayAuthEndpoints.CanRunProtocolDiagnostics(user)) throw Forbidden();

        var selected = points.Select(point => ToTarget(point, revision)).ToArray();
        if (selected.Distinct().Count() != selected.Length ||
            selected.Any(point => point.DeviceId != device.Id || point.ChannelId != device.ChannelId ||
                point.TagId == null || !CanRead(FindTag(device, point))) ||
            (kind == "plc-connect" && ProtocolDiagnosticRunner.NeedsProbe(Connection(device)) && selected.Length != 1))
            throw InvalidTarget("请使用这台设备上可读取的已配置点位。");

        string title = (kind, english) switch
        {
            ("plc-connect", true) => "PLC connection test",
            ("plc-read", true) => "PLC single read test",
            ("plc-batch", true) => "PLC batch read test",
            ("plc-connect", false) => "PLC 连接测试",
            ("plc-read", false) => "PLC 单点读测试",
            _ => "PLC 批量读测试"
        };
        return Store(owner, session, policyRevision, Create(kind, title,
            english ? "Confirm to run one test against the configured device." : "确认后对已配置的设备执行一次测试。",
            device.Name, "execute", "protocolDiagnostics",
            [new(english ? "Device" : "设备", After: device.Name), new(english ? "Protocol" : "协议", After: device.Protocol.ToString()),
                .. points.Select(point => new AiOperationDetail(english ? "Point" : "点位", After: point.Path ?? point.Title))],
            selected), u => GatewayAuthEndpoints.CanViewDevices(u) && GatewayAuthEndpoints.CanRunProtocolDiagnostics(u),
            actionTarget, null, english);
    }

    private AiOperation ProposeStructuredRate(ClaimsPrincipal user, string owner, string session, long policyRevision,
        AiEvidence evidence, ActionTarget target, DeviceConfig device, int intervalMs, bool english)
    {
        bool Allowed(ClaimsPrincipal actor) => GatewayAuthEndpoints.CanViewDevices(actor) &&
            (target.TagId != null ? GatewayAuthEndpoints.CanEditTag(actor) :
                target.GroupId != null ? GatewayAuthEndpoints.CanEditGroup(actor) : GatewayAuthEndpoints.CanEditDevice(actor));
        if (!Allowed(user)) throw Forbidden();
        if (target.TagId == null && intervalMs == 0) throw InvalidTarget("只有点位可将采集周期设置为继承。");
        var tag = target.TagId != null ? FindTag(device, target) : null;
        var group = target.GroupId != null ? device.Groups.SingleOrDefault(item => item.Id == target.GroupId) : null;
        if (target.TagId != null && tag is not { IsVirtual: false } || target.GroupId != null && group == null)
            throw Stale();
        int before = tag?.ScanRateMs ?? group?.ScanRateMs ?? device.DefaultScanRateMs;
        if (before == intervalMs)
            throw new GatewayAiException("AI_OPERATION_UNCHANGED", "当前采集周期已是所请求的值。", 422);
        string Describe(int value) => value == 0 ? english ? "Inherit" : "继承" : $"{value} ms";
        return Store(owner, session, policyRevision, Create("scan-rate",
            english ? "Change scan interval" : "修改采集周期",
            english ? "Confirm to save the new scan interval for this item." : "确认后保存这个对象的新采集周期。",
            evidence.Path ?? evidence.Title, "execute", "devices",
            [new(english ? "Scan interval" : "采集周期", Describe(before), Describe(intervalMs))]),
            Allowed, target, intervalMs, english);
    }

    private static ActionTarget ToTarget(AiEvidence evidence, string revision)
    {
        if (evidence.Kind is not ("config" or "tag" or "diagnostic") || string.IsNullOrEmpty(evidence.DeviceId))
            throw InvalidTarget("操作需要已解析的网关设备、分组或点位。");
        return new(evidence.ChannelId ?? "", evidence.DeviceId, EmptyToNull(evidence.GroupId), EmptyToNull(evidence.TagId), revision);
    }

    private static string? EmptyToNull(string? text) => string.IsNullOrEmpty(text) ? null : text;
    private static GatewayAiException InvalidTarget(string message) => new("AI_OPERATION_TARGET_INVALID", message, 422);
}
