using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using IPC.Gateway.Core.Application.Gateway;
using IPC.Gateway.Core.Application.Gateway.Contracts;
using IPC.Gateway.Core.Domain.Gateway;
using IPC.Gateway.Core.Gateway;
using IPC.Plc.Communication.Core;
using IPC.Runtime.Configuration;
using IPC.Runtime.Engine;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiOperations
{
    private const string ChannelFields = "name enabled protocol driverId maxConcurrentDevicePolls schedulingWeight";
    private const string DeviceFields = "name enabled connection defaultScanRateMs failureRetryDelayMs maxFailureRetryDelayMs";
    private const string GroupFields = "name enabled scanRateMs";
    private const string TagFields = "name enabled address meterAddress meterDataIdentifier meterType dataType elementCount elementOffset mqttPublishEnabled accessMode scanRateMs failureRetryDelayMs unit pointCode assetPath businessType source precision scaling cleaning alarm description isVirtual virtualModel";
    private static readonly ManagedAction[] DeviceActions =
    [
        DeviceAction("channel-create", "新建通道", "Create channel", "changes: {name, protocol, ...}. Fields: " + ChannelFields,
            GatewayAuthEndpoints.CanCreateChannel, new { changes = new { name = "Modbus", protocol = "ModbusTcp" } }),
        DeviceAction("channel-update", "编辑通道", "Edit channel", "id: exact channel ID; changes: {changed fields only}. Fields: " + ChannelFields, GatewayAuthEndpoints.CanEditChannel),
        DeviceAction("channel-delete", "删除通道", "Delete channel and its devices", "id: exact channel ID", GatewayAuthEndpoints.CanDeleteChannel),
        DeviceAction("device-create", "新建设备", "Create device", "parentId: exact channel ID; changes: {name,connection,...}. Fields: " + DeviceFields,
            GatewayAuthEndpoints.CanCreateDevice, new { parentId = "<channelId>", changes = new { name = "PLC", connection = new { host = "<host>", port = 502 } } }),
        DeviceAction("device-update", "编辑设备", "Edit device", "id: exact device ID; changes: {changed fields only}. Fields: " + DeviceFields + "; connection fields include host, port, rack, slot, timeoutMilliseconds, wordOrder, transport, dataBits, serialParity, serialStopBits and OPC settings.", GatewayAuthEndpoints.CanEditDevice),
        DeviceAction("device-delete", "删除设备", "Delete device", "id: exact device ID", GatewayAuthEndpoints.CanDeleteDevice),
        DeviceAction("device-template-apply", "应用设备模板", "Apply a device template",
            "Query the templates module and resolve the target channel in inventory first. Supply {templateId, request:{channelId,host,deviceName?,port?,station?,groupName?,defaultScanRateMs?}}.",
            user => GatewayAuthEndpoints.CanCreateDevice(user) && GatewayAuthEndpoints.CanCreateTag(user)),
        DeviceAction("point-table-export", "导出设备点表", "Export device point table",
            "{deviceId}. Prepare a CSV download for the configured device and its groups.", GatewayAuthEndpoints.CanExportTags),
        DeviceAction("point-table-sample", "抽读点表", "Sample point-table tags",
            "{deviceId,groupId?,tagIds}. Supply 1 to 8 resolved readable tags on the device or selected group.",
            GatewayAuthEndpoints.CanRunProtocolDiagnostics),
        DeviceAction("group-create", "新建分组", "Create group", "parentId: exact device ID; changes: {name, ...}. Fields: " + GroupFields, GatewayAuthEndpoints.CanCreateGroup),
        DeviceAction("group-update", "编辑分组", "Edit group", "id: exact group ID; changes: {changed fields only}. Fields: " + GroupFields, GatewayAuthEndpoints.CanEditGroup),
        DeviceAction("group-delete", "删除分组", "Delete group", "id: exact group ID", GatewayAuthEndpoints.CanDeleteGroup),
        DeviceAction("device-tag-create", "新建直属标签", "Create device tag", "parentId: exact device ID; changes: {name,address,dataType,...}. Fields: " + TagFields, GatewayAuthEndpoints.CanCreateTag),
        DeviceAction("group-tag-create", "新建分组标签", "Create group tag", "parentId: exact group ID; changes: {name,address,dataType,...}. Fields: " + TagFields, GatewayAuthEndpoints.CanCreateTag),
        DeviceAction("tag-update", "编辑标签", "Edit tag", "id: exact tag ID; changes: {changed fields only}. Fields: " + TagFields, GatewayAuthEndpoints.CanEditTag),
        DeviceAction("tag-delete", "删除标签", "Delete tag", "id: exact tag ID", GatewayAuthEndpoints.CanDeleteTag),
        DeviceAction("tag-write", "写入标签值", "Write configured tag value", "{deviceId,tagId,groupId?,valueText}. The IDs must identify the exact configured tag. Supply valueText as a string.", GatewayAuthEndpoints.CanWriteTag)
    ];

    private static ManagedAction DeviceAction(string kind, string zh, string en, string input,
        Func<ClaimsPrincipal, bool> check, object? example = null) =>
        new(kind, "devices", zh, en, input, actor => GatewayAuthEndpoints.CanViewDevices(actor) && check(actor), example);

    private ManagementPreview DeviceChange(ProjectConfig project, string revision, string kind, JsonElement input, bool english)
    {
        if (kind == "device-template-apply") return TemplateChange(project, revision, ReadManagement<TemplateInput>(input), english);
        if (kind is "point-table-export" or "point-table-sample")
            return PointTableOperation(project, revision, kind, ReadManagement<PointTableInput>(input), english);
        if (kind == "tag-write") return TagWrite(project, revision, ReadManagement<TagWriteInput>(input), english);
        var arguments = ReadManagement<EntityInput>(input);
        var aggregate = new GatewayProjectAggregate(project);
        var groups = project.Devices.SelectMany(device => device.Groups);
        return kind switch
        {
            "channel-create" => Configure(new ChannelConfigurationDto(), ChannelFields,
                (a, dto) => a.AddChannel(GatewayConfigurationContractMapper.ToConfig(dto)).Id,
                dto => dto.Name, adding: true, require: ["name", "protocol"]),
            "channel-update" => Configure(GatewayConfigurationContractMapper.ToDto(Existing(project.Channels, c => c.Id, arguments.Id)), ChannelFields,
                (a, dto) => a.UpdateChannel(dto.Id, GatewayConfigurationContractMapper.ToConfig(dto)).Id, dto => dto.Name),
            "channel-delete" => DeleteChannel(Existing(project.Channels, c => c.Id, arguments.Id)),
            "device-create" => CreateDevice(Existing(project.Channels, c => c.Id, arguments.ParentId)),
            "device-update" => Configure(GatewayConfigurationContractMapper.ToDto(Existing(project.Devices, d => d.Id, arguments.Id)), DeviceFields,
                (a, dto) => a.UpdateDevice(dto.Id, GatewayConfigurationContractMapper.ToConfig(dto)).Id, dto => dto.Name),
            "device-delete" => DeleteDevice(Existing(project.Devices, d => d.Id, arguments.Id)),
            "group-create" => CreateGroup(Existing(project.Devices, d => d.Id, arguments.ParentId)),
            "group-update" => Configure(GatewayConfigurationContractMapper.ToDto(Existing(groups, g => g.Id, arguments.Id)), GroupFields,
                (a, dto) => a.UpdateGroup(dto.Id, GatewayConfigurationContractMapper.ToConfig(dto)).Id, dto => dto.Name),
            "group-delete" => DeleteGroup(Existing(groups, g => g.Id, arguments.Id)),
            "device-tag-create" => CreateDeviceTag(Existing(project.Devices, d => d.Id, arguments.ParentId)),
            "group-tag-create" => CreateGroupTag(Existing(groups, g => g.Id, arguments.ParentId)),
            "tag-update" => Configure(GatewayConfigurationContractMapper.ToDto(Existing(aggregate.GetAllTags(), t => t.Id, arguments.Id)), TagFields,
                (a, dto) => a.UpdateTag(dto.Id, GatewayConfigurationContractMapper.ToConfig(dto)).Id, dto => dto.Name),
            "tag-delete" => DeleteTag(Existing(aggregate.GetAllTags(), t => t.Id, arguments.Id)),
            _ => throw ManagementInvalid()
        };

        ManagementPreview Configure<T>(T before, string fields, Func<GatewayProjectAggregate, T, string> apply,
            Func<T, string> name, bool adding = false, string? parent = null, string[]? require = null)
        {
            if (arguments.Changes == null || require?.Any(key => !arguments.Changes.ContainsKey(key)) == true ||
                (adding ? arguments.Id != null : arguments.ParentId != null)) throw ManagementInvalid();
            RequireEnum<PlcProtocol>(arguments.Changes, "protocol");
            RequireEnum<PlcDataType>(arguments.Changes, "dataType");
            RequireEnum<TagAccessMode>(arguments.Changes, "accessMode");
            if (arguments.Changes["connection"] is JsonObject connection)
            {
                if (connection.ContainsKey("protocol") || connection.ContainsKey("driverId")) throw ManagementInvalid();
                ValidateConnectionEnum(connection);
            }
            var after = Patch(before, arguments.Changes, fields);
            string target = Required(adding ? name(after) : name(before), 256);
            if (parent != null) target = $"{parent}.{target}";
            var details = Changes(before, after, arguments.Changes, adding);
            return Build(target, details, a => apply(a, after));
        }

        ManagementPreview Build(string target, AiOperationDetail[] details, Func<GatewayProjectAggregate, string> apply)
        {
            apply(aggregate);
            var validation = ProjectConfigValidator.Validate(project);
            if (!validation.IsValid) throw new InvalidOperationException(string.Join(" · ", validation.Errors.Take(4)));
            return ProjectChange(revision, target, details, candidate => new { id = apply(new GatewayProjectAggregate(candidate)) });
        }

        ManagementPreview CreateDevice(ChannelConfig parent) => Configure(new DeviceConfigurationDto
        {
            ChannelId = parent.Id, Protocol = parent.Protocol.ToString(),
            Connection = new PlcConnectionDto { Protocol = parent.Protocol.ToString(), DriverId = parent.DriverId }
        }, DeviceFields, (a, dto) => a.AddDevice(GatewayConfigurationContractMapper.ToConfig(dto)).Id, dto => dto.Name,
            adding: true, parent: parent.Name, require: ["name", "connection"]);

        ManagementPreview CreateGroup(DeviceConfig parent) => Configure(new GroupConfigurationDto { DeviceId = parent.Id },
            GroupFields, (a, dto) => a.AddGroup(parent.Id, GatewayConfigurationContractMapper.ToConfig(dto)).Id, dto => dto.Name,
            adding: true, parent: parent.Name, require: ["name"]);

        ManagementPreview CreateDeviceTag(DeviceConfig parent) => Configure(new TagConfigurationDto { DeviceId = parent.Id },
            TagFields, (a, dto) => a.AddDeviceTag(parent.Id, GatewayConfigurationContractMapper.ToConfig(dto)).Id, dto => dto.Name,
            adding: true, parent: parent.Name, require: ["name", "dataType"]);

        ManagementPreview CreateGroupTag(GroupConfig parent) => Configure(new TagConfigurationDto { DeviceId = parent.DeviceId, GroupId = parent.Id },
            TagFields, (a, dto) => a.AddGroupTag(parent.Id, GatewayConfigurationContractMapper.ToConfig(dto)).Id, dto => dto.Name,
            adding: true, parent: Existing(project.Devices, d => d.Id, parent.DeviceId).Name + "." + parent.Name, require: ["name", "dataType"]);

        ManagementPreview Remove(string name, int count, string impact, Func<GatewayProjectAggregate, string> apply)
        {
            if (arguments.Changes != null || arguments.ParentId != null) throw ManagementInvalid();
            return Build(name, [new(impact, count.ToString(System.Globalization.CultureInfo.InvariantCulture), "0")], apply);
        }
        ManagementPreview DeleteChannel(ChannelConfig channel)
        {
            var devices = project.Devices.Where(device => ExactId(device.ChannelId, channel.Id)).ToArray();
            int tags = devices.Sum(CountTags);
            return Remove(channel.Name, devices.Length,
                english ? $"Devices removed ({tags} tags)" : $"删除设备（含 {tags} 个点位）", a => a.DeleteChannel(channel.Id).Id);
        }
        ManagementPreview DeleteDevice(DeviceConfig device) => Remove(device.Name, CountTags(device), english ? "Tags removed" : "删除点位",
            a => a.DeleteDevice(device.Id).Id);
        ManagementPreview DeleteGroup(GroupConfig group) => Remove(group.Name, group.Tags.Count, english ? "Tags removed" : "删除点位",
            a => a.DeleteGroup(group.Id).Id);
        ManagementPreview DeleteTag(TagConfig tag) => Remove(tag.Name, 1, english ? "Tags removed" : "删除点位", a => a.DeleteTag(tag.Id).Id);
        static int CountTags(DeviceConfig device) => device.Tags.Count + device.Groups.Sum(group => group.Tags.Count);
    }

    private sealed record TemplateInput(string? TemplateId, GatewayDeviceTemplateApplyRequest? Request);
    private sealed record PointTableInput(string? DeviceId, string? GroupId, string[]? TagIds);

    private ManagementPreview PointTableOperation(ProjectConfig project, string revision, string kind, PointTableInput input, bool english)
    {
        var device = Existing(project.Devices, item => item.Id, input.DeviceId);
        var channel = Existing(project.Channels, item => item.Id, device.ChannelId);
        string target = $"{channel.Name}.{device.Name}";
        if (kind == "point-table-export")
        {
            if (input.GroupId != null || input.TagIds != null) throw ManagementInvalid();
            var result = new { channelId = channel.Id, deviceId = device.Id };
            return new(target, [new(english ? "File format" : "文件格式", After: "CSV")], revision,
                (_, _) => Task.FromResult(Results.Ok(result)));
        }

        var group = input.GroupId == null ? null : Existing(device.Groups, item => item.Id, input.GroupId);
        if (!channel.Enabled || !device.Enabled || group?.Enabled == false || input.TagIds is not { Length: >= 1 and <= 8 } ids ||
            ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Length) throw ManagementInvalid();
        var readable = group == null ? device.Tags.Concat(device.Groups.Where(item => item.Enabled).SelectMany(item => item.Tags)) : group.Tags;
        var tags = ids.Select(id => Existing(readable, item => item.Id, id)).ToArray();
        if (tags.Any(tag => !CanRead(tag))) throw ManagementInvalid();
        var request = new TagPreflightRequest(channel.Id, device.Id, group?.Id, null, null, tags.Select(tag => tag.Id).ToArray());
        return new(group == null ? target : $"{target}.{group.Name}", tags.Select(tag => new AiOperationDetail(tag.Name, After: tag.Address)).ToArray(),
            revision, (context, _) => TagPreflightEndpoints.Sample(context, request, Gateway, services.GetRequiredService<IGatewayAuditLogStore>()));
    }

    private ManagementPreview TemplateChange(ProjectConfig project, string revision, TemplateInput input, bool english)
    {
        var request = input.Request ?? throw ManagementInvalid();
        var channel = Existing(project.Channels, item => item.Id, request.ChannelId);
        request.Host = Required(request.Host, 256);
        if (request.DeviceName?.Length > 128 || request.GroupName?.Length > 128 || request.DefaultScanRateMs is < 0 or > 86400000)
            throw ManagementInvalid();
        var template = GatewayDeviceTemplateService.Prepare(Required(input.TemplateId), request,
            [GatewayConfigurationContractMapper.ToDto(channel)], project.Devices.Select(GatewayConfigurationContractMapper.ToDto));
        int groups = template.Groups.Count;
        int tags = template.Groups.Sum(group => group.Tags.Count);
        string target = $"{channel.Name}.{template.Name}";
        var gatewayProject = new GatewayProjectAggregate(project);
        SaveDevice(gatewayProject);
        var validation = ProjectConfigValidator.Validate(project);
        if (!validation.IsValid) throw new InvalidOperationException(string.Join(" · ", validation.Errors.Take(4)));
        return ProjectChange(revision, target,
            [new(english ? "Template" : "模板", After: input.TemplateId),
             new(english ? "Connection" : "连接地址", After: $"{template.Connection.Host}:{template.Connection.Port}"),
             new(english ? "New groups" : "新增分组", After: groups.ToString()),
             new(english ? "New tags" : "新增点位", After: tags.ToString())],
            candidate => new { id = SaveDevice(new GatewayProjectAggregate(candidate)).Id, groups, tags });

        DeviceConfig SaveDevice(GatewayProjectAggregate aggregate) => aggregate.AddDevice(GatewayConfigurationContractMapper.ToConfig(template));
    }

    private sealed record TagWriteInput(string? DeviceId, string? GroupId, string? TagId, string? ValueText);

    private ManagementPreview TagWrite(ProjectConfig project, string revision, TagWriteInput args, bool english)
    {
        var device = Existing(project.Devices, item => item.Id, args.DeviceId);
        var group = string.IsNullOrEmpty(args.GroupId) ? null : Existing(device.Groups, item => item.Id, args.GroupId);
        var tag = Existing(group?.Tags ?? device.Tags, item => item.Id, args.TagId);
        var channel = Existing(project.Channels, item => item.Id, device.ChannelId);
        if (!channel.Enabled || !device.Enabled || group?.Enabled == false || !tag.Enabled || tag.IsVirtual ||
            tag.AccessMode == TagAccessMode.ReadOnly || args.ValueText is not { Length: <= 4096 } value)
            throw ManagementInvalid();
        if (!RuntimeEngine.TryValidateWriteValue(tag.DataType, value, tag.ElementCount, out string error))
            throw new GatewayAiException("AI_WRITE_VALUE", error, 422);
        string path = string.Join(".", new[] { channel.Name, device.Name, group?.Name, tag.Name }.Where(part => part != null));
        return new(path, [new(english ? "Address" : "地址", After: tag.Address),
            new(english ? "Data type" : "数据类型", After: tag.DataType.ToString()),
            new(english ? "Write value" : "写入值", After: value)], revision, async (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (!ha.BusinessReady || Gateway.ProjectRevision != revision) throw Stale();
            var result = await services.GetRequiredService<IGatewayApplicationService>().WriteTagAsync(new WriteTagCommand
            {
                ChannelId = channel.Id, DeviceId = device.Id, GroupId = group?.Id ?? "", TagId = tag.Id,
                DataType = tag.DataType.ToString(), ValueText = value
            });
            return Results.Json(result, statusCode: result.Success ? 200 : 422);
        });
    }
}
