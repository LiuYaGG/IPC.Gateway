using System.Security.Claims;
using IPC.Gateway.Core.Domain.Gateway;
using IPC.Plc.Communication.Core;
using IPC.Runtime.Configuration;

namespace IPC.Gateway.WebHost;

internal sealed record AiTableRow(int Row, string? Sheet, string? GroupName, string Name, string Address, string DataType,
    string? AccessMode, int? ElementCount, int? ElementOffset, int? ScanRateMs, string? Unit, string? PointCode, string? Description,
    bool? Enabled);

internal sealed record AiTableDevice(string Name, string? Host, int? Port, int? Rack, int? Slot, int? ScanRateMs, bool? Enabled);
internal sealed record AiTableDestination(string ChannelId, string? DeviceId, string? GroupId, AiTableDevice? NewDevice,
    string? Duplicates, int ExpectedRows);

internal sealed partial class GatewayAiOperations
{
    internal object PrepareTableImport(ClaimsPrincipal user, string owner, string session, long policyRevision, AiTableDestination destination,
        AiTableRow[] rows, bool english, CancellationToken token)
    {
        var project = Gateway.GetProjectWithRevision(out string revision);
        var preview = StageTableImport(project, destination, rows, revision, token);
        bool Allowed(ClaimsPrincipal actor) => GatewayAuthEndpoints.CanViewDevices(actor) && GatewayAuthEndpoints.CanImportTags(actor) &&
            (destination.NewDevice == null || GatewayAuthEndpoints.CanCreateDevice(actor)) &&
            (preview.NewGroups == 0 || GatewayAuthEndpoints.CanCreateGroup(actor)) &&
            (preview.Report.Added == 0 || GatewayAuthEndpoints.CanCreateTag(actor)) &&
            (preview.Report.Updated == 0 || GatewayAuthEndpoints.CanEditTag(actor));
        if (!Allowed(user)) throw Forbidden();
        if (preview.Report.Errors > 0)
            return new { status = "blocked", errors = preview.Report.Errors, issues = preview.Report.Issues.Where(issue => issue.Severity == "error").Take(35) };

        var details = new List<AiOperationDetail>
        {
            new(english ? "Target" : "目标", After: preview.Target),
            new(english ? "Input rows" : "文件行数", After: preview.Report.Rows.ToString()),
            new(english ? "New groups" : "新增分组", After: preview.NewGroups.ToString()),
            new(english ? "New tags" : "新增点位", After: preview.Report.Added.ToString()),
            new(english ? "Updated tags" : "更新点位", After: preview.Report.Updated.ToString()),
            new(english ? "Skipped duplicates" : "跳过重复", After: preview.Skipped.ToString()),
            new(english ? "Warnings" : "预检警告", After: preview.Report.Warnings.ToString())
        };
        if (destination.NewDevice is { } device)
        {
            if (!string.IsNullOrWhiteSpace(device.Host))
                details.Add(new(english ? "New device connection" : "新建设备连接",
                    After: $"{device.Host}:{device.Port} · Rack {device.Rack ?? 0} · Slot {device.Slot ?? 0}"));
            details.Add(new(english ? "New device status" : "新建设备状态",
                After: device.Enabled == true ? english ? "Enabled" : "启用" : english ? "Disabled" : "停用"));
        }
        foreach (var item in preview.Report.Issues.Where(issue => issue.Severity == "warning").Take(20))
            details.Add(new($"{item.Row} · {item.Path}", After: $"{item.Code} · {item.Address} {item.Detail}".Trim()));
        details.AddRange(preview.Rows);
        return AddConfirmedOperation(owner, session, policyRevision, "table-import", english ? "Import point table" : "导入点表",
            english ? "Review the point table and confirm to save the changes together." : "请检查点位与目标，确认后一次性保存。",
            preview.Target, "devices", details.ToArray(), Allowed, english, revision, async (_, ct) =>
            {
                var result = await Gateway.MutateDeviceProjectAsync(current =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (Gateway.ProjectRevision != revision) throw Stale();
                    var final = StageTableImport(current, destination, rows, revision, ct);
                    if (final.Report.Errors > 0) throw InvalidTable("点表预检失败，请重新准备导入。");
                    return final;
                });
                return Results.Ok(new { success = true, result.Report.Added, result.Report.Updated, result.NewGroups, result.Skipped });
            });
    }

    private sealed record TablePreview(string Target, TagPreflightReport Report, int NewGroups, int Skipped, AiOperationDetail[] Rows);

    private static TablePreview StageTableImport(ProjectConfig project, AiTableDestination destination, AiTableRow[] rows,
        string revision, CancellationToken token)
    {
        var report = new TagPreflightReport { Revision = revision, Rows = rows.Length };
        if (rows.Length == 0 || destination.ExpectedRows != rows.Length ||
            destination.Duplicates is not (null or "reject" or "skip" or "update"))
            throw InvalidTable("导入行数、重复项处理方式或目标无效。");
        var aggregate = new GatewayProjectAggregate(project);
        var channel = project.Channels.SingleOrDefault(item => Same(item.Id, destination.ChannelId))
            ?? throw InvalidTable("请选择已存在的通道。");
        var device = destination.NewDevice == null
            ? project.Devices.SingleOrDefault(item => Same(item.ChannelId, channel.Id) && Same(item.Id, destination.DeviceId))
                ?? throw InvalidTable("请选择该通道下已存在的设备。")
            : AddTableDevice(aggregate, channel, destination);
        var group = destination.GroupId == null ? null :
            device.Groups.SingleOrDefault(item => Same(item.Id, destination.GroupId))
                ?? throw InvalidTable("请选择该设备中已存在的目标分组。");
        var staged = new Dictionary<TagConfig, int>();
        var origin = new HashSet<(string Sheet, int Row)>();
        var inputs = new HashSet<(string GroupId, string Name)>();
        var details = new List<AiOperationDetail>(rows.Length);
        int newGroups = 0, skipped = 0;
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            string name = row.Name?.Trim() ?? "";
            string address = row.Address?.Trim() ?? "";
            if (!ValidRow(row) || !origin.Add((row.Sheet?.Trim().ToUpperInvariant() ?? "", row.Row)))
            {
                report.Add(true, "invalidTableRow", name, address, row.Sheet ?? "", row.Row);
                continue;
            }
            var targetGroup = group;
            if (!string.IsNullOrWhiteSpace(row.GroupName))
            {
                if (group != null)
                {
                    report.Add(true, "wrongGroup", name, address, row.GroupName, row.Row);
                    continue;
                }
                string groupName = row.GroupName.Trim();
                targetGroup = device.Groups.FirstOrDefault(item => Same(item.Name, groupName));
                if (targetGroup == null)
                {
                    targetGroup = new GroupConfig
                    {
                        Id = Guid.NewGuid().ToString("N"), DeviceId = device.Id, Name = groupName,
                        Enabled = true, ScanRateMs = device.DefaultScanRateMs
                    };
                    device.Groups.Add(targetGroup);
                    newGroups++;
                }
            }
            string groupId = targetGroup?.Id ?? "";
            if (!inputs.Add((groupId, name.ToUpperInvariant())))
            {
                if (destination.Duplicates == "skip") skipped++;
                else report.Add(true, "duplicateRow", name, address, row.Sheet ?? "", row.Row);
                continue;
            }
            var tags = targetGroup?.Tags ?? device.Tags;
            var existing = tags.Where(item => Same(item.Name, name)).Take(2).ToArray();
            if (existing.Length > 0 && destination.Duplicates == "skip") { skipped++; continue; }
            if (existing.Length > 1 || existing.Length > 0 && destination.Duplicates != "update")
            {
                report.Add(true, "duplicateName", name, address, row.Sheet ?? "", row.Row);
                continue;
            }
            var tag = existing.SingleOrDefault();
            string? before = tag == null ? null : Describe(tag);
            if (tag == null)
            {
                tag = new TagConfig { DeviceId = device.Id, GroupId = groupId, AccessMode = TagAccessMode.ReadOnly };
                tags.Add(tag);
                report.Added++;
            }
            else report.Updated++;
            tag.Name = name;
            tag.Address = address;
            tag.DataType = Enum.Parse<PlcDataType>(row.DataType, true);
            tag.AccessMode = row.AccessMode == null ? tag.AccessMode : Enum.Parse<TagAccessMode>(row.AccessMode, true);
            tag.ElementCount = row.ElementCount ?? tag.ElementCount;
            tag.ElementOffset = row.ElementOffset ?? tag.ElementOffset;
            tag.ScanRateMs = row.ScanRateMs ?? tag.ScanRateMs;
            tag.Unit = row.Unit?.Trim() ?? tag.Unit;
            tag.PointCode = row.PointCode?.Trim() ?? tag.PointCode;
            tag.Description = row.Description?.Trim() ?? tag.Description;
            tag.Enabled = row.Enabled ?? tag.Enabled;
            staged.Add(tag, row.Row);
            string path = targetGroup == null ? name : $"{targetGroup.Name}.{name}";
            details.Add(new($"{row.Sheet ?? "CSV"} · {row.Row} · {path}", before, Describe(tag)));
        }
        if (staged.Count == 0 && report.Errors == 0)
            report.Add(true, "emptyImport", "", "", "");
        if (staged.Count > 0)
            TagPreflight.InspectStaged(project, device, staged, report, token);
        if (report.Errors == 0)
        {
            ProjectConfigStore.Normalize(project);
            var validated = ProjectConfigValidator.Validate(project);
            foreach (string error in validated.Errors)
                report.Add(true, "projectValidation", device.Name, "", error);
        }
        string target = group == null ? $"{channel.Name}.{device.Name}" : $"{channel.Name}.{device.Name}.{group.Name}";
        return new(target, report, newGroups, skipped, details.ToArray());
    }

    private static DeviceConfig AddTableDevice(GatewayProjectAggregate aggregate, ChannelConfig channel, AiTableDestination destination)
    {
        var input = destination.NewDevice!;
        if (destination.DeviceId != null || destination.GroupId != null || !ValidName(input.Name, 128) ||
            aggregate.Project.Devices.Any(device => Same(device.ChannelId, channel.Id) && Same(device.Name, input.Name.Trim())) ||
            input.Host?.Length > 256 || input.Host?.Any(char.IsControl) == true || input.Port is <= 0 or > 65535 ||
            input.Rack is < 0 or > 255 || input.Slot is < 0 or > 255 ||
            input.ScanRateMs is <= 0 or > 86400000)
            throw InvalidTable("新设备名称、连接参数、采集周期或目标范围无效。");
        if (channel.Protocol != PlcProtocol.VirtualPlc && (string.IsNullOrWhiteSpace(input.Host) || input.Port == null))
            throw InvalidTable("新设备需要明确的连接地址和端口。");
        var result = new DeviceConfig
        {
            ChannelId = channel.Id, Name = input.Name.Trim(), Protocol = channel.Protocol, Enabled = input.Enabled == true,
            DefaultScanRateMs = input.ScanRateMs ?? 1000
        };
        result.Connection.Host = input.Host?.Trim() ?? "";
        result.Connection.Port = input.Port ?? 0;
        result.Connection.Rack = input.Rack ?? result.Connection.Rack;
        result.Connection.Slot = input.Slot ?? result.Connection.Slot;
        result.Connection.DriverId = channel.DriverId;
        return aggregate.AddDevice(result);
    }

    private static bool ValidRow(AiTableRow row) =>
        row != null && row.Row is > 0 and <= 1048576 && ValidName(row.Name, 128) &&
        row.Address is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(row.Address) &&
        Enum.GetNames<PlcDataType>().Contains(row.DataType, StringComparer.OrdinalIgnoreCase) &&
        (row.AccessMode == null || Enum.GetNames<TagAccessMode>().Contains(row.AccessMode, StringComparer.OrdinalIgnoreCase)) &&
        (string.IsNullOrWhiteSpace(row.GroupName) || ValidName(row.GroupName, 128)) &&
        row.Sheet?.Length is null or <= 128 && row.ElementCount is null or > 0 and <= 65535 &&
        row.ElementOffset is null or >= 0 and <= 65535 && row.ScanRateMs is null or >= 0 and <= 86400000 &&
        row.Unit?.Length is null or <= 64 && row.PointCode?.Length is null or <= 128 && row.Description?.Length is null or <= 512;

    private static bool ValidName(string? value, int max) => value is { Length: > 0 } && value.Length <= max &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(c => char.IsControl(c) || c == '/');
    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static GatewayAiException InvalidTable(string message) => new("AI_TABLE_IMPORT_INVALID", message, 422);
    private static string Describe(TagConfig tag) =>
        $"{tag.Address} · {tag.DataType} · {tag.AccessMode} · {tag.ElementCount} · +{tag.ElementOffset}" +
        $" · {tag.ScanRateMs} ms" + (tag.Enabled ? "" : " · disabled") +
        (string.IsNullOrWhiteSpace(tag.Unit) ? "" : "\n" + tag.Unit) +
        (string.IsNullOrWhiteSpace(tag.PointCode) ? "" : "\n" + tag.PointCode) +
        (string.IsNullOrWhiteSpace(tag.Description) ? "" : "\n" + tag.Description);
}
