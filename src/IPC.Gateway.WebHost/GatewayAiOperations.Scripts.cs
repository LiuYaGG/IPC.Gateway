using System.Security.Claims;
using System.Text.Json;
using IPC.Gateway.Scripting.Abstractions;
using IPC.Gateway.Scripting.Application;
using IPC.Gateway.Scripting.Models;
using IPC.Gateway.Scripting.Runtime;
using IPC.Plc.Communication.Core;
using IPC.Runtime.Configuration;
using Microsoft.CodeAnalysis.CSharp;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiOperations
{
    private const string ScriptPlanFormat = """
        plan contains {type,sourceCode,...}, with actual C# script body in sourceCode, without Markdown fences. Use the native APIs below, including multi-statement code, conditional branches, typed conversions, and supported calculations. The gateway compiles it before generating a review card.
        DatabaseWrite: {type:"DatabaseWrite",sourceCode}. Look up the configured write target with list_gateway_script_database and check allowed columns, update keys and allowed operations. Pass its exact configured name as a quoted string to Database.InsertAsync or Database.UpdateAsync, and an anonymous object or dictionary for values/keys. Do not put resource IDs, raw SQL, credentials or connection strings into the script. Example: `return await Database.InsertAsync("生产采样记录", new { Value = Trigger.CurrentValue.Value, CollectedAt = UtcNow });` for a point-triggered script where CurrentValue is available. Write the time as a C# expression such as `Now`, `UtcNow`, `Trigger.TriggeredUtc` or `Tags.Read("known/path//tag").Timestamp`, never as quoted text. Distinguish event values from cached reads. Values can come from calculations, conditions, multiple points, or the trigger context.
        TagLinkage: {type:"TagLinkage",sourceCode,allowedWriteTagPaths,maxWritesPerExecution?}. Declare every permitted write target in allowedWriteTagPaths, resolved through the gateway point inventory. Use `await Writes.SetAsync(path, value)` (also Writes.WriteAsync or Tags.WriteAsync). This script type may not use Database.
        DatabaseWrite and TagLinkage expose Tags.Read(path), Tags.Snapshot(params paths), Tags.ReadDouble, ReadInt32, ReadBoolean, ReadString, Trigger, Log, Now, UtcNow and CancellationToken. Tag snapshots expose Value, ValueText, Timestamp, Quality, ErrorMessage, DataType and Name, plus AsDouble, AsInt32, AsBoolean, AsString. Trigger exposes CurrentValue, PreviousValue, TriggeredUtc, Type, CorrelationId, LinkageDepth, IsRisingEdge() and IsFallingEdge(). Now is gateway-local time and UtcNow is UTC. Log has Information, Warning and Error.
        ValueTransform: {type:"ValueTransform",sourceCode,inputDataType,outputDataType,scope?,transformTimeoutMilliseconds?}. Scopes: RuleEngine, TagCleaning, Both. Supported types: Bool, Byte, UInt8, Int8, Int16, UInt16, Int32, UInt32, Int64, UInt64, Float, Double, Decimal, String, DateTime, Object, BoolArray, ByteArray, UInt8Array, Int8Array, Int16Array, UInt16Array, Int32Array, UInt32Array, Int64Array, UInt64Array, FloatArray, DoubleArray. Use Input (Value, ValueText, Timestamp, Quality, DataType, point names, Parameters, AsDouble, AsInt32, AsInt64, AsBoolean, AsString), Log, Now, UtcNow, CancellationToken, and return Success(value) or Failure(message). For a DateTime result use UtcNow.UtcDateTime or Now.LocalDateTime. Value transforms run when called and cannot access Tags, Writes, Database, Trigger or async work.
        Use exact, unique point name paths in the source, trigger and write allowlist: "channel/device/group/tag" or "channel/device//tag" for a direct tag. Full dotted inventory names can also be resolved by the generator. Use names in your explanation to the operator. If a name is ambiguous, ask for clarification. Preserve existing source on a metadata-only edit. Follow the script compiler's restrictions on file, process, network and reflection APIs.
        """ + "\n" + GatewayAiScriptTrigger.Instructions;
    private const string ScriptFields = "name description enabled triggerType intervalSeconds triggerTagPath tagChangeMode debounceMilliseconds timeoutSeconds nodeCategory";
    private const string ConnectionFields = "name provider enabled connectionTimeoutSeconds";
    private const string ConnectionPlanFormat = """
        connection is {host?,port?,database?,filePath?,userId?,authentication?,instance?,serviceName?,tlsMode?,trustServerCertificate?}.
        For network databases, use a bare host, a numeric port if known, and the database name. For Oracle, use serviceName. For SQL Server, use instance instead of port for a named instance. For SQLite, use filePath.
        authentication is "password", "integrated" (SQL Server), or "none". The gateway defaults to password for network databases and none for SQLite. Omit userId when unknown so the confirmation form can collect it.
        Include TLS options only if requested. tlsMode is "default", "required", "verify-ca", or "verify-full". SQL Server uses encryption and certificate validation by default. The user can explicitly choose Trust Server Certificate for the generated connection in the confirmation card.
        If required non-secret fields are missing, ask for those fields before proposing the operation. For password authentication, the gateway privately captures a labeled database password from the user's message before sending the message to the model. Never ask the user to repeat an already supplied password or include any password, redaction marker or raw connection string in tool arguments.
        """;
    private const string TargetFields = "name connectionId schema table enabled allowInsert allowUpdate allowedColumns keyColumns maxAffectedRows";

    private static readonly ManagedAction[] ScriptActions =
    [
        ScriptAction("script-create", "新建脚本", "Create script", "{changes:{name,...},plan}. New scripts are saved disabled. " + ScriptFields + ". " + ScriptPlanFormat,
            GatewayAuthEndpoints.CanEditScripts),
        ScriptAction("script-update", "编辑脚本", "Edit script", "{id,changes?,plan?}. Include changed fields only. A replacement plan for a database-write or point-linkage script disables it for review. " + ScriptFields + ". " + ScriptPlanFormat,
            GatewayAuthEndpoints.CanEditScripts),
        ScriptAction("script-delete", "删除脚本", "Delete script", "{id}", GatewayAuthEndpoints.CanEditScripts),
        ScriptAction("script-publish", "发布值处理脚本", "Publish value transform script", "{id}", GatewayAuthEndpoints.CanEditScripts),
        ScriptAction("script-validate", "编译检查脚本", "Validate script", "{id}", GatewayAuthEndpoints.CanExecuteScripts),
        ScriptAction("script-test", "测试值处理脚本", "Test value transform script", "{id,valueText}. Use a string for the test value.", GatewayAuthEndpoints.CanExecuteScripts),
        ScriptAction("script-execute", "执行脚本", "Run a script once", "{id}. Use script-test for value transforms.", GatewayAuthEndpoints.CanExecuteScripts),
        ScriptAction("script-connection-create", "新建数据库连接", "Create database connection",
            "{changes:{name,provider,enabled?,connectionTimeoutSeconds?},connection}. Providers: SqlServer, PostgreSql, MySql, Sqlite, Oracle, Dameng, KingbaseEs, ClickHouse. " + ConnectionPlanFormat,
            GatewayAuthEndpoints.CanManageScriptDatabases),
        ScriptAction("script-connection-update", "修改数据库连接信息", "Edit database connection",
            "{id,changes?,connection?}. Use list_gateway_script_database to resolve the connection ID and provider. Include connection to generate a replacement string for a new address or authentication. For metadata-only edits, omit connection. Metadata fields: " + ConnectionFields + ". " + ConnectionPlanFormat,
            GatewayAuthEndpoints.CanManageScriptDatabases),
        ScriptAction("script-connection-test", "测试数据库连接", "Test database connection", "{id}", GatewayAuthEndpoints.CanManageScriptDatabases),
        ScriptAction("script-connection-delete", "删除数据库连接", "Delete database connection", "{id}", GatewayAuthEndpoints.CanManageScriptDatabases),
        ScriptAction("script-target-create", "新建数据库写入目标", "Create database write target",
            "{changes:{name,connectionId,table,allowedColumns,...}}. Resolve the exact connection ID via list_gateway_script_database. allowedColumns is a nonempty array of column names. Defaults to INSERT only. For allowUpdate:true, provide a nonempty keyColumns array drawn from allowedColumns. Optional fields: schema, enabled, allowInsert, allowUpdate, keyColumns, maxAffectedRows. This operation saves configuration without writing rows.", GatewayAuthEndpoints.CanManageScriptDatabases),
        ScriptAction("script-target-update", "修改数据库写入目标", "Edit database write target",
            "{id,changes}. Resolve the exact target ID via list_gateway_script_database. Keep existing fields by omitting them. Whenever enabling UPDATE, pass nonempty keyColumns contained in allowedColumns. Fields: " + TargetFields, GatewayAuthEndpoints.CanManageScriptDatabases),
        ScriptAction("script-target-delete", "删除数据库写入目标", "Delete database write target", "{id}", GatewayAuthEndpoints.CanManageScriptDatabases)
    ];

    private static ManagedAction ScriptAction(string kind, string zh, string en, string input, Func<ClaimsPrincipal, bool> check) =>
        new(kind, "scripts", zh, en, input, user => GatewayAuthEndpoints.CanViewScripts(user) && check(user));

    private sealed record ScriptInput(string? Id, System.Text.Json.Nodes.JsonObject? Changes, ScriptPlan? Plan, string? ValueText);
    private sealed record ScriptPlan(string? Type, string? Expression, string? InputDataType, string? OutputDataType,
        string? Scope, string? TargetName, string? TargetId, string? Operation, Dictionary<string, ScriptValue>? Values,
        Dictionary<string, ScriptValue>? Keys, LinkageWrite[]? Writes, string? SourceCode,
        string[]? AllowedWriteTagPaths, int? MaxWritesPerExecution, int? TransformTimeoutMilliseconds);
    private sealed record LinkageWrite(string? TargetPath, ScriptValue? Value);
    private sealed record ScriptValue(string? PointPath, JsonElement Literal);

    private async Task<ManagementPreview> ScriptChangeAsync(ProjectConfig project, string revision, string kind,
        JsonElement input, bool english, CancellationToken token, string? databasePassword, string? existingConnectionPreview,
        IReadOnlyList<string>? userRequests)
    {
        var manager = services.GetRequiredService<GatewayScriptManager>();
        var runtime = services.GetRequiredService<IScriptRuntimeService>();
        var state = await manager.GetOverviewAsync(token);
        if (kind.StartsWith("script-connection-", StringComparison.Ordinal) || kind.StartsWith("script-target-", StringComparison.Ordinal))
            return ScriptDatabaseChange(kind, input, state, manager, english, databasePassword, existingConnectionPreview);

        var args = ReadManagement<ScriptInput>(input);
        var current = args.Id == null ? null : Existing(state.Scripts, script => script.Id, args.Id);
        if (kind is "script-create" or "script-update")
        {
            if ((kind == "script-create") != (current == null) || args.ValueText != null ||
                (current == null && (args.Plan == null || args.Changes?.ContainsKey("name") != true)) ||
                (args.Plan == null && args.Changes == null)) throw ManagementInvalid();
            var before = current ?? new GatewayScriptDefinition { Enabled = false };
            var after = args.Changes == null ? before.Clone() : Patch(before, args.Changes, ScriptFields);
            Required(after.Name, 256);
            List<ScriptDatabaseWriteTarget> writeTargets = [];
            if (args.Plan != null) ConfigureScriptPlan(project, state, after, args.Plan, english, writeTargets);
            GatewayAiScriptTrigger.Normalize(after, args.Changes, current == null, args.Plan?.SourceCode != null, english, userRequests);
            string? triggerPointName = null;
            if (after.TriggerType == ScriptTriggerType.TagChanged)
            {
                if (current == null || args.Plan != null || args.Changes?.ContainsKey("triggerTagPath") == true)
                {
                    var point = ScriptPoint(project, after.TriggerTagPath, english);
                    after.TriggerTagPath = point.Path;
                    triggerPointName = point.SourcePath;
                }
                else
                    triggerPointName = ScriptPointNameLookup(project)(after.TriggerTagPath);
            }
            if (current == null || args.Plan != null && after.ScriptType != GatewayScriptType.ValueTransform) after.Enabled = false;
            var validation = await runtime.ValidateAsync(after.SourceCode, after.ScriptType, token);
            if (!validation.Success) throw new InvalidOperationException(string.Join(" · ", validation.Errors.Take(4)));
            var details = args.Changes == null ? [] : Changes(before, after, args.Changes, current == null)
                .Where(detail => detail.Label is not ("triggerType" or "triggerTagPath" or "tagChangeMode" or "intervalSeconds" or "debounceMilliseconds" or "timeoutSeconds" or "enabled"))
                .ToArray();
            string kindLabel = (after.ScriptType, english) switch
            {
                (GatewayScriptType.DatabaseWrite, false) => "数据库写入",
                (GatewayScriptType.TagLinkage, false) => "点位联动",
                (GatewayScriptType.ValueTransform, false) => "值处理",
                _ => after.ScriptType.ToString()
            };
            details = [.. details, new(english ? "Script type" : "脚本类型", After: kindLabel),
                .. GatewayAiScriptTrigger.Describe(after, triggerPointName, english)];
            if (after.ScriptType != GatewayScriptType.ValueTransform && args.Changes?.ContainsKey("timeoutSeconds") == true)
                details = [.. details, new(english ? "Execution timeout (seconds)" : "执行超时（秒）", After: after.TimeoutSeconds.ToString())];
            if (args.Plan != null)
            {
                if (after.ScriptType == GatewayScriptType.TagLinkage)
                    details = [.. details,
                        new(english ? "Allowed write points" : "允许写入的点位", After: string.Join("\n", after.AllowedWriteTagPaths.Select(path => ScriptPoint(project, path, english).SourcePath))),
                        new(english ? "Maximum writes per run" : "单次最大写入数", After: after.MaxWritesPerExecution.ToString())];
                if (after.ScriptType == GatewayScriptType.ValueTransform)
                    details = [.. details,
                        new(english ? "Input and output types" : "输入和输出类型", After: $"{after.InputDataType} → {after.OutputDataType}"),
                        new(english ? "Value transform scope" : "值处理使用范围", After: after.ValueTransformScope.ToString()),
                        new(english ? "Value transform timeout (ms)" : "值处理超时（毫秒）", After: after.TransformTimeoutMilliseconds.ToString())];
                details = [..details, new(english ? "Generated source" : "生成脚本", null, after.SourceCode)];
            }
            if (before.Enabled != after.Enabled || current == null || args.Changes?.ContainsKey("enabled") == true)
                details = [..details, new(english ? "Enabled" : "启用", current == null ? null : before.Enabled.ToString(), after.Enabled.ToString())];
            return new(current?.Name ?? after.Name, details, revision, async (context, ct) =>
            {
                if (after.Enabled && after.ScriptType == GatewayScriptType.TagLinkage && !GatewayAuthEndpoints.CanWriteTag(context.User))
                    throw Forbidden();
                var saved = await manager.SaveScriptAsync(after, ct, current?.UpdatedUtc, writeTargets);
                return Results.Ok(new { saved.Name, saved.Version, saved.Enabled });
            });
        }

        if (current == null || args.Changes != null || args.Plan != null || kind != "script-test" && args.ValueText != null)
            throw ManagementInvalid();
        if ((kind is "script-publish" or "script-test") && current.ScriptType != GatewayScriptType.ValueTransform ||
            kind == "script-execute" && current.ScriptType == GatewayScriptType.ValueTransform ||
            kind == "script-test" && args.ValueText is not { Length: <= 4096 })
            throw ManagementInvalid();
        AiOperationDetail[] operationDetails =
        [
            new(english ? "Type" : "类型", After: current.ScriptType.ToString()),
            new(english ? "Version" : "版本", After: current.Version.ToString())
        ];
        if (args.ValueText != null)
            operationDetails = [..operationDetails, new(english ? "Input" : "测试输入", After: args.ValueText)];
        return new(current.Name, operationDetails, revision, async (context, ct) =>
        {
            if (kind == "script-execute" && current.ScriptType == GatewayScriptType.TagLinkage &&
                !GatewayAuthEndpoints.CanWriteTag(context.User)) throw Forbidden();
            await EnsureSameScript(manager, current, ct);
            switch (kind)
            {
                case "script-delete":
                    GatewayScriptEndpoints.EnsureValueScriptNotReferenced(Gateway.CurrentProject, current.Id);
                    await manager.DeleteScriptAsync(current.Id, ct, current.UpdatedUtc);
                    return Results.Ok(new { current.Name });
                case "script-publish":
                    var published = await manager.PublishValueScriptAsync(current.Id, ct, current.UpdatedUtc);
                    return Results.Ok(new { published.Name, published.PublishedVersion });
                case "script-validate":
                    var validation = await runtime.ValidateAsync(current.SourceCode, current.ScriptType, ct);
                    return Results.Json(validation, statusCode: validation.Success ? 200 : 422);
                case "script-test":
                    var tested = manager.TestValueScript(new()
                    {
                        SourceCode = current.SourceCode, InputDataType = current.InputDataType, OutputDataType = current.OutputDataType,
                        ValueText = args.ValueText!, TimeoutMilliseconds = current.TransformTimeoutMilliseconds
                    });
                    return Results.Json(tested, statusCode: tested.Success ? 200 : 422);
                case "script-execute":
                    var execution = await services.GetRequiredService<GatewayScriptRuntimeService>()
                        .ExecuteManualAsync(current.Id, current.UpdatedUtc, ct);
                    return Results.Json(new { current.Name, execution.State, execution.ReturnValue, execution.ErrorMessage,
                        execution.StartedUtc, execution.FinishedUtc, execution.DurationMilliseconds, execution.Logs },
                        statusCode: execution.State == ScriptExecutionState.Succeeded ? 200 :
                        execution.State == ScriptExecutionState.TimedOut ? 504 : 422);
                default: throw ManagementInvalid();
            }
        });
    }

    private static async Task EnsureSameScript(GatewayScriptManager manager, GatewayScriptDefinition current, CancellationToken token)
    {
        var fresh = (await manager.GetOverviewAsync(token)).Scripts.SingleOrDefault(script => ExactId(script.Id, current.Id));
        if (fresh == null || fresh.Version != current.Version || fresh.UpdatedUtc != current.UpdatedUtc) throw Stale();
    }

    private static void ConfigureScriptPlan(ProjectConfig project, ScriptCenterOverview overview, GatewayScriptDefinition script, ScriptPlan plan, bool english,
        List<ScriptDatabaseWriteTarget> writeTargets)
    {
        if (!Enum.TryParse<GatewayScriptType>(plan.Type, false, out var type) || !Enum.IsDefined(type) ||
            (script.Id.Length > 0 && type != script.ScriptType)) throw ManagementInvalid();
        if (plan.SourceCode != null)
        {
            ConfigureNativeScriptPlan(project, overview, script, type, plan, english, writeTargets);
            return;
        }
        if (plan.AllowedWriteTagPaths != null || plan.MaxWritesPerExecution != null || plan.TransformTimeoutMilliseconds != null)
            throw ManagementInvalid();
        script.ScriptType = type;
        switch (type)
        {
            case GatewayScriptType.ValueTransform:
                if (plan.TargetId != null || plan.TargetName != null || plan.Operation != null || plan.Values != null || plan.Keys != null || plan.Writes != null ||
                    !Enum.TryParse<ValueTransformScriptScope>(plan.Scope ?? "Both", false, out var scope) || !Enum.IsDefined(scope))
                    throw ManagementInvalid();
                script.SourceCode = $"return Success({GatewayAiDraftService.NormalizeValueExpression(plan.Expression)});";
                script.ValueTransformScope = scope;
                script.InputDataType = Required(plan.InputDataType, 24);
                script.OutputDataType = Required(plan.OutputDataType, 24);
                break;
            case GatewayScriptType.DatabaseWrite:
                if (plan.Expression != null || plan.Writes != null || plan.TargetName != null && plan.TargetId != null)
                    throw ManagementInvalid();
                var target = ResolveNamedWriteTarget(overview.Targets, plan.TargetName ?? plan.TargetId, english);
                string values = Map(plan.Values, target.AllowedColumns);
                string targetName = Quote(target.Name);
                script.SourceCode = plan.Operation switch
                {
                    "Insert" when target.AllowInsert && plan.Keys == null => $"return await Database.InsertAsync({targetName}, {values});",
                    "Update" when target.AllowUpdate && plan.Keys?.Count == target.KeyColumns.Count
                        => $"return await Database.UpdateAsync({targetName}, {values}, {Map(plan.Keys, target.KeyColumns)});",
                    _ => throw ManagementInvalid()
                };
                writeTargets.Add(target);
                break;
            case GatewayScriptType.TagLinkage:
                if (plan.Expression != null || plan.TargetId != null || plan.TargetName != null || plan.Values != null || plan.Keys != null ||
                    plan.Writes is not { Length: >= 1 and <= 20 }) throw ManagementInvalid();
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var code = new List<string>();
                foreach (var write in plan.Writes)
                {
                    var targetPoint = ScriptPoint(project, write.TargetPath, english);
                    if (targetPoint.Tag.IsVirtual || targetPoint.Tag.AccessMode == TagAccessMode.ReadOnly || !paths.Add(targetPoint.Path))
                        throw ManagementInvalid();
                    code.Add($"await Writes.SetAsync({Quote(targetPoint.SourcePath)}, {Value(write.Value)});");
                }
                script.AllowedWriteTagPaths = paths.ToList();
                script.MaxWritesPerExecution = paths.Count;
                script.SourceCode = string.Join("\n", code) + "\nreturn null;";
                break;
        }

        string Map(Dictionary<string, ScriptValue>? map, IReadOnlyCollection<string> allowed)
        {
            if (map == null || map.Count is 0 or > 32 || map.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != map.Count ||
                map.Keys.Any(key => !allowed.Contains(key, StringComparer.OrdinalIgnoreCase))) throw ManagementInvalid();
            return "new Dictionary<string, object> { " + string.Join(", ",
                map.Select(pair => $"[{Quote(pair.Key)}] = {Value(pair.Value)}")) + " }";
        }

        string Value(ScriptValue? operand)
        {
            if (operand == null) throw ManagementInvalid();
            if (operand.PointPath != null)
            {
                if (operand.Literal.ValueKind != JsonValueKind.Undefined) throw ManagementInvalid();
                var point = ScriptPoint(project, operand.PointPath, english);
                if (point.Tag.AccessMode == TagAccessMode.WriteOnly) throw ManagementInvalid();
                return $"Tags.Read({Quote(point.SourcePath)}).Value";
            }
            return operand.Literal.ValueKind switch
            {
                JsonValueKind.String when operand.Literal.GetString()!.Length <= 1000 => Quote(operand.Literal.GetString()!),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Null => "null",
                JsonValueKind.Number when operand.Literal.TryGetInt64(out long integer) => integer.ToString(System.Globalization.CultureInfo.InvariantCulture) + "L",
                JsonValueKind.Number when operand.Literal.TryGetDecimal(out decimal number) => number.ToString(System.Globalization.CultureInfo.InvariantCulture) + "M",
                _ => throw ManagementInvalid()
            };
        }
    }

    private static string Quote(string value) => SymbolDisplay.FormatLiteral(value, true);
}
