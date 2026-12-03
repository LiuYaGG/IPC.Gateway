using IPC.Gateway.Core.Gateway;
using Microsoft.AspNetCore.Mvc;

namespace IPC.Gateway.WebHost;

internal static partial class GatewayAiEndpoints
{
    private sealed record McpInstall(string Id);
    private const long McpBundleLimit = GatewayAiMcpPackages.MaxBundleBytes + 1024 * 1024;

    private static void MapMcpEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/mcp", (HttpContext ctx, GatewayAiMcpPackages packages, GatewayAiMcpServers servers) =>
            Execute(ctx, GatewayAiAccess.Manage, () => new { catalog = packages.Catalog(), servers = servers.List() }));
        group.MapPost("/mcp/install", (HttpContext ctx, McpInstall command, GatewayAiMcpPackages packages, IGatewayAuditLogStore audit) =>
            ChangeMcpAsync(ctx, audit, "安装 MCP 工具", async () =>
            {
                await packages.InstallAsync(command.Id, ctx.RequestAborted);
                return packages.Catalog();
            })).WithMetadata(new RequestSizeLimitAttribute(4096));
        group.MapPost("/mcp/import", (HttpContext ctx, GatewayAiMcpPackages packages, IGatewayAuditLogStore audit) =>
            ChangeMcpAsync(ctx, audit, "导入 MCP 工具", async () =>
            {
                if (!ctx.Request.HasFormContentType) throw InvalidMcpBundle();
                var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
                var file = form.Files.GetFile("file");
                if (file == null || form.Files.Count != 1 || file.Length is <= 0 or > GatewayAiMcpPackages.MaxBundleBytes)
                    throw InvalidMcpBundle();
                await using var stream = file.OpenReadStream();
                await packages.InstallOfflineAsync(stream, form["sha256"].ToString(), ctx.RequestAborted);
                return packages.Catalog();
            })).WithMetadata(new RequestSizeLimitAttribute(McpBundleLimit),
                new RequestFormLimitsAttribute { MultipartBodyLengthLimit = McpBundleLimit, ValueLengthLimit = 128 });
        group.MapPut("/mcp/managed/{id}/enabled", (HttpContext ctx, string id, PluginToggle command,
            GatewayAiMcpPackages packages, IGatewayAuditLogStore audit) =>
            ChangeMcpAsync(ctx, audit, "设置 MCP 插件状态", () => Task.FromResult(packages.SetEnabled(id,
                command.Enabled ?? throw GatewayAiConfig.Invalid("请选择插件启用状态。")))))
            .WithMetadata(new RequestSizeLimitAttribute(1024));
        group.MapPut("/mcp/servers/{id}", (HttpContext ctx, string id, AiMcpServerCommand command,
            GatewayAiMcpServers servers, IGatewayAuditLogStore audit) =>
            ChangeMcpAsync(ctx, audit, "保存 MCP 服务", () => Task.FromResult(servers.Save(id, command))))
            .WithMetadata(new RequestSizeLimitAttribute(64 * 1024));
        group.MapPost("/mcp/servers/{id}/test", (HttpContext ctx, string id, GatewayAiConfig configuration,
            GatewayAiMcpServers servers, IGatewayAuditLogStore audit) =>
            ChangeMcpAsync(ctx, audit, "检测 MCP 服务",
                () => servers.DiscoverAsync(id, ctx.User, configuration.Read().Policy, ctx.RequestAborted)));
        group.MapDelete("/mcp/servers/{id}", (HttpContext ctx, string id, GatewayAiMcpServers servers, IGatewayAuditLogStore audit) =>
            ChangeMcpAsync(ctx, audit, "删除 MCP 服务", () => Task.FromResult(servers.Delete(id))));
    }

    private static Task<IResult> ChangeMcpAsync<T>(HttpContext ctx, IGatewayAuditLogStore audit, string target, Func<Task<T>> action) =>
        ExecuteAsync(ctx, GatewayAiAccess.Manage, async () =>
        {
            if (!GatewayAuthEndpoints.IsAdmin(ctx.User) || !GatewaySensitiveOperationService.IsCookie(ctx.User)) throw Forbidden();
            var result = await action();
            var record = GatewayConfigurationEndpoints.CreateConfigurationAuditEvent(ctx, "Success", "");
            record.Target = target;
            await GatewayAuditLog.WriteConfigurationChangeAsync(record, audit);
            return Ok(result);
        });

    private static GatewayAiException InvalidMcpBundle() =>
        new("AI_MCP_BUNDLE", "请选择一个不超过 96 MiB 的 MCP 离线安装包。", 422);
}
