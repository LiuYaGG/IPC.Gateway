using IPC.Gateway.Core.Gateway;
using Microsoft.AspNetCore.Mvc;

namespace IPC.Gateway.WebHost;

internal static partial class GatewayAiEndpoints
{
    private sealed record PluginDownload(string Url, string Sha256);
    private sealed record PluginToggle(bool? Enabled);
    private sealed record PluginProbe(string ProviderId);
    private const int PluginUploadLimit = GatewayAiPluginStore.MaxPackageBytes + 1024 * 1024;

    private static void MapPluginEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/plugins", (HttpContext context, GatewayAiPluginStore store) =>
            Execute(context, GatewayAiAccess.Manage, () => store.List().Select(PublicPlugin).ToArray()));
        group.MapPost("/plugins/download", (HttpContext context, GatewayAiPluginStore store, PluginDownload request, IGatewayAuditLogStore audit) =>
            ChangePluginAsync(context, audit, () => store.DownloadAsync(request.Url, request.Sha256, context.RequestAborted)))
            .WithMetadata(new RequestSizeLimitAttribute(8192));
        group.MapPost("/plugins/upload", (HttpContext context, GatewayAiPluginStore store, IGatewayAuditLogStore audit) =>
            ChangePluginAsync(context, audit, async () =>
            {
                if (!context.Request.HasFormContentType)
                    throw InvalidPluginUpload();
                var form = await context.Request.ReadFormAsync(context.RequestAborted);
                var file = form.Files.GetFile("file");
                if (file == null || form.Files.Count != 1 || file.Length is <= 0 or > GatewayAiPluginStore.MaxPackageBytes)
                    throw InvalidPluginUpload();
                await using var input = file.OpenReadStream();
                return await store.InstallAsync(input, form["sha256"].ToString(), context.RequestAborted);
            }))
            .WithMetadata(new RequestSizeLimitAttribute(PluginUploadLimit),
                new RequestFormLimitsAttribute { MultipartBodyLengthLimit = PluginUploadLimit, ValueLengthLimit = 128 });
        group.MapPut("/plugins/{id}/enabled", (HttpContext context, GatewayAiPluginStore store, string id, PluginToggle request, IGatewayAuditLogStore audit) =>
            ChangePluginAsync(context, audit, () => Task.FromResult(store.SetEnabled(id,
                request.Enabled ?? throw GatewayAiConfig.Invalid("请选择插件启用状态。")))))
            .WithMetadata(new RequestSizeLimitAttribute(1024));
        group.MapPost("/plugins/probe", (HttpContext context, GatewayAiChat chat, PluginProbe request) =>
            ExecuteAsync(context, GatewayAiAccess.Manage, async () => Ok(await chat.ProbePluginModelAsync(request.ProviderId, context.User, context.RequestAborted))))
            .WithMetadata(new RequestSizeLimitAttribute(4096));
    }

    private static Task<IResult> ChangePluginAsync(HttpContext context, IGatewayAuditLogStore audit, Func<Task<AiInstalledPlugin>> change) =>
        ExecuteAsync(context, GatewayAiAccess.Manage, async () =>
        {
            if (!GatewayAuthEndpoints.IsAdmin(context.User) || !GatewaySensitiveOperationService.IsCookie(context.User))
                throw Forbidden();
            var plugin = await change();
            var record = GatewayConfigurationEndpoints.CreateConfigurationAuditEvent(context, "Success", "");
            record.Target = $"智能助手插件/{plugin.Manifest.Id}";
            await GatewayAuditLog.WriteConfigurationChangeAsync(record, audit);
            return Ok(PublicPlugin(plugin));
        });

    private static object PublicPlugin(AiInstalledPlugin plugin)
    {
        var m = plugin.Manifest;
        return new { m.Id, m.Name, m.Version, m.Format, m.Runtime, plugin.Enabled, m.ToolCalling, m.ProviderPresets, m.Protocols };
    }

    private static GatewayAiException InvalidPluginUpload() =>
        new("AI_PLUGIN_UPLOAD", "请选择一个不超过 128 MiB 的 ZIP 插件包。", 422);
}
