using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using IPC.Gateway.Core.Application.Gateway.Contracts;
using IPC.Runtime.Configuration;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiOperations
{
    private static readonly JsonSerializerOptions ManagementJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 24,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private sealed record ManagedAction(string Kind, string View, string Chinese, string English, string Input,
        Func<ClaimsPrincipal, bool> Permitted, object? Example = null);

    private static IReadOnlyList<ManagedAction> ManagedActions =>
        [.. DeviceActions, .. RuleActions, .. ScriptActions, .. DiagnosticActions];

    public static string[] ManagementKinds(ClaimsPrincipal user) =>
        ManagedActions.Where(action => action.Permitted(user)).Select(action => action.Kind).ToArray();

    public static object DescribeManagement(string kind)
    {
        var action = ManagedActions.FirstOrDefault(candidate => candidate.Kind == kind) ?? throw ManagementInvalid();
        return new { description = action.English, input = action.Input, example = action.Example };
    }

    public async Task<AiOperation> ProposeManagementAsync(ClaimsPrincipal user, string owner, string session,
        long policyRevision, string kind, JsonElement input, bool english, CancellationToken token,
        string? databasePassword = null, string? existingConnectionPreview = null, IReadOnlyList<string>? userRequests = null)
    {
        var action = ManagedActions.FirstOrDefault(candidate => candidate.Kind == kind) ?? throw ManagementInvalid();
        if (!action.Permitted(user)) throw Forbidden();
        if (input.ValueKind != JsonValueKind.Object || input.GetRawText().Length > 120_000) throw ManagementInvalid();
        try
        {
            ValidateModelInput(input, allowConnectionReplacement: kind == "script-connection-update");
            var project = Gateway.GetProjectWithRevision(out string revision);
            var preview = action.View switch
            {
                "devices" => DeviceChange(project, revision, kind, input, english),
                "flowRules" => RuleChange(project, revision, kind, input, english),
                "scripts" => await ScriptChangeAsync(project, revision, kind, input, english, token, databasePassword, existingConnectionPreview, userRequests),
                _ => DiagnosticChange(project, revision, kind, input, english)
            };
            return AddConfirmedOperation(owner, session, policyRevision, kind, english ? action.English : action.Chinese,
                english ? "Review the target and details before confirming." : "请核对目标和操作详情，再确认执行。",
                preview.Target, action.View, preview.Details, action.Permitted, english, preview.Revision, preview.Execute,
                preview.ExecuteWithConnectionString, preview.ConnectionPlan);
        }
        catch (JsonException) { throw ManagementInvalid(); }
        catch (ArgumentException) { throw ManagementInvalid(); }
        catch (InvalidOperationException error) when (!token.IsCancellationRequested)
        {
            throw new GatewayAiException("AI_OPERATION_VALIDATION", GatewayAiModelData.CleanText(error.Message), 422);
        }
    }

    private sealed record ManagementPreview(string Target, AiOperationDetail[] Details, string? Revision,
        Func<HttpContext, CancellationToken, Task<IResult>>? Execute = null,
        Func<string, CancellationToken, Task<IResult>>? ExecuteWithConnectionString = null,
        PreparedScriptConnection? ConnectionPlan = null);

    private sealed record EntityInput(string? Id, string? ParentId, JsonObject? Changes);

    private static T ReadManagement<T>(JsonElement input) where T : class =>
        input.Deserialize<T>(ManagementJson) ?? throw ManagementInvalid();

    private static string Required(string? input, int limit = 128)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > limit || input.Any(char.IsControl)) throw ManagementInvalid();
        return input.Trim();
    }

    private static bool ExactId(string value, string? expected) =>
        string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);

    private static void RequireEnum<T>(JsonObject supplied, string field) where T : struct, Enum
    {
        if (supplied[field] == null) return;
        string text = supplied[field]!.GetValue<string>();
        if (!Enum.TryParse<T>(text, true, out var value) || !Enum.IsDefined(value) || !ExactId(value.ToString(), text))
            throw new GatewayAiException("AI_OPERATION_INPUT", $"无效的 {field} 值。", 422);
    }

    private static T Existing<T>(IEnumerable<T> entries, Func<T, string> id, string? expected) where T : class
    {
        string exact = Required(expected);
        return entries.SingleOrDefault(item => ExactId(id(item), exact)) ?? throw Stale();
    }

    private static JsonObject ObjectOf<T>(T source) =>
        JsonSerializer.SerializeToNode(source, ManagementJson)!.AsObject();

    private static T Patch<T>(T current, JsonObject? changes, string fields)
    {
        if (changes == null || changes.Count == 0) throw ManagementInvalid();
        var allowed = fields.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (changes.Any(pair => !allowed.Contains(pair.Key, StringComparer.Ordinal))) throw ManagementInvalid();
        var result = ObjectOf(current);
        Merge(result, changes);
        return result.Deserialize<T>(ManagementJson) ?? throw ManagementInvalid();
    }

    private static void Merge(JsonObject into, JsonObject changes)
    {
        foreach (var (key, newValue) in changes)
        {
            if (!into.ContainsKey(key) || newValue == null) throw ManagementInvalid();
            if (newValue is JsonObject newProperties && into[key] is JsonObject oldProperties)
                Merge(oldProperties, newProperties);
            else
                into[key] = newValue.DeepClone();
        }
    }

    private static void ValidateModelInput(JsonElement input, bool allowConnectionReplacement = false)
    {
        if (input.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in input.EnumerateObject())
            {
                bool replacementFlag = allowConnectionReplacement && field.Name == "replaceConnectionString" &&
                    field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False;
                if (!names.Add(field.Name) || SensitiveName(field.Name) && !replacementFlag) throw ManagementInvalid();
                ValidateModelInput(field.Value);
            }
        }
        else if (input.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in input.EnumerateArray()) ValidateModelInput(item);
        }
        else if (input.ValueKind == JsonValueKind.String)
        {
            string text = input.GetString()!;
            if (GatewayAiModelData.CleanText(text) != text) throw ManagementInvalid();
        }
    }

    private static bool SensitiveName(string name)
    {
        string key = name.ToLowerInvariant();
        return key.Contains("password", StringComparison.Ordinal) || key.Contains("secret", StringComparison.Ordinal) ||
            key.Contains("credential", StringComparison.Ordinal) || key.Contains("authorization", StringComparison.Ordinal) ||
            key.Contains("connectionstring", StringComparison.Ordinal) || key.Contains("privatekey", StringComparison.Ordinal) ||
            key.Contains("apikey", StringComparison.Ordinal) || key.Contains("token", StringComparison.Ordinal) ||
            key is "webhookheaders" or "webhookheadersjson" or "driveroptionsjson" or "username" or "emailusername";
    }

    private static AiOperationDetail[] Changes<T>(T before, T after, JsonObject fields, bool adding)
    {
        var oldValues = ObjectOf(before);
        var newValues = ObjectOf(after);
        return fields.Select(field => new AiOperationDetail(field.Key,
            adding ? null : ScalarPreview(oldValues[field.Key], field.Value),
            ScalarPreview(newValues[field.Key], field.Value))).ToArray();
    }

    private static string? ScalarPreview(JsonNode? value, JsonNode? edited = null)
    {
        if (value == null) return null;
        if (edited is JsonObject selected && value is JsonObject values)
            value = new JsonObject(selected.Select(pair => new KeyValuePair<string, JsonNode?>(pair.Key,
                values[pair.Key]?.DeepClone())));
        string text = value is JsonValue scalar && scalar.TryGetValue<string>(out string? s)
            ? GatewayAiModelData.CleanText(s)
            : GatewayAiModelData.ToolJson(JsonSerializer.SerializeToElement(value, ManagementJson));
        return text.Length <= 12_000 ? text : text[..12_000] + "…";
    }

    private ManagementPreview ProjectChange(string revision, string target, AiOperationDetail[] details,
        Func<ProjectConfig, object> apply, bool rulesOnly = false) => new(target, details, revision,
        async (_, token) =>
        {
            var result = await Gateway.MutateDeviceProjectAsync(project =>
            {
                token.ThrowIfCancellationRequested();
                if (!ha.BusinessReady || Gateway.ProjectRevision != revision) throw Stale();
                return apply(project);
            }, rulesOnly);
            return Results.Ok(result);
        });

    private static GatewayAiException ManagementInvalid() => new("AI_OPERATION_INPUT",
        "操作参数无效或包含不支持通过助手处理的字段，请检查操作格式。", 422);
}
