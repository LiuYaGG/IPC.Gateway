using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using IPC.Gateway.Core.Application.Gateway.Contracts;
using IPC.Gateway.Core.Gateway;
using IPC.Runtime.Configuration;
using IPC.Plc.Communication.Core;
using System.IO.Ports;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiOperations
{
    private const string DiagnosticInput = "Provide exactly one configured deviceId OR one explicit connection object " +
        "(protocol, host, port, rack?, slot?, timeoutMilliseconds?, wordOrder?, transport?, driverId?). " +
        "items are {address,dataType,elementCount?,elementOffset?}; use one item for a single read or write, " +
        "up to 32 for a batch, and no item for basic connection (some drivers require one probe address).";
    private static readonly ManagedAction[] DiagnosticActions =
    [
        new("diagnostic-connect", "protocolDiagnostics", "测试设备连接", "Test device connection", DiagnosticInput,
            GatewayAuthEndpoints.CanRunProtocolDiagnostics),
        new("diagnostic-read", "protocolDiagnostics", "诊断单点读取", "Diagnostic single read", DiagnosticInput,
            GatewayAuthEndpoints.CanRunProtocolDiagnostics),
        new("diagnostic-batch", "protocolDiagnostics", "诊断批量读取", "Diagnostic batch read", DiagnosticInput,
            GatewayAuthEndpoints.CanRunProtocolDiagnostics),
        new("diagnostic-write", "protocolDiagnostics", "诊断单点写入", "Diagnostic single write", DiagnosticInput +
            " For writing, include item.valueText as a string, and set readBack:true only if requested.",
            GatewayAuthEndpoints.CanWriteProtocolDiagnostics)
    ];

    private sealed record ManualDiagnosticInput(string? DeviceId, PlcConnectionDto? Connection,
        List<ProtocolDiagnosticItem>? Items, bool ReadBack);

    private ManagementPreview DiagnosticChange(ProjectConfig project, string projectRevision, string kind, JsonElement input, bool english)
    {
        var parameters = ReadManagement<ManualDiagnosticInput>(input);
        if ((parameters.DeviceId == null) == (parameters.Connection == null)) throw ManagementInvalid();
        var device = parameters.DeviceId == null ? null : Existing(project.Devices, d => d.Id, parameters.DeviceId);
        var connection = device != null ? Connection(device) : GatewayConfigurationContractMapper.ToConfig(parameters.Connection!);
        if (device == null)
        {
            var fields = JsonNode.Parse(input.GetProperty("connection").GetRawText())!.AsObject();
            if (!fields.ContainsKey("protocol")) throw ManagementInvalid();
            RequireEnum<PlcProtocol>(fields, "protocol");
            ValidateConnectionEnum(fields);
        }
        string operation = kind["diagnostic-".Length..];
        var request = new ProtocolDiagnosticRequest
        {
            Operation = operation,
            Connection = connection,
            Items = parameters.Items ?? [],
            ConfirmWrite = operation == "write",
            ReadBack = parameters.ReadBack
        };
        if (request.Items.Any(item => item is { ValueText.Length: > 4096 }) ||
            (operation != "write" && (parameters.ReadBack || request.Items.Any(item => item?.ValueText != null))))
            throw ManagementInvalid();
        if (ProtocolDiagnosticEndpoints.Validate(request) is { } error)
            throw new GatewayAiException("AI_DIAGNOSTIC_INPUT", GatewayAiModelData.CleanText(error), 422);

        string endpoint = $"{connection.Protocol} · {GatewayAiModelData.CleanText(connection.Host)}:{connection.Port}";
        string target = device == null ? endpoint : $"{device.Name} · {endpoint}";
        var details = request.Items.Select(item => new AiOperationDetail(item.Address, After:
            $"{item.DataType} · {item.ElementCount} · {(english ? "offset" : "偏移")} {item.ElementOffset}" +
            (item.ValueText == null ? "" : $" · {(english ? "write" : "写入")} {item.ValueText}"))).ToArray();
        string? revision = device == null ? null : projectRevision;
        return new(target, details, revision, async (context, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (!ha.BusinessReady || revision != null && Gateway.ProjectRevision != revision) throw Stale();
            var response = await ProtocolDiagnosticEndpoints.RunAsync(context, request, Gateway,
                services.GetRequiredService<IGatewayAuditLogStore>());
            if (response is not IValueHttpResult value || (response as IStatusCodeHttpResult)?.StatusCode is >= 400)
                return response;
            var body = JsonSerializer.SerializeToElement(value.Value, ManagementJson);
            return body.TryGetProperty("data", out var data) && data.TryGetProperty("outcome", out var outcome) &&
                outcome.GetString() == "Success" ? response : Results.Json(value.Value, statusCode: 422);
        });
    }

    private static void ValidateConnectionEnum(JsonObject fields)
    {
        RequireEnum<PlcWordOrder>(fields, "wordOrder");
        RequireEnum<NetworkTransport>(fields, "transport");
        RequireEnum<Parity>(fields, "serialParity");
        RequireEnum<StopBits>(fields, "serialStopBits");
    }
}
