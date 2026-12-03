using System.Globalization;
using IPC.EdgeGateway;
using IPC.Gateway.Core.Application.Gateway.Contracts;
using IPC.Gateway.Core.Gateway;
using IPC.Runtime.Configuration;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiDraftService
{
    private const string RuleInstructions = """
        Generate a disabled draft for a gateway rule that evaluates configured points and records a local alarm.
        Use the user's language for the name and summary. Return exactly one JSON object, without Markdown.
        Example: {"name":"High pressure","summary":"Record an alarm above 100 for 30 seconds.","conditions":[{"pointRef":"R1","operator":"GreaterThan","value":100}],"durationSeconds":30,"severity":"Warning"}
        Use 1 to 8 conditions. Each pointRef must be one of the opaque references listed below and must match the requested point in the provided evidence. Each comparison uses a numeric value (for Boolean points, use 0 or 1 and Equal or NotEqual).
        Operators: GreaterThan, GreaterThanOrEqual, LessThan, LessThanOrEqual, Equal, NotEqual.
        With multiple conditions, set logic to And or Or. If the user wants conditions true together, use And. The optional durationSeconds (0 to 86400) applies to the combined condition. Optional clearDurationSeconds (0 to 86400) applies when the combined condition clears. Optional severity is Info, Warning, or Critical. Optional requireManualHandling is a Boolean.
        Include an mqtt object only if the user wants output on the gateway's configured MQTT broker. It supports topicTemplate (optional, default ipc/rule/{pointCode}/{ruleName}), qos (optional 0, 1, or 2), publishOnClear (Boolean, true when the user wants a recovery message), activeMessage (optional), and clearMessage (optional). The gateway sends a native rule event payload; these messages set its message field.
        Example for two points continuously above 1000 for 3 seconds with MQTT notifications on activation and recovery: {"name":"Both points high","summary":"Publish when both points stay above 1000 for 3 seconds and on recovery.","conditions":[{"pointRef":"R1","operator":"GreaterThan","value":1000},{"pointRef":"R2","operator":"GreaterThan","value":1000}],"logic":"And","durationSeconds":3,"mqtt":{"publishOnClear":true,"activeMessage":"Both points high","clearMessage":"Recovered"}}
        For a single numeric point which stays unchanged too long, use {"pointRef":"R1","noChangeSeconds":30,"noChangeDeadband":0,"maxSampleAgeSeconds":10} as the only condition, without a comparison or global duration. Timeout and maximum sample age must be positive seconds.
        If the point, condition, or required parameters are missing or ambiguous, or the request needs an action besides a gateway alarm and optional MQTT rule event, return {"unsupportedReason":"brief explanation in the user's language"} instead of changing the intended behavior.
        """;

    private static readonly string[] SeverityNames = ["Info", "Warning", "Critical"];

    private sealed record RuleProposal(string? Name, string? Summary, RuleCondition?[]? Conditions,
        string? Logic, int DurationSeconds, int ClearDurationSeconds, string? Severity, bool RequireManualHandling,
        RuleMqtt? Mqtt, string? UnsupportedReason);

    private sealed record RuleCondition(string? PointRef, string? Operator, double? Value,
        int? NoChangeSeconds, double? NoChangeDeadband, int? MaxSampleAgeSeconds);

    private sealed record RuleMqtt(string? TopicTemplate, int Qos, bool PublishOnClear, string? ActiveMessage,
        string? ClearMessage);

    private GatewayAiDraft ValidateRule(RuleProposal proposal, GatewayAiDraftContext context, CancellationToken token)
    {
        EnsureSupported(proposal.UnsupportedReason);
        string name = ReadText(proposal.Name, 100, "规则名称");
        string summary = ReadText(proposal.Summary, 500, "规则说明");
        if (proposal.Conditions is not { Length: > 0 and <= 8 } conditions ||
            proposal.DurationSeconds is < 0 or > 86400 || proposal.ClearDurationSeconds is < 0 or > 86400)
            throw Invalid("规则应包含 1 至 8 个判断条件，触发与恢复持续时间应在 0 至 86400 秒之间。");
        string? logic = proposal.Logic;
        if ((logic != null || conditions.Length > 1) && logic is not ("And" or "Or"))
            throw Invalid("请为多个条件使用有效的组合方式。");
        string severity = proposal.Severity ?? "Warning";
        if (!SeverityNames.Contains(severity, StringComparer.Ordinal)) throw Invalid("告警级别无效。");

        ProjectConfig project = gateway.GetProjectWithRevision(out string revision);
        var rule = new FlowRuleDefinition
        {
            Id = "", Name = name, Description = summary, Enabled = false, RecordAlarmHistory = true,
            RequireManualHandling = proposal.RequireManualHandling
        };
        var terminalNodes = new List<FlowRuleNode>(conditions.Length);
        var details = new List<string>();
        var priorPoints = new Dictionary<string, GatewayPointIdentity>(StringComparer.Ordinal);
        var priorConditions = new List<RuleCondition>();
        foreach (var condition in conditions)
        {
            token.ThrowIfCancellationRequested();
            if (condition?.PointRef is not { } reference || !context.Points.TryGetValue(reference, out var point))
                throw Invalid("规则引用了当前请求中没有提供的点位。");
            var (channel, device, group, tag) = ResolvePoint(project, point);
            if (channel?.Enabled == false || !device.Enabled || group?.Enabled == false || !tag.Enabled ||
                tag.AccessMode == TagAccessMode.WriteOnly)
                throw Invalid("规则引用的点位未启用或无法读取，请重新选择。");
            string dataType = tag.DataType.ToString();
            double y = 96 + terminalNodes.Count * 140;
            var input = new FlowRuleNode
            {
                NodeType = FlowRuleNodeTypes.TagInput, Label = tag.Name, X = 72, Y = y,
                ChannelId = device.ChannelId, ChannelName = channel?.Name ?? "", DeviceId = device.Id, DeviceName = device.Name,
                GroupId = group?.Id ?? "", GroupName = group?.Name ?? "", TagId = tag.Id, TagName = tag.Name,
                PointCode = tag.PointCode, DataType = dataType, PublishToMqtt = false, PublishOnClear = false
            };
            var judge = new FlowRuleNode { X = 292, Y = y, AlarmSeverity = severity, PublishToMqtt = false, PublishOnClear = false };
            ConfigureCondition(judge, dataType, condition,
                conditions.Length == 1 && proposal.DurationSeconds == 0 && proposal.ClearDurationSeconds == 0);
            rule.Nodes.Add(input);
            rule.Nodes.Add(judge);
            rule.Edges.Add(Connect(input, judge));
            terminalNodes.Add(judge);
            string path = HistoryValuePath.Build(channel?.Name, device.Name, group?.Name, tag.Name);
            string priorRef = $"P{priorPoints.Count + 1}";
            priorPoints.Add(priorRef, point with { Path = path });
            priorConditions.Add(condition with { PointRef = priorRef });
            details.Add(condition.NoChangeSeconds is int seconds ? $"{path} · NoChange {seconds}s" :
                $"{path} · {ComparisonSymbol(condition.Operator)} {condition.Value?.ToString("G", CultureInfo.InvariantCulture)}");
        }

        FlowRuleNode tail = terminalNodes[0];
        if (conditions.Length > 1)
        {
            tail = new FlowRuleNode { NodeType = FlowRuleNodeTypes.Logic, LogicalOperator = logic!, X = 512, Y = 96 };
            rule.Nodes.Add(tail);
            rule.Edges.AddRange(terminalNodes.Select(node => Connect(node, tail)));
        }
        if (proposal.DurationSeconds > 0 || proposal.ClearDurationSeconds > 0)
        {
            var duration = new FlowRuleNode
            {
                NodeType = FlowRuleNodeTypes.Duration, DurationSeconds = proposal.DurationSeconds,
                ClearDurationSeconds = proposal.ClearDurationSeconds, X = tail.X + 220, Y = 96
            };
            rule.Nodes.Add(duration);
            rule.Edges.Add(Connect(tail, duration));
            tail = duration;
        }
        if (conditions.Length > 1 || proposal.DurationSeconds > 0 || proposal.ClearDurationSeconds > 0)
            details.Add($"{logic ?? "And"} · {proposal.DurationSeconds}s / {proposal.ClearDurationSeconds}s");

        var mqtt = proposal.Mqtt == null ? null : BuildMqtt(proposal.Mqtt, tail, rule, details);

        var errors = FlowRuleGraphValidator.Validate(rule);
        if (errors.Count > 0) throw Invalid(string.Join("；", errors.Take(3)));
        var compiled = FlowRuleEngineService.CompileReplayRule(rule, null);
        if (compiled == null || string.IsNullOrEmpty(compiled.SourceTagId) ||
            compiled.DurationSeconds != proposal.DurationSeconds || compiled.ClearDurationSeconds != proposal.ClearDurationSeconds ||
            (conditions.Length > 1 && (compiled.ConditionType != EdgeRuleConditionType.Combination ||
                compiled.Conditions.Count != conditions.Length || compiled.LogicalOperator.ToString() != logic)) ||
            !ValidDraftActions(compiled, mqtt))
            throw Invalid("网关编译结果与草稿条件或通知动作不一致。");

        return new GatewayAiDraft(name, summary, "flowRules", GatewayConfigurationContractMapper.ToDto(rule), details.ToArray(),
            new GatewayAiDraftRevision(proposal with
            {
                Name = name, Summary = summary, Conditions = priorConditions.ToArray(), Severity = severity, Mqtt = mqtt
            }, priorPoints), revision);
    }

    private static RuleMqtt BuildMqtt(RuleMqtt proposal, FlowRuleNode tail, FlowRuleDefinition rule, List<string> details)
    {
        string topic = proposal.TopicTemplate == null ? "ipc/rule/{pointCode}/{ruleName}" :
            ReadText(proposal.TopicTemplate, 200, "MQTT 主题");
        if (proposal.Qos is < 0 or > 2 || topic.IndexOfAny(['#', '+', '\u0000']) >= 0 || topic.Trim('/').Length == 0)
            throw Invalid("MQTT 主题或 QoS 无效。");
        if (proposal.ClearMessage != null && !proposal.PublishOnClear)
            throw Invalid("恢复消息需要启用 MQTT 恢复发布。");
        string? active = proposal.ActiveMessage == null ? null : ReadText(proposal.ActiveMessage, 240, "MQTT 触发消息");
        string? clear = proposal.ClearMessage == null ? null : ReadText(proposal.ClearMessage, 240, "MQTT 恢复消息");
        var publish = new FlowRuleNode
        {
            NodeType = FlowRuleNodeTypes.MqttPublish, TopicTemplate = topic, PublishQos = proposal.Qos,
            PublishToMqtt = true, PublishOnClear = proposal.PublishOnClear, AlarmMessage = false,
            ActiveMessage = active ?? "", ClearMessage = clear ?? "", X = tail.X + 220, Y = 96
        };
        rule.Nodes.Add(publish);
        rule.Edges.Add(Connect(tail, publish));
        details.Add($"MQTT · {topic} · QoS {proposal.Qos}");
        if (active != null) details.Add($"MQTT ↑ {active}");
        if (clear != null) details.Add($"MQTT ↓ {clear}");
        return proposal with { TopicTemplate = topic, ActiveMessage = active, ClearMessage = clear };
    }

    private static bool ValidDraftActions(EdgeRuleConfig compiled, RuleMqtt? mqtt)
    {
        if (mqtt == null) return !compiled.PublishToMqtt && compiled.Actions.Count == 0;
        return compiled.PublishToMqtt && compiled.Actions.Count == 1 && compiled.Actions[0] is
        {
            ActionType: FlowRuleNodeTypes.MqttPublish, Enabled: true, ExecuteOnActive: true, AlarmMessage: false
        } action && action.ExecuteOnClear == mqtt.PublishOnClear && action.TopicTemplate == mqtt.TopicTemplate &&
            action.Qos == mqtt.Qos && action.ActiveMessage == (mqtt.ActiveMessage ?? "") &&
            action.ClearMessage == (mqtt.ClearMessage ?? "");
    }

    private static string ComparisonSymbol(string? name) => name switch
    {
        "GreaterThan" => ">", "GreaterThanOrEqual" => "≥", "LessThan" => "<",
        "LessThanOrEqual" => "≤", "Equal" => "=", "NotEqual" => "≠", _ => ""
    };

    private static void ConfigureCondition(FlowRuleNode judge, string dataType, RuleCondition condition, bool allowTimeout)
    {
        bool numeric = HistoryValueIndex.IsNumericTrendType(dataType);
        if (condition.NoChangeSeconds != null || condition.NoChangeDeadband != null || condition.MaxSampleAgeSeconds != null)
        {
            if (!numeric || !allowTimeout || condition.Operator != null || condition.Value != null ||
                condition.NoChangeSeconds is not (> 0 and <= 86400) || condition.MaxSampleAgeSeconds is not (> 0 and <= 86400) ||
                condition.NoChangeDeadband is not { } deadband || !double.IsFinite(deadband) || deadband < 0)
                throw Invalid("连续无变化超时需使用一个数值点位，并提供有效的超时、数据最大间隔和死区。");
            judge.NodeType = FlowRuleNodeTypes.NoChangeTimeout;
            judge.ConditionType = nameof(EdgeRuleConditionType.NoChangeTimeout);
            judge.NoChangeTimeoutSeconds = condition.NoChangeSeconds.Value;
            judge.NoChangeMaxAgeSeconds = condition.MaxSampleAgeSeconds.Value;
            judge.NoChangeDeadband = deadband;
            return;
        }

        bool boolean = dataType is "Bool" or "Coil" or "DiscreteInput";
        if (!Enum.TryParse<EdgeRuleComparisonOperator>(condition.Operator, out var comparison) || !Enum.IsDefined(comparison) || comparison.ToString() != condition.Operator ||
            condition.Value is not { } value || !double.IsFinite(value) ||
            (!numeric && !(boolean && value is 0 or 1 && comparison is EdgeRuleComparisonOperator.Equal or EdgeRuleComparisonOperator.NotEqual)))
            throw Invalid("点位数据类型、比较运算符或比较值无效。");
        judge.Operator = comparison.ToString();
        judge.CompareValue = value;
    }

    private static (ChannelConfig? Channel, DeviceConfig Device, GroupConfig? Group, TagConfig Tag) ResolvePoint(
        ProjectConfig project, GatewayPointIdentity point)
    {
        static bool Same(string? actual, string expected) => string.Equals(actual ?? "", expected, StringComparison.OrdinalIgnoreCase);

        var devices = project.Devices.Where(device => Same(device.Id, point.DeviceId) && Same(device.ChannelId, point.ChannelId))
            .Take(2).ToArray();
        var groups = devices.Length == 1 && point.GroupId.Length > 0
            ? devices[0].Groups.Where(item => Same(item.Id, point.GroupId)).Take(2).ToArray() : [];
        if (devices.Length != 1 || (point.GroupId.Length > 0 && groups.Length != 1))
            throw Invalid("选中的点位所属设备或分组已变化，请重新选择点位。");

        var device = devices[0];
        var group = groups.FirstOrDefault();
        var tags = (group?.Tags ?? device.Tags).Where(tag => Same(tag.Id, point.TagId)).Take(2).ToArray();
        if (tags.Length != 1) throw Invalid("选中的点位已删除或不唯一，请重新选择点位。");
        var channel = project.Channels.FirstOrDefault(channel => Same(channel.Id, point.ChannelId));
        return (channel, device, group, tags[0]);
    }

    private static FlowRuleEdge Connect(FlowRuleNode from, FlowRuleNode to) => new()
    {
        SourceNodeId = from.Id, TargetNodeId = to.Id, SourcePort = "out", TargetPort = "in"
    };
}
