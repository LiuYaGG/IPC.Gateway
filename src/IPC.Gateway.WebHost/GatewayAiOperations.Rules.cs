using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using IPC.Gateway.Core.Application.Gateway.Contracts;
using IPC.Gateway.Core.Domain.Gateway;
using IPC.Runtime.Configuration;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiOperations
{
    private const string RuleFields = "name description enabled lifecycleState mode recordAlarmHistory requireManualHandling nodes edges";
    private const string GraphInput = "Optional nodes is the final array of {id,nodeType?,label?,...node settings}. " +
        "For an existing node preserve its id, omitted node properties are retained. New nodes require id and nodeType. " +
        "Optional edges is the final array of {id?,sourceNodeId,targetNodeId,sourcePort?,targetPort?}. " +
        "Resolve configured point IDs and use channelId,deviceId,groupId,tagId for TagInput.";

    private static readonly ManagedAction[] RuleActions =
    [
        RuleAction("flow-rule-create", "创建规则", "Create flow rule", "changes: {name,nodes,edges,...}. Set enabled explicitly only if requested. " +
            GraphInput, GatewayAuthEndpoints.CanCreateFlowRule),
        RuleAction("flow-rule-update", "编辑规则", "Edit flow rule", "id: exact rule ID; changes: {changed fields only}. Fields: " +
            RuleFields + ". " + GraphInput, GatewayAuthEndpoints.CanEditFlowRule),
        RuleAction("flow-rule-delete", "删除规则", "Delete flow rule", "id: exact rule ID", GatewayAuthEndpoints.CanDeleteFlowRule),
        RuleAction("flow-rule-validate", "校验规则", "Validate flow rule", "id: exact rule ID, or changes: a complete unsaved rule with name, nodes and edges. " + GraphInput,
            user => GatewayAuthEndpoints.CanDebugFlowRule(user) && (GatewayAuthEndpoints.CanEditFlowRule(user) || GatewayAuthEndpoints.CanCreateFlowRule(user))),
        RuleAction("flow-rule-replay", "历史回放", "Replay historical rule", "{ruleId,from,to} with explicit time-zone offsets and no more than 24 hours.",
            user => GatewayAuthEndpoints.CanDebugFlowRule(user) && GatewayAuthEndpoints.CanViewHistory(user))
    ];

    private static ManagedAction RuleAction(string kind, string zh, string en, string input, Func<ClaimsPrincipal, bool> check) =>
        new(kind, "flowRules", zh, en, input, user => GatewayAuthEndpoints.CanViewFlowRules(user) && check(user));

    private sealed record RuleReplayInput(string? RuleId, DateTimeOffset From, DateTimeOffset To);

    private ManagementPreview RuleChange(ProjectConfig project, string revision, string kind, JsonElement input, bool english)
    {
        if (kind == "flow-rule-replay")
        {
            var request = ReadManagement<RuleReplayInput>(input);
            var rule = Existing(project.FlowRules, item => item.Id, request.RuleId);
            if (request.From == default || request.To <= request.From || request.To - request.From > TimeSpan.FromHours(24))
                throw ManagementInvalid();
            return new(rule.Name,
                [new(english ? "From" : "开始", After: request.From.ToString("O")),
                 new(english ? "To" : "结束", After: request.To.ToString("O"))], revision,
                (context, token) => RuleReplayEndpoints.Replay(context,
                    new(rule.Id, rule.Version, null, request.From, request.To), Gateway,
                    services.GetRequiredService<ILoggerFactory>(), token));
        }

        var parameters = ReadManagement<EntityInput>(input);
        if (parameters.ParentId != null) throw ManagementInvalid();
        var current = parameters.Id == null ? null : Existing(project.FlowRules, item => item.Id, parameters.Id);
        if (kind == "flow-rule-delete")
        {
            if (current == null || parameters.Changes != null) throw ManagementInvalid();
            return ProjectChange(revision, current.Name, [new(english ? "Rule" : "规则", current.Name, "—")],
                candidate => new { id = new GatewayProjectAggregate(candidate).DeleteFlowRule(current.Id).Id }, rulesOnly: true);
        }
        if (kind == "flow-rule-create" && current != null || kind == "flow-rule-update" && current == null) throw ManagementInvalid();

        var baseline = current == null ? new FlowRuleDefinitionDto { Enabled = false } : GatewayConfigurationContractMapper.ToDto(current);
        var changes = parameters.Changes;
        if (changes == null && (kind != "flow-rule-validate" || current == null)) throw ManagementInvalid();
        if (current == null && changes?.ContainsKey("name") != true) throw ManagementInvalid();
        var after = changes == null ? baseline : ConfigureRule(baseline, changes);
        Required(after.Name, 256);
        if (after.Nodes.Count > 96 || after.Edges.Count > 192) throw ManagementInvalid();
        var config = GatewayConfigurationContractMapper.ToConfig(after);
        var errors = FlowRuleGraphValidator.Validate(config);
        if (kind == "flow-rule-validate")
            return new(after.Name, [new(english ? "Nodes" : "节点", After: after.Nodes.Count.ToString())], revision,
                (_, _) => Task.FromResult(Results.Json(new { valid = errors.Count == 0, errors }, statusCode: errors.Count == 0 ? 200 : 422)));
        if (errors.Count != 0) throw new InvalidOperationException(string.Join(" · ", errors.Take(4)));

        Apply(new GatewayProjectAggregate(project));
        var validation = ProjectConfigValidator.Validate(project);
        if (!validation.IsValid) throw new InvalidOperationException(string.Join(" · ", validation.Errors.Take(4)));
        AiOperationDetail[] details = Changes(baseline, after, changes!, current == null);
        return ProjectChange(revision, baseline.Id.Length == 0 ? after.Name : baseline.Name, details,
            candidate => new { id = Apply(new GatewayProjectAggregate(candidate)).Id }, rulesOnly: true);

        FlowRuleDefinition Apply(GatewayProjectAggregate aggregate)
        {
            var replacement = GatewayConfigurationContractMapper.ToConfig(after);
            return current == null ? aggregate.AddFlowRule(replacement) : aggregate.UpdateFlowRule(current.Id, replacement);
        }
    }

    private static FlowRuleDefinitionDto ConfigureRule(FlowRuleDefinitionDto baseline, JsonObject changes)
    {
        var patch = (JsonObject)changes.DeepClone();
        if (patch.TryGetPropertyValue("nodes", out var nodes))
        {
            if (nodes is not JsonArray changesToNodes || changesToNodes.Count > 96) throw ManagementInvalid();
            var merged = new JsonArray();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in changesToNodes)
            {
                if (item is not JsonObject change) throw ManagementInvalid();
                string id = Required(change["id"]?.GetValue<string>());
                if (!ids.Add(id)) throw ManagementInvalid();
                var oldNode = baseline.Nodes.SingleOrDefault(node => ExactId(node.Id, id));
                if (oldNode == null && change["nodeType"] == null) throw ManagementInvalid();
                if (oldNode != null && change["nodeType"] != null &&
                    !ExactId(oldNode.NodeType, change["nodeType"]!.GetValue<string>())) throw ManagementInvalid();
                var node = ObjectOf(oldNode ?? new FlowRuleNodeDto());
                Merge(node, change);
                merged.Add(node);
            }
            patch["nodes"] = merged;
        }
        return Patch(baseline, patch, RuleFields);
    }
}
