using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using IPC.EdgeGateway;
using IPC.Gateway.Core.Domain.Users;
using IPC.Gateway.Core.Gateway;
using IPC.Gateway.HighAvailability;
using IPC.Gateway.Scripting.Application;
using IPC.Runtime.Engine;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiReadTools(
    GatewayCoreService gateway,
    GatewayHaClient ha,
    GatewayScriptManager scripts,
    GatewayIndustrialSecurityOptions security,
    GatewayAccountSecurityOptions accountSecurity,
    GatewaySecretProtectionOptions secretProtection,
    IServiceProvider services,
    TimeProvider clock,
    ILogger<GatewayAiReadTools> log)
{
    private const int MaxModuleItems = 4;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    internal IReadOnlyList<AiEvidence> ReadDiagnostics(ClaimsPrincipal user, string deviceId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!GatewayAuthEndpoints.CanViewDevices(user) || gateway.Runtime is not RuntimeEngine runtime) return [];
        var device = gateway.CurrentProject.Devices.FirstOrDefault(d => Same(d.Id, deviceId));
        if (device == null || runtime.GetAcquisitionReport(device.Id, null) is not { } report) return [];
        return [GatewayAiEvidence.DiagnosticsEvidence(report, device.ChannelId)];
    }

    internal async Task<IReadOnlyList<AiEvidence>> CollectModuleAsync(ClaimsPrincipal user, string topic, string[] terms,
        CancellationToken ct)
    {
        try
        {
            var record = await ReadModuleAsync(user, topic, terms, ct);
            return record == null ? [] : [record];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Gateway assistant could not read {Module} status ({ErrorType}).", topic, ex.GetType().Name);
            return [];
        }
    }

    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);

    private static string Clip(string? value, int limit)
    {
        if (value == null) return "";
        if (value.Length <= limit) return value;
        int end = char.IsHighSurrogate(value[limit - 2]) ? limit - 2 : limit - 1;
        return value[..end] + "…";
    }

}
