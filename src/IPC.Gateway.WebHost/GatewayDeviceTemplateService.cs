using IPC.Gateway.Core.Application.Gateway;
using IPC.Gateway.Core.Application.Gateway.Contracts;
using IPC.Plc.Communication.Infrastructure;
using System.Text.Json;

namespace IPC.Gateway.WebHost;

public sealed class GatewayDeviceTemplateService
{
    private readonly IGatewayApplicationService _gateway;
    private static readonly IReadOnlyList<DeviceTemplateDefinition> BuiltIn = CreateTemplates();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public GatewayDeviceTemplateService(IGatewayApplicationService gateway)
    {
        _gateway = gateway;
    }

    public IReadOnlyList<GatewayDeviceTemplateSummary> ListTemplates()
    {
        return GetTemplates().Select(template => new GatewayDeviceTemplateSummary
        {
            DriverId = template.DriverId,
            DefaultPort = template.DefaultPort,
            DefaultHost = template.DefaultHost,
            DefaultStation = template.DefaultStation,
            TemplateId = template.TemplateId,
            Name = template.Name,
            NameEn = template.NameEn,
            DescriptionEn = template.DescriptionEn,
            Protocol = template.Protocol,
            Description = template.Description,
            GroupCount = template.Groups.Count,
            TagCount = template.Groups.Sum(group => group.Tags.Count)
        }).ToList();
    }

    public GatewayDeviceTemplateApplyResult Apply(string templateId, GatewayDeviceTemplateApplyRequest request)
    {
        var device = Prepare(templateId, request, _gateway.GetChannels(), _gateway.GetDevices());
        DeviceConfigurationDto savedDevice = _gateway.AddDevice(device);
        return new GatewayDeviceTemplateApplyResult
        {
            Device = savedDevice,
            AddedGroupCount = device.Groups.Count,
            AddedTagCount = device.Groups.Sum(group => group.Tags.Count)
        };
    }

    internal static SaveDeviceConfigurationCommand Prepare(string templateId, GatewayDeviceTemplateApplyRequest request,
        IEnumerable<ChannelConfigurationDto> channels, IEnumerable<DeviceConfigurationDto> devices)
    {
        DeviceTemplateDefinition template = GetTemplates().FirstOrDefault(item => string.Equals(item.TemplateId, templateId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("Device template was not found: " + templateId);
        request ??= new GatewayDeviceTemplateApplyRequest();
        if (string.IsNullOrWhiteSpace(request.Host) && string.IsNullOrWhiteSpace(template.DefaultHost))
            throw new ArgumentException("请输入设备主机地址。");

        string deviceName = string.IsNullOrWhiteSpace(request.DeviceName) ? template.Name : request.DeviceName.Trim();
        if (devices.Any(item => string.Equals(item.Name, deviceName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Device already exists: " + deviceName);

        if (request.Port is < 0 or > 65535 || request.Station is < 0 or > 255)
            throw new ArgumentException("端口或站号超出范围。");
        if (template.DefaultStation.HasValue && template.Protocol != "ModbusTcp" && request.Station == 0)
            throw new ArgumentException("此设备的站号从 1 开始。");
        var compatible = channels.Where(channel =>
            string.Equals(channel.Protocol, template.Protocol, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(template.DriverId) || string.Equals(channel.DriverId, template.DriverId, StringComparison.OrdinalIgnoreCase))).ToList();
        var channel = string.IsNullOrWhiteSpace(request.ChannelId) ? compatible.FirstOrDefault() :
            compatible.FirstOrDefault(c => string.Equals(c.Id, request.ChannelId, StringComparison.OrdinalIgnoreCase));
        if (channel == null && (!string.IsNullOrWhiteSpace(request.ChannelId) || !BuiltIn.Contains(template)))
            throw new ArgumentException("请先创建并选择与模板协议、驱动一致的通道。");
        return CreateDevice(template, request, deviceName, channel);
    }

    private static SaveDeviceConfigurationCommand CreateDevice(DeviceTemplateDefinition template, GatewayDeviceTemplateApplyRequest request, string deviceName, ChannelConfigurationDto? channel)
    {
        int scanRate = request.DefaultScanRateMs <= 0 ? 1000 : request.DefaultScanRateMs;
        int? station = request.Station ?? template.DefaultStation;
        var device = new SaveDeviceConfigurationCommand
        {
            Id = Guid.NewGuid().ToString("N"),
            ChannelId = channel?.Id ?? string.Empty,
            Name = deviceName,
            Protocol = template.Protocol,
            Enabled = true,
            DefaultScanRateMs = scanRate,
            FailureRetryDelayMs = 1000,
            MaxFailureRetryDelayMs = 30000,
            Connection = new PlcConnectionDto
            {
                Protocol = template.Protocol,
                DriverId = channel?.DriverId ?? template.DriverId,
                Rack = station ?? 0,
                DriverOptionsJson = template.Protocol == "ModbusTcp" && station.HasValue
                    ? JsonSerializer.Serialize(new { modbusUnitId = station.Value })
                    : string.Empty,
                Host = string.IsNullOrWhiteSpace(request.Host) ? template.DefaultHost : request.Host.Trim(),
                Port = request.Port > 0 ? request.Port : template.DefaultPort,
                TimeoutMilliseconds = 3000
            }
        };

        foreach (DeviceTemplateGroup group in template.Groups)
        {
            string groupName = string.IsNullOrWhiteSpace(request.GroupName) ? group.Name :
                template.Groups.Count == 1 ? request.GroupName.Trim() : request.GroupName.Trim() + "_" + group.Name;
            GroupConfigurationDto targetGroup = new GroupConfigurationDto
            {
                Id = Guid.NewGuid().ToString("N"),
                DeviceId = device.Id,
                Name = groupName,
                Enabled = true,
                ScanRateMs = scanRate
            };
            foreach (DeviceTemplateTag tag in group.Tags)
                targetGroup.Tags.Add(CreateTag(device, targetGroup, tag));
            device.Groups.Add(targetGroup);
        }

        return device;
    }

    private static TagConfigurationDto CreateTag(DeviceConfigurationDto device, GroupConfigurationDto group, DeviceTemplateTag source)
    {
        return new TagConfigurationDto
        {
            Id = Guid.NewGuid().ToString("N"),
            DeviceId = device.Id,
            GroupId = group.Id,
            Protocol = device.Protocol,
            Name = source.Name,
            Address = source.Address,
            DataType = source.DataType,
            AccessMode = source.AccessMode,
            Enabled = true,
            MqttPublishEnabled = true,
            Unit = source.Unit,
            Scaling = new ScalingConfigurationDto { Enabled = source.Multiplier != 1, Multiplier = source.Multiplier, DecimalPlaces = source.DecimalPlaces },
            PointCode = source.PointCode,
            Description = source.Description
        };
    }

    private static IEnumerable<DeviceTemplateDefinition> GetTemplates()
    {
        return BuiltIn.Concat(PlcDriverPluginRegistry.GetDeviceTemplateCatalogs().SelectMany(catalog =>
            JsonSerializer.Deserialize<List<DeviceTemplateDefinition>>(catalog, Json) ?? []))
            .DistinctBy(template => template.TemplateId, StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<DeviceTemplateDefinition> CreateTemplates()
    {
        return new List<DeviceTemplateDefinition>
        {
            new DeviceTemplateDefinition("modbus-tcp-basic", "Modbus TCP Standard Machine", "ModbusTcp", "Common status, alarm, speed and temperature points.", "127.0.0.1", 502)
                .AddGroup("Process", new[]
                {
                    Tag("RunStatus", "00001", "Boolean", "Read", "", "RUN", "Machine running state."),
                    Tag("FaultStatus", "00002", "Boolean", "Read", "", "FAULT", "Machine fault state."),
                    Tag("Speed", "40001", "Float", "Read", "rpm", "SPEED", "Main speed feedback."),
                    Tag("Temperature", "40003", "Float", "Read", "degC", "TEMP", "Process temperature.")
                }),
            new DeviceTemplateDefinition("siemens-s7-basic", "Siemens S7 Standard Machine", "SiemensS7", "Baseline S7 tags for production equipment.", "192.168.0.10", 102)
                .AddGroup("Process", new[]
                {
                    Tag("RunStatus", "DB1.DBX0.0", "Boolean", "Read", "", "RUN", "Machine running state."),
                    Tag("FaultStatus", "DB1.DBX0.1", "Boolean", "Read", "", "FAULT", "Machine fault state."),
                    Tag("Speed", "DB1.DBD4", "Float", "Read", "rpm", "SPEED", "Main speed feedback."),
                    Tag("Count", "DB1.DBD8", "Int32", "Read", "pcs", "COUNT", "Production count.")
                }),
            new DeviceTemplateDefinition("opcua-basic", "OPC UA Standard Machine", "OpcUa", "OPC UA node layout for machine status and production count.", "opc.tcp://127.0.0.1", 4840)
                .AddGroup("Process", new[]
                {
                    Tag("RunStatus", "ns=2;s=Machine.RunStatus", "Boolean", "Read", "", "RUN", "Machine running state."),
                    Tag("FaultStatus", "ns=2;s=Machine.FaultStatus", "Boolean", "Read", "", "FAULT", "Machine fault state."),
                    Tag("Temperature", "ns=2;s=Machine.Temperature", "Float", "Read", "degC", "TEMP", "Process temperature."),
                    Tag("Count", "ns=2;s=Machine.Count", "Int32", "Read", "pcs", "COUNT", "Production count.")
                })
        };
    }

    private static DeviceTemplateTag Tag(string name, string address, string dataType, string accessMode, string unit, string pointCode, string description)
    {
        return new DeviceTemplateTag(name, address, dataType == "Boolean" ? "Bool" : dataType,
            accessMode == "Read" ? "ReadOnly" : accessMode, unit, pointCode, description);
    }
}

internal sealed record DeviceTemplateDefinition(string TemplateId, string Name, string Protocol, string Description, string DefaultHost, int DefaultPort, string DriverId = "", int? DefaultStation = null)
{
    public string NameEn { get; init; } = string.Empty;
    public string DescriptionEn { get; init; } = string.Empty;
    public IList<DeviceTemplateGroup> Groups { get; init; } = new List<DeviceTemplateGroup>();

    public DeviceTemplateDefinition AddGroup(string name, IEnumerable<DeviceTemplateTag> tags)
    {
        Groups.Add(new DeviceTemplateGroup(name, tags.ToList()));
        return this;
    }
}

internal sealed record DeviceTemplateGroup(string Name, IList<DeviceTemplateTag> Tags);

internal sealed record DeviceTemplateTag(string Name, string Address, string DataType, string AccessMode = "ReadOnly", string Unit = "", string PointCode = "", string Description = "", double Multiplier = 1, int DecimalPlaces = 2);
