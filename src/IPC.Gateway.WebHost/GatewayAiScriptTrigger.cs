using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IPC.Gateway.Scripting.Models;

namespace IPC.Gateway.WebHost;

internal static partial class GatewayAiScriptTrigger
{
    internal const string Instructions = """
        For a database-write or tag-linkage script, set changes.triggerType to exactly one of Manual, Interval, or TagChanged. Ask if the requested trigger is unclear. Never substitute a timed trigger for a tag-value change, even if a point has not been resolved yet.
        Manual means only a user starts the script. Interval means repeat at the requested fixed interval, with changes.intervalSeconds as an integer between 1 and 86400. Both modes omit triggerTagPath, tagChangeMode, and debounceMilliseconds.
        TagChanged means run on a specific point event. Supply changes.triggerTagPath as the verified full point name path. Use changes.tagChangeMode ValueChanged for value changes, Any for all point events including quality changes, or RisingEdge/FallingEdge for the requested Boolean edge. Use debounceMilliseconds only for a requested minimum gap between point events. Do not supply intervalSeconds for TagChanged.
        ValueTransform scripts run when called by the rule engine or point cleaning. Omit schedule settings for this script type. timeoutSeconds limits one execution and never configures a schedule.
        """;

    internal static void Normalize(GatewayScriptDefinition script, JsonObject? changes, bool creating, bool hasPlan,
        bool english, IReadOnlyList<string>? userRequests = null)
    {
        bool selectsType = Has("triggerType");
        bool suppliesInterval = Has("intervalSeconds");
        bool suppliesPoint = Has("triggerTagPath") || Has("tagChangeMode") || Has("debounceMilliseconds");
        Intent intent = FindIntent(userRequests);
        if (intent.Ambiguous)
            throw Invalid("AI_SCRIPT_TRIGGER_AMBIGUOUS", english,
                "Ask the user to clarify the trigger before preparing the script.", "请先确认脚本的触发方式，再生成操作卡。");
        if (!Enum.IsDefined(script.TriggerType) || !Enum.IsDefined(script.TagChangeMode))
            throw Invalid("AI_SCRIPT_TRIGGER_INVALID", english,
                "Specify a valid script trigger type and change mode.", "请选择有效的脚本触发方式和变化条件。");
        if (script.ScriptType == GatewayScriptType.ValueTransform)
        {
            if (script.TriggerType != ScriptTriggerType.Manual || suppliesInterval || suppliesPoint ||
                intent.Type is ScriptTriggerType.Interval or ScriptTriggerType.TagChanged)
                throw Invalid("AI_SCRIPT_TRIGGER_INVALID", english,
                    "A value transform runs when called. Use a database-write or tag-linkage script for an independent schedule.",
                    "值处理脚本随引用执行。独立的定时或点位触发需要使用数据库写入或点位联动脚本。");
            return;
        }

        if (intent.Type is { } requested && script.TriggerType != requested)
            throw Invalid("AI_SCRIPT_TRIGGER_MISMATCH", english,
                $"The user requested {TriggerName(requested, true)}. Select that trigger before submitting.",
                $"用户要求使用{TriggerName(requested, false)}，请按该触发方式配置后重新提交。");
        if (creating && hasPlan && !selectsType)
            throw Invalid("AI_SCRIPT_TRIGGER_REQUIRED", english,
                "Specify Manual, Interval, or TagChanged explicitly. Ask if the user has not specified a trigger.",
                "请明确选择仅手动、固定周期或点位变化。用户未指定触发方式时请先确认。");
        if (Has("timeoutSeconds") && script.TimeoutSeconds is < 1 or > 300)
            throw Invalid("AI_SCRIPT_TRIGGER_INVALID", english,
                "Execution timeout must be between 1 and 300 seconds.", "执行超时必须在 1 至 300 秒之间。");

        switch (script.TriggerType)
        {
            case ScriptTriggerType.Manual:
                if (suppliesInterval || suppliesPoint)
                    throw ConflictingFields(english);
                break;
            case ScriptTriggerType.Interval:
                if (suppliesPoint)
                    throw ConflictingFields(english);
                if (script.IntervalSeconds is < 1 or > 86400 || hasPlan && (creating || selectsType) && !suppliesInterval)
                    throw Invalid("AI_SCRIPT_TRIGGER_INTERVAL", english,
                        "Specify a fixed interval of 1 to 86400 whole seconds.", "请指定固定周期，范围为 1 至 86400 整秒。");
                if (intent.Seconds is { } seconds && script.IntervalSeconds != seconds)
                    throw Invalid("AI_SCRIPT_TRIGGER_MISMATCH", english,
                        "The fixed interval must match the period requested by the user.", "固定周期必须与用户要求的时间间隔一致。");
                break;
            case ScriptTriggerType.TagChanged:
                if (suppliesInterval)
                    throw ConflictingFields(english);
                if (string.IsNullOrWhiteSpace(script.TriggerTagPath))
                    throw Invalid("AI_SCRIPT_TRIGGER_POINT", english,
                        "Resolve the trigger point and supply its exact path. Ask if the point is ambiguous.",
                        "请确认触发点位并提供其完整路径。存在重名时请先向用户确认。");
                if (Has("debounceMilliseconds") && script.DebounceMilliseconds is < 0 or > 60000)
                    throw Invalid("AI_SCRIPT_TRIGGER_INVALID", english,
                        "The minimum gap between point events must be between 0 and 60000 milliseconds.",
                        "点位变化触发的最小间隔必须在 0 至 60000 毫秒之间。");
                if (!Has("tagChangeMode") && (creating || selectsType || intent.Mode.HasValue))
                    script.TagChangeMode = intent.Mode ?? ScriptTagChangeMode.ValueChanged;
                if (intent.Mode is { } mode && script.TagChangeMode != mode)
                    throw Invalid("AI_SCRIPT_TRIGGER_MISMATCH", english,
                        $"Select the requested change condition, {ChangeName(mode, true)}.",
                        $"请按用户要求将变化条件设为{ChangeName(mode, false)}。");
                break;
        }

        bool Has(string field) => changes?.ContainsKey(field) == true;
    }

    internal static AiOperationDetail[] Describe(GatewayScriptDefinition script, string? triggerPointName, bool english)
    {
        string trigger = script.ScriptType == GatewayScriptType.ValueTransform
            ? english ? "Runs when called" : "随引用执行"
            : TriggerName(script.TriggerType, english);
        List<AiOperationDetail> details = [new(english ? "Trigger" : "触发方式", After: trigger)];
        if (script.ScriptType == GatewayScriptType.ValueTransform) return [.. details];
        if (script.TriggerType == ScriptTriggerType.Interval)
            details.Add(new(english ? "Fixed interval (seconds)" : "固定周期（秒）", After: script.IntervalSeconds.ToString(CultureInfo.InvariantCulture)));
        if (script.TriggerType == ScriptTriggerType.TagChanged)
        {
            details.Add(new(english ? "Trigger point" : "触发点位", After: triggerPointName ?? (english ? "Point name unavailable" : "点位名称不可用")));
            details.Add(new(english ? "Change condition" : "变化条件", After: ChangeName(script.TagChangeMode, english)));
            details.Add(new(english ? "Minimum time between triggers (ms)" : "触发最小间隔（毫秒）", After: script.DebounceMilliseconds.ToString(CultureInfo.InvariantCulture)));
        }
        return [.. details];
    }

    private static string TriggerName(ScriptTriggerType trigger, bool english) => trigger switch
    {
        ScriptTriggerType.Manual => english ? "Manual only" : "仅手动触发",
        ScriptTriggerType.Interval => english ? "Fixed interval" : "固定周期触发",
        _ => english ? "Point change" : "点位变化触发"
    };

    private static string ChangeName(ScriptTagChangeMode mode, bool english) => mode switch
    {
        ScriptTagChangeMode.Any => english ? "Any point event" : "任意变化",
        ScriptTagChangeMode.RisingEdge => english ? "Rising edge" : "上升沿",
        ScriptTagChangeMode.FallingEdge => english ? "Falling edge" : "下降沿",
        _ => english ? "Value change only" : "仅值变化"
    };

    private static GatewayAiException ConflictingFields(bool english) => Invalid("AI_SCRIPT_TRIGGER_INVALID", english,
        "Remove the schedule fields that do not belong to the selected trigger.", "请移除与当前触发方式无关的调度参数。");

    private static GatewayAiException Invalid(string code, bool english, string en, string zh) => new(code, english ? en : zh, 422);

    private readonly record struct Intent(ScriptTriggerType? Type, ScriptTagChangeMode? Mode = null, decimal? Seconds = null, bool Ambiguous = false);

    // Check the latest explicit instruction first. A clarification answer may only supply a point name.
    private static Intent FindIntent(IReadOnlyList<string>? requests)
    {
        foreach (string request in requests ?? [])
        {
            Match revision = PositiveMatches(RevisionCue(), request).LastOrDefault() ?? Match.Empty;
            if (revision.Success)
            {
                Intent revised = ReadIntent(request[(revision.Index + revision.Length)..]);
                if (revised.Type.HasValue || revised.Ambiguous) return revised;
            }
            Intent intent = ReadIntent(request);
            if (intent.Type.HasValue || intent.Ambiguous) return intent;
        }
        return default;
    }

    private static Intent ReadIntent(string text)
    {
        decimal[] periods = PositiveMatches(IntervalDuration(), text).Select(ToSeconds).OfType<decimal>().Distinct().Take(2).ToArray();
        bool periodic = periods.Length > 0 || PositiveMatches(IntervalCue(), text).Any();
        bool manual = PositiveMatches(ManualCue(), text).Any();
        bool rise = PositiveMatches(RisingCue(), text).Any();
        bool fall = PositiveMatches(FallingCue(), text).Any();
        bool all = PositiveMatches(AnyChangeCue(), text).Any();
        bool value = PositiveMatches(ValueChangeCue(), text).Any();
        bool point = rise || fall || all || value || PositiveMatches(PointChangeCue(), text).Any();
        if ((manual ? 1 : 0) + (periodic ? 1 : 0) + (point ? 1 : 0) > 1 || periods.Length > 1 || rise && fall)
            return new(null, Ambiguous: true);
        if (periodic) return new(ScriptTriggerType.Interval, Seconds: periods.Length == 1 ? periods[0] : null);
        if (manual) return new(ScriptTriggerType.Manual);
        if (!point) return default;
        ScriptTagChangeMode? mode = rise ? ScriptTagChangeMode.RisingEdge : fall ? ScriptTagChangeMode.FallingEdge :
            all ? ScriptTagChangeMode.Any : value ? ScriptTagChangeMode.ValueChanged : null;
        return new(ScriptTriggerType.TagChanged, mode);
    }

    private static IEnumerable<Match> PositiveMatches(Regex pattern, string text) => pattern.Matches(text)
        .Where(match => !Negation().IsMatch(text[Math.Max(0, match.Index - 28)..match.Index]));

    private static decimal? ToSeconds(Match match)
    {
        string quantity = match.Groups["amount"].Value;
        decimal amount = 1;
        if (quantity.Length != 0 && !decimal.TryParse(quantity, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount))
            return null;
        if (amount > 86400) return amount;
        string unit = match.Groups["unit"].Value.ToLowerInvariant();
        return amount * (unit.StartsWith('h') || unit.Contains('小') ? 3600 : unit.StartsWith('m') || unit.StartsWith('分') ? 60 : 1);
    }

    private const RegexOptions Cues = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    [GeneratedRegex(@"改为|改成|换成|而是|\b(?:change|switch)\s+(?:from\s+[^.;，。\r\n]{1,50}\s+)?to\b", Cues)]
    private static partial Regex RevisionCue();

    [GeneratedRegex(@"(?:不要|不用|不是|并非|不按|不采用|不能|无需|禁止|取消|别|\bnot|\bwithout|\bavoid|\binstead of)\s*(?:设置为|改成|选择|使用|采用|use\s+|run\s+)?\s*$", Cues)]
    private static partial Regex Negation();

    [GeneratedRegex(@"(?:每隔?\s*|(?:固定周期|固定间隔|执行周期|运行周期|定时)\s*(?:是|为|设为|[:：=])?\s*|\b(?:every|once\s+per|interval\s+of)\s+)(?<amount>[0-9]+(?:\.[0-9]+)?)?\s*(?<unit>小时|分钟|秒钟|秒|分(?!组)|hours?\b|hrs?\b|h\b|minutes?\b|mins?\b|m\b|seconds?\b|secs?\b|s\b)", Cues)]
    private static partial Regex IntervalDuration();

    [GeneratedRegex(@"固定周期|固定间隔|定时(?=\s*(?:触发|执行|运行|写入|写库|\d|方式|脚本))|每隔\s*[一二两三四五六七八九十半]|\bfixed\s+(?:time\s+)?interval\b|\b(?:interval|periodic)\s+(?:trigger|schedule)\b", Cues)]
    private static partial Regex IntervalCue();

    [GeneratedRegex(@"(?:仅|只(?:有|能)?|只能|必须)?\s*手动(?:运行|触发|执行|启动|模式)|(?:仅|只)\s*手动|(?:仅|只)(?:有)?(?:我|用户|人)点击.{0,8}(?:执行|运行|触发)|\bmanual(?:\s+only|\s+trigger|\s+execution|\s+run)\b|\b(?:run|trigger|execute)\s+(?:it\s+)?manually\b|\bonly\s+when\s+(?:I|the\s+user)\s+clicks?\b", Cues)]
    private static partial Regex ManualCue();

    [GeneratedRegex(@"上升沿|(?:从|由)\s*(?:0|false|假)\s*(?:变为|变成|到|->|→)\s*(?:1|true|真)|\brising\s+edge\b", Cues)]
    private static partial Regex RisingCue();

    [GeneratedRegex(@"下降沿|(?:从|由)\s*(?:1|true|真)\s*(?:变为|变成|到|->|→)\s*(?:0|false|假)|\bfalling\s+edge\b", Cues)]
    private static partial Regex FallingCue();

    [GeneratedRegex(@"任意变化|(?:包含|包括)质量变化|质量变化\s*(?:也|都)(?:触发|执行)|\bany\s+(?:point\s+|tag\s+)?change\b|\binclud(?:e|es|ing)\s+quality\s+changes?\b", Cues)]
    private static partial Regex AnyChangeCue();

    [GeneratedRegex(@"(?:值|数值)(?:发生)?(?:变化|变动|改变|改动)(?=\s*(?:时|后|才|就|则|即|触发|执行|运行|写入|写库|[，。；]|$))|\b(?:on|when)\s+(?:the\s+)?(?:point\s+|tag\s+)?value\s+changes?\b|\bvalue\s+change\s+(?:only|trigger)\b", Cues)]
    private static partial Regex ValueChangeCue();

    [GeneratedRegex(@"(?:点位|标签)\s*(?:发生)?(?:变化|变动|改变)(?=\s*(?:时|后|才|就|则|即|触发|执行|运行|写入|写库|[，。；]|$))|(?:变化|变动|改变)(?=\s*(?:时|后)(?:才|就|即)?\s*(?:触发|执行|运行|写入|写库))|\b(?:point|tag)\s+change\s+(?:trigger|event)\b|\bon\s+(?:point|tag)\s+changes?\b|\bwhen\s+[^.;\r\n]{1,50}?\s+changes\b", Cues)]
    private static partial Regex PointChangeCue();
}
