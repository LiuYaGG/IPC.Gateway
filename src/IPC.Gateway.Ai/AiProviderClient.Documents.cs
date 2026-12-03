namespace IPC.Gateway.Ai;

public sealed partial class AiProviderClient
{
    public static bool SupportsDeepSeekFiles(string protocol, string endpoint, string model) =>
        protocol is "openai-chat" or "openai-responses" or "anthropic-messages" &&
        model.Equals("deepseek-flash", StringComparison.OrdinalIgnoreCase) &&
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.IdnHost == "api.deepseek.com";

    public async Task<string> UploadDeepSeekDocumentAsync(string secret, string fileName, string mediaType,
        byte[] content, CancellationToken token)
    {
        using var form = new MultipartFormDataContent
        {
            { new StringContent("user_data"), "purpose" },
            { new StringContent("created_at"), "expires_after[anchor]" },
            { new StringContent("3600"), "expires_after[seconds]" }
        };
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new(mediaType);
        form.Add(file, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.deepseek.com/files") { Content = form };
        request.Headers.Authorization = new("Bearer", secret);
        using var response = await SendAsync(request, token);
        using var result = await ReadJsonAsync(await response.Content.ReadAsStreamAsync(token), 65536, token);
        if (result.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
            result.RootElement.TryGetProperty("id", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String &&
            id.GetString() is { } reference && ValidDocumentId(reference))
            return reference;
        throw new AiProviderException("模型文件接口没有返回有效的附件标识。");
    }

    private static bool ValidDocumentId(string id) =>
        id.StartsWith("file-", StringComparison.Ordinal) && id.Length is > 5 and <= 128 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public async Task DeleteDeepSeekDocumentAsync(string secret, string id, CancellationToken token)
    {
        if (!ValidDocumentId(id)) return;
        using var request = new HttpRequestMessage(HttpMethod.Delete, "https://api.deepseek.com/files/" + id);
        request.Headers.Authorization = new("Bearer", secret);
        using var response = await SendAsync(request, token);
    }
}
