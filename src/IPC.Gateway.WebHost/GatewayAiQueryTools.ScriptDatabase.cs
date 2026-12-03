using System.Security.Claims;
using IPC.Gateway.Ai;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiReadTools
{
    private const string ScriptDatabaseQueryTool = "list_gateway_script_database";

    private static AiToolDefinition ScriptDatabaseReadDefinition() => ReadTool(ScriptDatabaseQueryTool,
        "Find database connections or write targets in Script Center. Use the exact configured name to read one entry and its target columns. Use the returned write target name in generated scripts, and use IDs for operation fields that require them. Connection strings are excluded.",
        new
        {
            kind = new { type = "string", @enum = new[] { "connections", "targets" } },
            search = QueryString("Case-insensitive name, provider, or table substring."),
            name = QueryString("Exact configured name. Supply it alone to inspect one entry."),
            id = QueryString("Exact ID. Supply it alone to inspect one entry."),
            connectionId = QueryString("Optional exact connection ID to filter write targets."),
            page = new { type = "integer", minimum = 1, maximum = 500 },
            limit = new { type = "integer", minimum = 1, maximum = 32 }
        }, "kind");

    private async Task<AiModelQueryResult> ReadScriptDatabaseAsync(ClaimsPrincipal user, ModelScriptDatabaseOptions options, CancellationToken ct)
    {
        ValidateQueryText(options.Id, 256, "id");
        ValidateQueryText(options.Name, 256, "name");
        ValidateQueryText(options.ConnectionId, 256, "connectionId");
        ValidateQueryText(options.Search, 256, "search");
        int page = options.Page ?? 1;
        int limit = options.Limit ?? 12;
        bool exact = options.Id != null || options.Name != null;
        if (options.Kind is not ("connections" or "targets") || page is < 1 or > 500 || limit is < 1 or > 32 ||
            options.Kind == "connections" && options.ConnectionId != null ||
            exact && (options.Id != null && options.Name != null || options.Search != null || options.ConnectionId != null || page != 1))
            throw new ModelQueryArgumentException("Select connections or targets. Use either an exact reference or the list filters.");

        var overview = await scripts.GetOverviewAsync(ct);
        int offset = (page - 1) * limit;
        bool canManage = GatewayAuthEndpoints.CanManageScriptDatabases(user);
        if (options.Kind == "connections")
        {
            var items = overview.Connections.Where(item => MatchesReference(item.Id, item.Name) && MatchesText(item.Name, item.Provider.ToString()))
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray();
            return Build(items.Length, items.Skip(offset).Take(limit).Select(item => new
            {
                item.Id, item.Name, Provider = item.Provider.ToString(), item.Enabled, item.ConnectionTimeoutSeconds,
                Configured = !string.IsNullOrWhiteSpace(item.ConnectionString), item.UpdatedUtc
            }));
        }

        var connectionNames = overview.Connections.ToLookup(item => item.Id, StringComparer.OrdinalIgnoreCase);
        var targets = overview.Targets.Where(item => MatchesReference(item.Id, item.Name) && MatchesText(item.Name, item.Table) &&
                (options.ConnectionId == null || Same(item.ConnectionId, options.ConnectionId)))
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        return Build(targets.Length, targets.Skip(offset).Take(limit).Select(item => new
        {
            item.Id, item.Name, item.ConnectionId, ConnectionName = connectionNames[item.ConnectionId].FirstOrDefault()?.Name,
            item.Schema, item.Table, item.Enabled, item.AllowInsert, item.AllowUpdate,
            item.MaxAffectedRows, item.UpdatedUtc, AllowedColumnCount = item.AllowedColumns.Count, KeyColumnCount = item.KeyColumns.Count,
            AllowedColumns = exact ? item.AllowedColumns : null,
            KeyColumns = exact ? item.KeyColumns : null
        }));

        bool MatchesReference(string id, string name) => (options.Id == null || Same(options.Id, id)) &&
            (options.Name == null || Same(options.Name, name));
        bool MatchesText(string name, string detail) => options.Search == null ||
            name.Contains(options.Search, StringComparison.OrdinalIgnoreCase) || detail.Contains(options.Search, StringComparison.OrdinalIgnoreCase);
        AiModelQueryResult Build(int total, object items) => QueryResult("script-database", new
        {
            Status = "ok", CanManage = canManage, options.Kind, Page = page, Limit = limit, TotalCount = total,
            NextPage = page < 500 ? NextQueryPage(page, limit, total) : null, Items = items
        });
    }

    private sealed record ModelScriptDatabaseOptions(string? Kind, string? Search, string? Name, string? Id, string? ConnectionId, int? Page, int? Limit);
}
