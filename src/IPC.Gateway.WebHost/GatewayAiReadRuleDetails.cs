using IPC.Gateway.Core.Application.Gateway;
using IPC.Gateway.Core.Application.Gateway.Contracts;
using IPC.Runtime.Configuration;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiReadTools
{
    private object ReadRules(string[] names)
    {
        var status = gateway.GetStatusSummary().FlowRuleEngine;
        var configs = services.GetRequiredService<IGatewayApplicationService>().GetFlowRules();
        var matching = configs.Where(rule => Matches(names, rule.Id, rule.Name)).ToArray();
        int detailedCount = names.Length == 0 ? 0 : matching.Length == 1 ? 1 : 2;
        int nodeLimit = matching.Length == 1 ? 14 : 5;
        return new
        {
            status.Enabled, status.IsRunning, status.RuleCount, status.EnabledRuleCount, status.ActiveRuleCount,
            status.EvaluationCount, status.TriggeredCount, status.ClearedCount, status.FailedEvaluationCount,
            status.ActionFailureCount, status.PendingActionCount, status.DroppedActionCount,
            LastEvaluationAt = UtcOrNull(status.LastEvaluationTime), LastErrorAt = UtcOrNull(status.LastErrorTime),
            ConfigurationCount = configs.Count, MatchedConfigurations = matching.Length,
            Rules = status.Rules.Where(rule => Matches(names, rule.RuleId, rule.RuleName)).Take(MaxModuleItems)
                .Select(rule => new
                {
                    Id = Clip(rule.RuleId, 96), Name = Clip(rule.RuleName, 120), rule.IsActive,
                    rule.EvaluationCount, rule.TriggeredCount, rule.FailedEvaluationCount, rule.ActionFailureCount,
                    LastEvaluationAt = UtcOrNull(rule.LastEvaluationTime), LastErrorAt = UtcOrNull(rule.LastErrorTime)
                }),
            Configurations = matching.Take(MaxModuleItems).Select((rule, index) => new
            {
                Id = Clip(rule.Id, 96), Name = Clip(rule.Name, 120), rule.Enabled, rule.Version, rule.PublishedVersion,
                LifecycleState = Clip(rule.LifecycleState, 48), Mode = Clip(rule.Mode, 48), rule.RecordAlarmHistory,
                rule.RequireManualHandling, NodeCount = rule.Nodes.Count, EdgeCount = rule.Edges.Count,
                NodeTypes = rule.Nodes.Select(node => Clip(node.NodeType, 48)).Distinct().Take(16),
                Nodes = index < detailedCount ? rule.Nodes.Take(nodeLimit).Select(ProjectRuleNode) : null,
                Edges = index < detailedCount ? rule.Edges.Take(nodeLimit + 1).Select(edge => new
                {
                    From = Clip(edge.SourceNodeId, 64), To = Clip(edge.TargetNodeId, 64),
                    SourcePort = Clip(edge.SourcePort, 24), TargetPort = Clip(edge.TargetPort, 24)
                }) : null
            })
        };
    }

    private static object ProjectRuleNode(FlowRuleNodeDto node)
    {
        object? settings = node.NodeType switch
        {
            FlowRuleNodeTypes.TagInput => new
            {
                Channel = Clip(node.ChannelName, 64), Device = Clip(node.DeviceName, 64),
                Group = Clip(node.GroupName, 64), Tag = Clip(node.TagName, 64),
                PointCode = Clip(node.PointCode, 48), DataType = Clip(node.DataType, 32)
            },
            FlowRuleNodeTypes.Condition or FlowRuleNodeTypes.Threshold => new { node.Operator, node.CompareValue, node.LowLimit, node.HighLimit },
            FlowRuleNodeTypes.Deadband => new { node.Deadband },
            FlowRuleNodeTypes.RateOfChange => new { node.RateLimitPerSecond },
            FlowRuleNodeTypes.Hysteresis => new { node.HysteresisMode, node.HysteresisOnValue, node.HysteresisOffValue },
            FlowRuleNodeTypes.MultiLevelAlarm => node.AlarmLevels.Take(5).Select(level =>
                new { Name = Clip(level.Name, 64), level.Severity, level.Operator, level.CompareValue }),
            FlowRuleNodeTypes.QualityGate => new { node.QualityOperator, Values = Clip(node.QualityValues, 80) },
            FlowRuleNodeTypes.SlidingWindow or FlowRuleNodeTypes.Aggregation or FlowRuleNodeTypes.WindowCalculation =>
                new { node.WindowStatistic, node.WindowSeconds, node.WindowSampleCount, node.AggregationStatistic },
            FlowRuleNodeTypes.Trend => new
            {
                node.TrendMode, node.TrendWindowSeconds, node.TrendSampleCount, node.TrendMinSlopePerSecond,
                node.TrendChangeThreshold, node.TrendStableDeadband
            },
            FlowRuleNodeTypes.NoChangeTimeout => new { node.NoChangeTimeoutSeconds, node.NoChangeDeadband, node.NoChangeMaxAgeSeconds },
            FlowRuleNodeTypes.StateMachine => new
            {
                State = Clip(node.StateName, 64), ExpectedValue = Clip(node.StateExpectedValue, 64),
                ClearValue = Clip(node.StateClearValue, 64), node.StateTimeoutSeconds
            },
            FlowRuleNodeTypes.CycleTime or FlowRuleNodeTypes.ProcessTakt => new
            {
                StartValue = Clip(node.CycleStartValue, 64), EndValue = Clip(node.CycleEndValue, 64),
                node.CycleMinSeconds, node.CycleMaxSeconds, node.TaktTargetSeconds, node.TaktTolerancePercent
            },
            FlowRuleNodeTypes.AnomalyDetection => new { node.AnomalyMode, node.AnomalyThreshold, node.AnomalyBaselineWindowSeconds, node.AnomalyBaselineSampleCount },
            FlowRuleNodeTypes.ModelInference => new { node.ModelPurpose, node.ModelOutputIndex, node.ModelOperator, node.ModelThreshold, node.ModelTimeoutMilliseconds },
            FlowRuleNodeTypes.TagRelation => new
            {
                Device = Clip(node.RelatedDeviceName, 64), Tag = Clip(node.RelatedTagName, 64),
                node.RelationOperator, node.RelationMultiplier, node.RelationOffset
            },
            FlowRuleNodeTypes.ContextGate => new
            {
                Device = Clip(node.ContextDeviceName, 64), Tag = Clip(node.ContextTagName, 64),
                node.ContextOperator, ExpectedValue = Clip(node.ContextExpectedValue, 64)
            },
            FlowRuleNodeTypes.Expression => new { Expression = GatewayAiModelData.CleanText(Clip(node.Expression, 200)) },
            FlowRuleNodeTypes.Transform or FlowRuleNodeTypes.Function => new
            {
                node.TransformMultiplier, node.TransformOffset, node.TransformUseAbsolute, node.TransformTimeoutMilliseconds,
                ExpressionConfigured = !string.IsNullOrWhiteSpace(node.TransformExpression)
            },
            FlowRuleNodeTypes.ValueScript => new
            {
                ScriptId = Clip(node.ValueScriptId, 64), node.ValueScriptVersion,
                InputType = Clip(node.ValueScriptInputDataType, 32), OutputType = Clip(node.ValueScriptOutputDataType, 32)
            },
            FlowRuleNodeTypes.Sequence => new
            {
                node.SequenceWindowSeconds, node.SequenceStepTimeoutSeconds, node.SequenceMinIntervalSeconds, node.SequenceResetOnMismatch
            },
            FlowRuleNodeTypes.Logic => new { node.LogicalOperator },
            FlowRuleNodeTypes.Duration => new { node.DurationSeconds, node.ClearDurationSeconds },
            FlowRuleNodeTypes.AlarmLifecycle => new
            {
                node.AlarmSeverity, node.AlarmSuppressSeconds, node.AlarmReTriggerSeconds, node.AlarmEscalateAfterSeconds,
                node.RecordAlarmHistory, node.RequireManualHandling
            },
            FlowRuleNodeTypes.ActionPolicy => new { node.ActionDelaySeconds, node.ActionCooldownSeconds, node.ActionMaxPerMinute },
            FlowRuleNodeTypes.DebugProbe => new { node.DebugEnabled },
            FlowRuleNodeTypes.MqttPublish => new
            {
                node.PublishToMqtt, node.PublishOnClear, node.PublishQos, node.AlarmMessage,
                Topic = GatewayAiModelData.CleanText(Clip(node.TopicTemplate, 120))
            },
            FlowRuleNodeTypes.EmailNotify => new
            {
                Server = HostName(node.EmailSmtpHost), node.EmailSmtpPort, node.EmailEnableSsl,
                node.ExecuteOnActive, node.ExecuteOnClear, AuthenticationConfigured = !string.IsNullOrWhiteSpace(node.EmailUsername)
            },
            FlowRuleNodeTypes.WebhookCall => new
            {
                Authority = EndpointAuthority(node.WebhookUrl), Method = Clip(node.WebhookMethod, 16),
                node.WebhookTimeoutSeconds, node.WebhookRetryCount, node.ExecuteOnActive, node.ExecuteOnClear
            },
            _ => null
        };
        return new { Id = Clip(node.Id, 64), Type = Clip(node.NodeType, 48), Label = Clip(node.Label, 64), Settings = settings };
    }
}
