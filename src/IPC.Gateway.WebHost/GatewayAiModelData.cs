using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Text.Unicode;

namespace IPC.Gateway.WebHost;

internal static partial class GatewayAiModelData
{
    private const int MaxContextCharacters = 64000;
    private static readonly JavaScriptEncoder Encoder = JavaScriptEncoder.Create(UnicodeRanges.All);
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = Encoder,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string Encode(IReadOnlyList<AiEvidence> items, string scope)
    {
        bool cloud = scope == "cloud";
        var rows = new List<object>();
        int remaining = MaxContextCharacters;
        foreach (var item in items.Take(28))
        {
            if (remaining < 768) break;
            int size = Math.Min(remaining - 640, item.Kind == "module" ? 7200 : 2600);
            string title = Clip(cloud ? CleanText(item.Title) : item.Title, 256);
            string? path = item.Path == null ? null : Clip(cloud ? CleanText(item.Path) : item.Path, 512);
            string text = FormatDetail(item.Text, size, cloud);
            rows.Add(new { id = item.Reference, item.Kind, title, timestamp = item.Timestamp, path, text });
            remaining -= text.Length + title.Length + (path?.Length ?? 0) + 160;
        }
        return JsonSerializer.Serialize(rows, Json);
    }

    public static string CleanText(string value)
    {
        if (value.Contains("-----BEGIN ", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("-----END ", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("PuTTY-User-Key-File-", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("openssh-key-v1", StringComparison.Ordinal)) return "[protected material omitted]";
        value = Authorization().Replace(value, "$1 [redacted]");
        value = CredentialValue().Replace(value, "$1[redacted]");
        value = CredentialInUri().Replace(value, "$1[redacted]@");
        return Jwt().Replace(value, "[redacted]");
    }

    // Tool paging tokens, complete rows and totals must stay intact. Ask for a smaller page on overflow.
    public static string ToolJson(JsonElement value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = Encoder }))
            Write(value, writer);
        return stream.Length <= 48000 ? Encoding.UTF8.GetString(stream.ToArray()) :
            """{"status":"pageTooLarge","error":"Use a smaller page size or a more specific selection."}""";

        static void Write(JsonElement element, Utf8JsonWriter json)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    json.WriteStartObject();
                    foreach (var field in element.EnumerateObject())
                    {
                        if (ProtectedField(field.Name, field.Value)) continue;
                        json.WritePropertyName(CleanText(field.Name));
                        Write(field.Value, json);
                    }
                    json.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    json.WriteStartArray();
                    foreach (var child in element.EnumerateArray()) Write(child, json);
                    json.WriteEndArray();
                    break;
                case JsonValueKind.String:
                    json.WriteStringValue(CleanText(element.GetString()!));
                    break;
                default: element.WriteTo(json); break;
            }
        }
    }

    private static string FormatDetail(string text, int size, bool cloud)
    {
        if (!cloud && text.Length < size) return text;
        try
        {
            using var source = JsonDocument.Parse(text);
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = Encoder }))
                Copy(source.RootElement, writer, size, cloud, 0);
            return Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (JsonException)
        {
            return Clip(cloud ? CleanText(text) : text, size);
        }
    }

    private static void Copy(JsonElement element, Utf8JsonWriter writer, int size, bool cloud, int depth)
    {
        if (depth >= 14) { writer.WriteNullValue(); return; }
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject())
            {
                if (size - BytesWritten(writer) <= 384) break;
                if (property.Name.Length > 96 || cloud && ProtectedField(property.Name, property.Value)) continue;
                writer.WritePropertyName(cloud ? CleanText(property.Name) : property.Name);
                Copy(property.Value, writer, size, cloud, depth + 1);
            }
            writer.WriteEndObject();
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in element.EnumerateArray())
            {
                if (size - BytesWritten(writer) <= 384) break;
                Copy(item, writer, size, cloud, depth + 1);
            }
            writer.WriteEndArray();
        }
        else if (element.ValueKind == JsonValueKind.String)
        {
            string value = element.GetString() ?? "";
            int length = Math.Clamp((size - BytesWritten(writer) - 32) / 6, 8, 900);
            writer.WriteStringValue(Clip(cloud ? CleanText(value) : value, length));
        }
        else if (element.ValueKind == JsonValueKind.Number && element.GetRawText().Length > 128) writer.WriteNullValue();
        else element.WriteTo(writer);
    }

    private static int BytesWritten(Utf8JsonWriter writer) => (int)(writer.BytesCommitted + writer.BytesPending);

    private static bool ProtectedField(string field, JsonElement value)
    {
        string key = string.Concat(field.Where(char.IsAsciiLetterOrDigit)).ToLowerInvariant();
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False &&
            (key.EndsWith("enabled", StringComparison.Ordinal) || key.EndsWith("configured", StringComparison.Ordinal))) return false;
        if (key is "signingstatus" or "signaturestatus" or "certificatestatus") return false;
        return key.Contains("password", StringComparison.Ordinal) || key.Contains("passphrase", StringComparison.Ordinal) ||
            key.Contains("secret", StringComparison.Ordinal) || key.Contains("privatekey", StringComparison.Ordinal) ||
            key.Contains("credential", StringComparison.Ordinal) || key.Contains("token", StringComparison.Ordinal) ||
            key.Contains("apikey", StringComparison.Ordinal) || key.Contains("authorization", StringComparison.Ordinal) ||
            key.Contains("connectionstring", StringComparison.Ordinal) || key.Contains("certificate", StringComparison.Ordinal) ||
            key.Contains("signature", StringComparison.Ordinal) || key.Contains("signingkey", StringComparison.Ordinal) ||
            key.Contains("masterkey", StringComparison.Ordinal) || key.StartsWith("pfx", StringComparison.Ordinal) ||
            key.StartsWith("pem", StringComparison.Ordinal) || key is "cookie" or "setcookie" or "signingfile" or
            "certfile" or "certdata" or "certbytes" or "certcontent" or "certpath" or "pwd" or "passwd";
    }

    private static string Clip(string text, int limit)
    {
        if (text.Length <= limit) return text;
        int end = limit - 1;
        if (char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end] + "…";
    }

    [GeneratedRegex(@"\b(Bearer|Basic)\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.IgnoreCase)]
    private static partial Regex Authorization();
    [GeneratedRegex("""((?:\b(?:password|passwd|pwd|passphrase|(?:client[_ -]?)?secret|private[_ -]?key|api[_ -]?key|(?:access[_ -]?)?token|connection[_ -]?string)\b|密码|令牌|私钥)["']?\s*[:=：]\s*)(?:"(?:\\.|[^"\\\r\n])*"|'[^'\r\n]*'|[^\s;,，]+)""",
        RegexOptions.IgnoreCase)]
    private static partial Regex CredentialValue();
    [GeneratedRegex(@"(\b[a-z][a-z0-9+.-]*://)[^\s/:@]+:[^\s/@]+@", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialInUri();
    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b")]
    private static partial Regex Jwt();
}
