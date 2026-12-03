using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IPC.Gateway.Ai;

public sealed partial class AiProviderClient(HttpClient client)
{
    private const int MaxResponseBytes = 8 * 1024 * 1024;
    private const int MaxImageBytes = 6 * 1024 * 1024;
    private const int MaxImageBase64 = MaxImageBytes * 4 / 3;
    private const string JsonInstruction = "Return a valid JSON object. Do not wrap the JSON in Markdown.";
    private const string GeneratedGeminiIdPrefix = "gateway_gemini_";
    private const char ChatReasoningPart = '\u0000';
    private const char ChatEncryptedPart = '\u0001';
    private const char ChatNativeReasoningPart = '\u0002';
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly HashSet<string> ImageTypes = new(StringComparer.Ordinal)
    {
        "image/jpeg", "image/png", "image/gif", "image/webp"
    };

    public async IAsyncEnumerable<AiReplyEvent> StreamAsync(
        AiModelConnection connection,
        IReadOnlyList<AiMessage> messages,
        bool structured,
        [EnumeratorCancellation] CancellationToken token = default,
        IReadOnlyList<AiToolDefinition>? tools = null)
    {
        ValidateInput(connection, messages);
        if (tools is { Count: > 0 })
            ValidateTools(connection, tools);
        else
            tools = null;
        if (structured)
            messages = [new("system", JsonInstruction), .. messages];

        var (endpoint, body) = BuildRequest(connection, messages, structured, tools);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(body, JsonOptions);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new ByteArrayContent(payload)
        };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Accept.Add(new(connection.Capabilities.Stream
            ? connection.Protocol == "bedrock-converse" ? "application/vnd.amazon.eventstream" : "text/event-stream"
            : "application/json"));
        if (connection.Protocol == "anthropic-messages")
        {
            request.Headers.Add("anthropic-version", "2023-06-01");
            if (messages.Any(message => message.DocumentId != null)) request.Headers.Add("anthropic-beta", "files-api-2025-04-14");
        }
        await AuthenticateAsync(connection, request, payload, token);
        using HttpResponseMessage response = await SendAsync(request, token);
        await using Stream stream = await response.Content.ReadAsStreamAsync(token);

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (connection.Capabilities.Stream && connection.Protocol == "bedrock-converse"
            && mediaType is not "application/json")
        {
            await foreach (var update in ReadBedrockStreamAsync(stream, token))
                yield return update;
            yield break;
        }

        if (connection.Capabilities.Stream && mediaType is not ("application/json" or "application/problem+json"))
        {
            bool seenEvent = false;
            int geminiCallCount = 0;
            int previousCallCount = messages.Sum(message => message.ToolCalls?.Count ?? 0);
            await foreach (string data in ReadSseAsync(stream, token))
            {
                if (data == "[DONE]")
                    break;
                if (data.Length == 0)
                    continue;
                seenEvent = true;
                using JsonDocument document = ParseJson(data);
                foreach (var update in ParseReply(connection.Protocol, document.RootElement, geminiCallCount, previousCallCount))
                {
                    geminiCallCount += update.ToolCalls?.Count ?? 0;
                    yield return update;
                }
            }
            if (!seenEvent)
                throw new AiProviderException("模型服务返回了空的事件流。");
            yield break;
        }

        using var result = await ReadJsonAsync(stream, MaxResponseBytes, token);
        foreach (var update in ParseReply(connection.Protocol, result.RootElement,
                     previousCallCount: messages.Sum(message => message.ToolCalls?.Count ?? 0)))
            yield return update;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        }
        catch (HttpRequestException)
        {
            throw new AiProviderException("无法连接模型服务，请检查地址和网络设置。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new AiProviderException("模型服务响应超时。");
        }

        if (response.IsSuccessStatusCode)
            return response;

        HttpStatusCode status = response.StatusCode;
        response.Dispose();
        string message = status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "模型服务拒绝访问，请检查凭据和模型权限。",
            HttpStatusCode.NotFound => "模型服务找不到请求的接口或模型。",
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => "模型服务拒绝了请求，请检查模型及其输入能力。",
            HttpStatusCode.TooManyRequests => "模型服务请求过多或额度不足。",
            _ => $"模型服务请求失败（HTTP {(int)status}）。"
        };
        throw new AiProviderException(message, status);
    }

    private static void ValidateInput(AiModelConnection connection, IReadOnlyList<AiMessage> messages)
    {
        if (string.IsNullOrWhiteSpace(connection.Model) || connection.Model.Length > 2048)
            throw new AiProviderException("模型标识无效。");
        if (messages.Count is 0 or > 128 || !messages.Any(message => message.Role == "user"))
            throw new AiProviderException("对话必须包含用户消息，且最多可发送 128 条消息。");

        long textSize = 0;
        long imageSize = 0;
        var availableCalls = new HashSet<string>(StringComparer.Ordinal);
        var allCalls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Role is not ("system" or "user" or "assistant" or "tool"))
                throw new AiProviderException("对话消息角色无效。");
            if (message.DocumentId != null &&
                (message.Role != "user" || message.Image != null ||
                    !SupportsDeepSeekFiles(connection.Protocol, connection.Endpoint, connection.Model) ||
                    !ValidDocumentId(message.DocumentId)))
                throw new AiProviderException("当前模型或消息不支持该文件引用。");
            if (message.Role != "tool" && availableCalls.Count != 0)
                throw new AiProviderException("工具调用缺少对应结果。");
            if (message.Role == "tool"
                && (message.ToolCallId is null || !availableCalls.Remove(message.ToolCallId)))
                throw new AiProviderException("工具结果缺少对应调用。");
            if (message.ProviderData is { Count: > 0 } providerData)
            {
                if (message.Role != "assistant" || message.ToolCalls is not { Count: > 0 }
                    || providerData.Count > 2048 || providerData.Sum(value => (long)value.Length) > 256 * 1024)
                    throw new AiProviderException("模型续接数据无效或过长。");
                textSize += providerData.Sum(value => (long)value.Length);
            }
            if (message.ToolCalls is { Count: > 0 } calls)
            {
                if (!connection.Capabilities.Tools || message.Role != "assistant" || calls.Count > 16)
                    throw new AiProviderException("工具调用消息无效。");
                foreach (var call in calls)
                {
                    if (call.Id is not { Length: > 0 and <= 256 } id || !allCalls.Add(id)
                        || !ValidToolName(call.Name) || call.ArgumentsDelta is { Length: > 32 * 1024 }
                        || call.ProviderData is { Length: > 128 * 1024 })
                        throw new AiProviderException("工具调用消息无效。");
                    availableCalls.Add(id);
                    using var _ = ToolArguments(call);
                    textSize += (call.ArgumentsDelta?.Length ?? 0) + (call.ProviderData?.Length ?? 0);
                }
            }
            textSize += message.Text.Length;
            if (message.Image is not { } image)
                continue;
            if (!connection.Capabilities.Vision || message.Role != "user")
                throw new AiProviderException("此模型或消息类型不支持图片输入。");
            if (!ImageTypes.Contains(image.MediaType) || image.Base64.Length > MaxImageBase64
                || !Base64.IsValid(image.Base64, out int decodedLength) || decodedLength == 0)
                throw new AiProviderException("图片格式无效或大小超过 6 MB。");
            imageSize += image.Base64.Length;
        }
        if (availableCalls.Count != 0)
            throw new AiProviderException("工具调用缺少对应结果。");
        if (textSize > 512 * 1024 || imageSize > 2 * MaxImageBase64)
            throw new AiProviderException("对话内容过长或图片总大小超过 12 MB。");
    }

    private static string? Option(AiModelConnection connection, string name) =>
        connection.Options.TryGetValue(name, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    private static void ValidateTools(AiModelConnection connection, IReadOnlyList<AiToolDefinition> tools)
    {
        if (!connection.Capabilities.Tools || tools.Count > 32)
            throw new AiProviderException("此模型不支持工具调用，或工具数量超出限制。");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            if (!ValidToolName(tool.Name) || !names.Add(tool.Name) || tool.Description.Length > 1024
                || tool.Parameters.ValueKind != JsonValueKind.Object || tool.Parameters.GetRawText().Length > 32 * 1024)
                throw new AiProviderException("工具定义无效。");
        }
    }

    private static bool ValidToolName(string? name) => name is { Length: > 0 and <= 64 }
        && name.All(value => char.IsAsciiLetterOrDigit(value) || value is '_' or '-');

    private static JsonDocument ToolArguments(AiToolCallDelta call)
    {
        var document = ParseJson(string.IsNullOrEmpty(call.ArgumentsDelta) ? "{}" : call.ArgumentsDelta, "工具调用参数无效。");
        if (document.RootElement.ValueKind == JsonValueKind.Object)
            return document;
        document.Dispose();
        throw new AiProviderException("工具调用参数必须为 JSON 对象。");
    }

    private static int? MaxTokens(AiModelConnection connection)
    {
        string? value = Option(connection, "maxTokens");
        if (value is null)
            return null;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
            || parsed is < 1 or > 128_000)
            throw new AiProviderException("maxTokens 必须为 1 到 128000 之间的整数。");
        return parsed;
    }

    private static double? Temperature(AiModelConnection connection)
    {
        string? value = Option(connection, "temperature");
        if (value is null)
            return null;
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            || !double.IsFinite(parsed) || parsed is < 0 or > 2)
            throw new AiProviderException("temperature 必须为 0 到 2 之间的数字。");
        return parsed;
    }
}
