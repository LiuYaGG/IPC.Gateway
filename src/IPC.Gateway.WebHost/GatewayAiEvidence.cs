using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using IPC.EdgeGateway;
using IPC.Runtime.Engine;

namespace IPC.Gateway.WebHost;

internal static class GatewayAiEvidence
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(UnicodeRanges.All),
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    internal static AiEvidence DiagnosticsEvidence(DeviceAcquisitionReport report, string? channelId) =>
        new("diagnostic", report.DeviceId, report.DeviceId + "@" + report.ObservedAtUtc.ToString("O", CultureInfo.InvariantCulture),
            Utc(report.ObservedAtUtc), DeviceId: report.DeviceId, Text: JsonSerializer.Serialize(new
            {
                report.ObservedSinceUtc, report.WindowSeconds, report.ToleranceMs, report.Expected, report.OnTime,
                report.Late, report.Failed, report.Missed, report.OnTimePercent, report.MaxGapMs, report.P95GapMs, report.IsolatedCount,
                SlowTags = report.SlowTags.Take(4)
                    .Select(tag => new { tag.TagId, tag.PeriodMs, tag.Missed, tag.MaxGapMs, tag.GapOngoing }),
                Events = report.Events
                    .OrderByDescending(e => e.TimestampUtc).Take(4)
                    .Select(e => new { e.TimestampUtc, e.Kind, e.TagId }),
                Incidents = report.ConnectionIncidents.OrderByDescending(i => i.StartedUtc).Take(3)
                    .Select(i => new { i.StartedUtc, i.RecoveredUtc })
            }, Json), ChannelId: channelId);

    internal static AiEvidence AlarmEvidence(GatewayAlarmRecord alarm, bool fromJournal = true)
    {
        string title = !string.IsNullOrWhiteSpace(alarm.RuleName) ? alarm.RuleName :
            !string.IsNullOrWhiteSpace(alarm.TagName) ? alarm.TagName : alarm.EventId;
        string? path = !string.IsNullOrWhiteSpace(alarm.TagName) ?
            HistoryValuePath.Build(alarm.ChannelName, alarm.DeviceName, string.IsNullOrEmpty(alarm.GroupId) ? null : alarm.GroupName,
                alarm.TagName) : null;
        return new("alarm", Clip(title, 160), alarm.EventId, Utc(alarm.Timestamp), path == null ? null : Clip(path, 512),
            alarm.DeviceId, alarm.TagId, Text: JsonSerializer.Serialize(new
            {
                alarm.EventId, alarm.Timestamp, alarm.Source, alarm.RuleId, Rule = Clip(alarm.RuleName, 120),
                Tag = path == null ? null : Clip(path, 256), alarm.EventType, State = Clip(alarm.DisplayState, 80),
                alarm.Value, alarm.Threshold, Message = Clip(alarm.Message, 300),
                AlarmStatus = fromJournal ? alarm.AlarmStatus : null,
                ProcessingStatus = fromJournal ? alarm.ProcessingStatus : null, alarm.RecoveredAtUtc
            }, Json), ChannelId: alarm.ChannelId, GroupId: alarm.GroupId);
    }

    private static string Clip(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.Length <= maxLength) return value;
        int end = maxLength - 1;
        if (char.IsHighSurrogate(value[end - 1])) end--;
        return value[..end] + "…";
    }

    private static DateTimeOffset Utc(DateTime value) => new(value.ToUniversalTime());
}
