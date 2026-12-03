using System.Globalization;
using System.Text;
using System.Text.Json;

namespace IPC.Gateway.WebHost;

internal sealed record AiMcpMirroredHeader(string Name, string[] Path, string Type)
{
    private const string Annotation = "x-mcp-header";
    private const string HeaderTokenPunctuation = "!#$%&'*+-.^_`|~";
    private const long MaxSafeInteger = 9007199254740991;

    internal static bool TryRead(JsonElement schema, out AiMcpMirroredHeader[] headers)
    {
        var found = new List<AiMcpMirroredHeader>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool accepted = Visit(schema, []);
        headers = accepted ? found.ToArray() : [];
        return accepted;

        bool Visit(JsonElement value, string[] path)
        {
            if (value.ValueKind != JsonValueKind.Object) return true;
            if (value.TryGetProperty(Annotation, out var annotation))
            {
                if (path.Length == 0 || annotation.ValueKind != JsonValueKind.String ||
                    annotation.GetString() is not { Length: > 0 and <= 64 } name ||
                    !name.All(c => char.IsAsciiLetterOrDigit(c) || HeaderTokenPunctuation.Contains(c)) ||
                    !value.TryGetProperty("type", out var declared) || declared.ValueKind != JsonValueKind.String ||
                    declared.GetString() is not ("string" or "integer" or "boolean") || !names.Add(name) || found.Count >= 24)
                    return false;
                found.Add(new(name, path, declared.GetString()!));
            }
            foreach (var item in value.EnumerateObject())
            {
                if (item.Name == "properties" && item.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in item.Value.EnumerateObject())
                        if (!Visit(property.Value, [.. path, property.Name])) return false;
                }
                else if (item.Name != Annotation && ContainsHeaderAnnotation(item.Value))
                    return false;
            }
            return true;
        }
    }

    private static bool ContainsHeaderAnnotation(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Any(item => item.Name == Annotation || ContainsHeaderAnnotation(item.Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(ContainsHeaderAnnotation),
        _ => false
    };

    internal static IReadOnlyDictionary<string, string>? Values(AiMcpMirroredHeader[] headers, JsonElement arguments)
    {
        if (headers.Length == 0) return null;
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int size = 0;
        foreach (var header in headers)
        {
            var value = arguments;
            foreach (string name in header.Path)
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out value))
                {
                    value = default;
                    break;
                }
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            var text = header.Type switch
            {
                "string" when value.ValueKind == JsonValueKind.String => value.GetString()!,
                "integer" when value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal number) &&
                    number is >= -MaxSafeInteger and <= MaxSafeInteger && decimal.Truncate(number) == number =>
                    ((long)number).ToString(CultureInfo.InvariantCulture),
                "boolean" when value.ValueKind is JsonValueKind.True or JsonValueKind.False => value.GetBoolean() ? "true" : "false",
                _ => throw GatewayAiMcpClient.Invalid("MCP 工具的 HTTP 参数与声明的数据类型不一致。")
            };
            if (text.Length > 8192) throw GatewayAiMcpClient.MessageTooLarge();
            string encoded = Encode(text);
            size += header.Name.Length + encoded.Length;
            if (size > 16384) throw GatewayAiMcpClient.MessageTooLarge();
            result.Add(header.Name, encoded);
        }
        return result;
    }

    internal static string Encode(string value)
    {
        bool plain = value.Length == value.Trim().Length && value.All(c => c == '\t' || c is >= ' ' and <= '~') &&
            !(value.StartsWith("=?base64?", StringComparison.Ordinal) && value.EndsWith("?=", StringComparison.Ordinal));
        return plain ? value : "=?base64?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) + "?=";
    }
}
