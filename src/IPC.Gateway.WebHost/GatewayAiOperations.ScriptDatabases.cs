using System.Text.Json;
using System.Text.Json.Nodes;
using IPC.Gateway.Scripting.Application;
using IPC.Gateway.Scripting.Database;
using IPC.Gateway.Scripting.Models;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiOperations
{
    private sealed record ConnectionInput(string? Id, JsonObject? Changes, bool ReplaceConnectionString, AiScriptConnectionPlan? Connection);

    private static ManagementPreview ScriptDatabaseChange(string kind, JsonElement input, ScriptCenterOverview overview,
        GatewayScriptManager manager, bool english, string? databasePassword, string? existingConnectionPreview) =>
        kind.StartsWith("script-connection-", StringComparison.Ordinal)
        ? ScriptConnectionChange(kind, ReadManagement<ConnectionInput>(input), overview, manager, english, databasePassword, existingConnectionPreview)
        : ScriptWriteTargetChange(kind, ReadManagement<EntityInput>(input), overview, manager, english);

    private static ManagementPreview ScriptConnectionChange(string kind, ConnectionInput args, ScriptCenterOverview overview,
        GatewayScriptManager manager, bool english, string? databasePassword, string? existingConnectionPreview)
    {
        bool adding = kind == "script-connection-create";
        if (adding && (args.Id != null || args.Changes == null || !args.Changes.ContainsKey("provider"))) throw ManagementInvalid();
        var before = adding ? new ScriptDatabaseConnectionDefinition() : Existing(overview.Connections, item => item.Id, args.Id);
        if (kind is "script-connection-delete" or "script-connection-test")
        {
            if (args.Changes != null || args.ReplaceConnectionString || args.Connection != null) throw ManagementInvalid();
            bool deleting = kind == "script-connection-delete";
            if (deleting && overview.Targets.Any(target => ExactId(target.ConnectionId, before.Id))) throw ReferencedConnection(english);
            return new(before.Name, [new(english ? "Database provider" : "数据库类型", After: before.Provider.ToString())], null,
                async (context, token) =>
                {
                    if (deleting)
                    {
                        try { await manager.DeleteConnectionAsync(before.Id, token, before.UpdatedUtc); }
                        catch (InvalidOperationException error) when (error is not ScriptConfigurationChangedException &&
                            error.Message == "该数据库连接仍被写入目标引用，不能删除。") { throw ReferencedConnection(english); }
                    }
                    else
                    {
                        var dispatcher = context.RequestServices.GetRequiredService<ScriptDatabaseWriteDispatcher>();
                        try { await dispatcher.TestConnectionAtVersionAsync(before.Id, before.UpdatedUtc, token); }
                        catch (Exception error) when (!token.IsCancellationRequested && before.Provider == ScriptDatabaseProvider.SqlServer &&
                            GatewayScriptEndpoints.IsUntrustedSqlServerCertificate(error))
                        {
                            throw new GatewayAiException("AI_SCRIPT_CONNECTION_CERTIFICATE_UNTRUSTED", english
                                ? GatewayScriptEndpoints.UntrustedSqlServerCertificateMessageEnglish
                                : GatewayScriptEndpoints.UntrustedSqlServerCertificateMessage, 422);
                        }
                        catch (Exception error) when (!token.IsCancellationRequested &&
                            error is not (OperationCanceledException or ScriptConfigurationChangedException))
                        {
                            throw new GatewayAiException("AI_SCRIPT_CONNECTION_FAILED", english ?
                                "Database connection test failed. Check the address and credentials in Script Center." :
                                "数据库连接测试失败。请在脚本中心检查连接地址和凭据。", 422);
                        }
                    }
                    return Results.Ok(new { before.Name });
                });
        }

        if (args.Changes == null && !args.ReplaceConnectionString && args.Connection == null) throw ManagementInvalid();
        var updated = args.Changes == null ? before.Clone() : Patch(before, args.Changes, ConnectionFields);
        updated.Name = Required(updated.Name);
        updated.ConnectionTimeoutSeconds = Math.Clamp(updated.ConnectionTimeoutSeconds, 1, 120);
        if (overview.Connections.Any(item => !ExactId(item.Id, before.Id) && ExactId(item.Name, updated.Name)))
            throw new GatewayAiException("AI_SCRIPT_CONNECTION_DUPLICATE", english ? "The database connection name is already in use." : "数据库连接名称已存在。", 422);
        bool replace = adding || args.ReplaceConnectionString || updated.Provider != before.Provider;
        AiOperationDetail[] details = args.Changes == null ? [] : Changes(before, updated, args.Changes, adding);
        if (args.Connection != null)
        {
            var connection = GatewayAiScriptConnectionString.Prepare(updated.Provider, args.Connection, english);
            connection.BindPassword(databasePassword, existingConnectionPreview);
            details = [.. details, new(english ? "Connection string preview" : "连接字符串预览", After: connection.Preview)];
            return new(updated.Name, details, null, ExecuteWithConnectionString: SaveAsync, ConnectionPlan: connection);
        }
        if (replace)
            throw new GatewayAiException("AI_SCRIPT_CONNECTION_PLAN_REQUIRED", english
                ? "Supply a structured connection plan. Ask the user for any missing database address or file path, then prepare a new preview."
                : "请提供结构化连接参数。若缺少数据库地址或文件路径，先向用户确认，再生成新的操作卡。", 422);
        return new(updated.Name, details, null, (_, token) => SaveAsync(null, token));

        async Task<IResult> SaveAsync(string? connectionString, CancellationToken token)
        {
            var write = updated.Clone();
            write.ConnectionString = connectionString ?? string.Empty;
            try
            {
                var saved = await manager.SaveConnectionAsync(write, token, adding ? null : before.UpdatedUtc);
                return Results.Ok(new { saved.Name, Provider = saved.Provider.ToString(), saved.Enabled });
            }
            catch (InvalidOperationException error) when (error is not ScriptConfigurationChangedException && !token.IsCancellationRequested)
            {
                throw new GatewayAiException("AI_SCRIPT_CONNECTION_SAVE_FAILED", english ?
                    "The database connection could not be saved. Check the connection name and gateway configuration." :
                    "数据库连接保存失败。请检查连接名称和网关配置。", 422);
            }
            finally { write.ConnectionString = string.Empty; }
        }
    }

    private static GatewayAiException ReferencedConnection(bool english) => new("AI_SCRIPT_CONNECTION_REFERENCED", english ?
        "The database connection is still used by a write target." : "该数据库连接仍被写入目标引用，不能删除。", 422);

    private static ManagementPreview ScriptWriteTargetChange(string kind, EntityInput args, ScriptCenterOverview overview,
        GatewayScriptManager manager, bool english)
    {
        if (args.ParentId != null) throw ManagementInvalid();
        bool adding = kind == "script-target-create";
        if (adding && (args.Id != null || args.Changes == null ||
            new[] { "name", "connectionId", "table", "allowedColumns" }.Any(field => !args.Changes.ContainsKey(field))))
            throw ManagementInvalid();
        var before = adding ? new ScriptDatabaseWriteTarget { AllowUpdate = false } : Existing(overview.Targets, item => item.Id, args.Id);
        if (kind == "script-target-delete")
        {
            if (args.Changes != null) throw ManagementInvalid();
            return new(before.Name, [new(english ? "Table" : "数据表", before.Table, "—")], null, async (_, token) =>
            {
                await manager.DeleteTargetAsync(before.Id, token, before.UpdatedUtc);
                return Results.Ok(new { before.Name });
            });
        }

        var target = GatewayScriptManager.NormalizeWriteTarget(Patch(before, args.Changes, TargetFields));
        var connection = Existing(overview.Connections, item => item.Id, target.ConnectionId);
        if (overview.Targets.Any(item => !ExactId(item.Id, before.Id) && ExactId(item.Name, target.Name)))
            throw new GatewayAiException("AI_SCRIPT_TARGET_DUPLICATE", english ? "The write target name is already in use." : "数据库写入目标名称已存在。", 422);
        var beforeConnection = overview.Connections.FirstOrDefault(item => ExactId(item.Id, before.ConnectionId));
        AiOperationDetail[] details =
        [
            ..Changes(before, target, args.Changes!, adding).Where(detail => detail.Label != "connectionId"),
            new(english ? "Database connection" : "数据库连接", Before: beforeConnection?.Name, After: connection.Name)
        ];
        if (adding && !args.Changes!.ContainsKey("allowUpdate"))
            details = [.. details, new(english ? "Allowed operation" : "允许操作", After: "INSERT")];
        return new(target.Name, details, null, async (_, token) =>
        {
            try
            {
                var saved = await manager.SaveTargetAsync(target, token, adding ? null : before.UpdatedUtc, connection.UpdatedUtc);
                return Results.Ok(new { saved.Name, ConnectionName = connection.Name, saved.Schema, saved.Table, saved.AllowInsert, saved.AllowUpdate });
            }
            catch (InvalidOperationException error) when (error is not ScriptConfigurationChangedException && !token.IsCancellationRequested)
            {
                throw new GatewayAiException("AI_SCRIPT_TARGET_SAVE_FAILED", english ?
                    "The write target could not be saved. Check its connection, name and field mappings." :
                    "数据库写入目标保存失败。请检查连接、目标名称和字段配置。", 422);
            }
        });
    }
}
