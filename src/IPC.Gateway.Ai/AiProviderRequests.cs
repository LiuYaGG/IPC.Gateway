using System.Text.Json;

namespace IPC.Gateway.Ai;

public sealed partial class AiProviderClient
{
    private static (Uri Endpoint, object Body) BuildRequest(
        AiModelConnection connection,
        IReadOnlyList<AiMessage> messages,
        bool structured,
        IReadOnlyList<AiToolDefinition>? tools,
        AiWebSearchProfile? webSearch = null)
    {
        if (!Uri.TryCreate(connection.Endpoint, UriKind.Absolute, out Uri? endpoint)
            || endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0)
            throw new AiProviderException("模型服务地址无效。");

        var stream = connection.Capabilities.Stream;
        var jsonMode = structured && connection.Capabilities.Json;
        var maxTokens = MaxTokens(connection);
        var temperature = Temperature(connection);
        string? profile = connection.ThinkingProfile is { } configured && AiThinking.IsCompatibleProfile(configured, connection.Protocol)
            ? configured : null;
        bool? deep = profile == null ? null : connection.DeepThinking;
        string? effort = profile == AiThinking.OpenAiEffort && deep.HasValue ? deep.Value ? "medium" : "none" : null;
        if (effort == "medium" || profile == AiThinking.ClaudeAdaptive && deep == true) temperature = null;

        switch (connection.Protocol)
        {
            case "openai-chat":
            case "azure-openai":
                var apiVersion = Option(connection, "apiVersion");
                if (connection.Protocol == "azure-openai")
                {
                    if (apiVersion is null)
                        endpoint = AzureV1(endpoint, "chat/completions");
                    else
                        endpoint = SetQuery(WithOperation(endpoint, "chat/completions",
                            $"openai/deployments/{Uri.EscapeDataString(connection.Model)}/chat/completions"),
                            "api-version", apiVersion);
                }
                else
                    endpoint = WithOperation(endpoint, "chat/completions");

                bool completionLimit = endpoint.Host is "api.openai.com" or "api.minimax.cn" or "api.minimax.io"
                    || connection.Protocol == "azure-openai" && apiVersion is null;
                return (endpoint, new
                {
                    model = connection.Model,
                    stream,
                    messages = OrderedMessages(messages).Select(message => ChatMessage(message, profile == AiThinking.TemplateThinking)),
                    stream_options = stream && EnableUsageOption(endpoint, connection) ? new { include_usage = true } : null,
                    response_format = jsonMode ? new { type = "json_object" } : null,
                    max_tokens = completionLimit ? null : maxTokens,
                    max_completion_tokens = completionLimit ? maxTokens : null,
                    temperature,
                    reasoning_effort = effort,
                    thinking = (profile is AiThinking.DeepSeek or AiThinking.ChatThinking) && deep.HasValue
                        ? new { type = deep.Value ? "enabled" : "disabled" }
                        : null,
                    enable_thinking = profile == AiThinking.Qwen ? deep : null,
                    chat_template_kwargs = profile == AiThinking.TemplateThinking && deep.HasValue
                        ? new { enable_thinking = deep.Value }
                        : null,
                    tool_calls_switch = tools is not null && endpoint.Host == "spark-api-open.xf-yun.com" ? (bool?)true : null,
                    tools = webSearch == AiWebSearchProfile.DeepSeek ? DeepSeekWebTools : tools?.Select(tool => (object)new
                    {
                        type = "function",
                        function = new { name = tool.Name, description = tool.Description, parameters = tool.Parameters }
                    })
                });

            case "openai-responses":
                var azure = connection.AuthType == "azure-api-key"
                    || endpoint.AbsolutePath.Contains("/openai/", StringComparison.Ordinal);
                endpoint = azure ? AzureV1(endpoint, "responses") : WithOperation(endpoint, "responses");
                string? responseEffort = webSearch != null && endpoint.IdnHost == "api.deepseek.com" ? "none" : effort;
                return (endpoint, new
                {
                    model = connection.Model,
                    stream,
                    store = false,
                    include = webSearch == AiWebSearchProfile.OpenAiResponses ? new[] { "web_search_call.action.sources" } :
                        tools is not null && (endpoint.Host == "api.openai.com" || azure || profile == AiThinking.OpenAiEffort)
                        ? new[] { "reasoning.encrypted_content" }
                        : null,
                    input = OrderedMessages(messages).SelectMany(ResponsesMessages),
                    text = jsonMode ? new { format = new { type = "json_object" } } : null,
                    max_output_tokens = maxTokens,
                    temperature,
                    reasoning = responseEffort == null ? null : new { effort = responseEffort, summary = deep == true ? "auto" : null },
                    tools = HostedResponsesTools(webSearch) ?? tools?.Select(tool => (object)new
                    {
                        type = "function",
                        name = tool.Name,
                        description = tool.Description,
                        parameters = tool.Parameters,
                        strict = false
                    })
                });

            case "anthropic-messages":
                endpoint = WithOperation(endpoint, "messages");
                return (endpoint, new
                {
                    model = connection.Model,
                    stream,
                    max_tokens = maxTokens ?? 4096,
                    temperature,
                    thinking = profile == AiThinking.ClaudeAdaptive && deep.HasValue
                        ? new { type = deep.Value ? "adaptive" : "disabled", display = deep.Value ? "summarized" : null }
                        : null,
                    system = SystemText(messages),
                    messages = GroupToolResults(messages, ClaudeMessage, "user",
                        message => new { type = "tool_result", tool_use_id = message.ToolCallId, content = message.Text },
                        (role, parts) => new { role, content = parts }),
                    tools = webSearch == AiWebSearchProfile.Claude ? ClaudeWebTools : tools?.Select(tool => (object)new
                    {
                        name = tool.Name,
                        description = tool.Description,
                        input_schema = tool.Parameters
                    })
                });

            case "gemini":
            case "vertex-gemini":
                endpoint = GeminiEndpoint(endpoint, connection);
                var system = SystemText(messages);
                var geminiJsonMode = jsonMode && tools is not { Count: > 0 };
                var thinkingConfig = profile == AiThinking.GeminiBudget && deep.HasValue
                    ? new { includeThoughts = deep.Value, thinkingBudget = deep.Value ? 2048 : 0 }
                    : null;
                return (endpoint, new
                {
                    systemInstruction = system is null ? null : new { parts = new[] { new { text = system } } },
                    contents = GeminiMessages(messages),
                    generationConfig = geminiJsonMode || maxTokens is not null || temperature is not null || thinkingConfig != null ? new
                    {
                        responseMimeType = geminiJsonMode ? "application/json" : null,
                        maxOutputTokens = maxTokens,
                        temperature,
                        thinkingConfig
                    } : null,
                    tools = webSearch == AiWebSearchProfile.Gemini ? GeminiWebTools : tools is { Count: > 0 } ? new object[] { new
                    {
                        functionDeclarations = tools.Select(tool => new
                        {
                            name = tool.Name,
                            description = tool.Description,
                            parametersJsonSchema = tool.Parameters
                        })
                    } } : null
                });

            case "bedrock-converse":
                if (endpoint.Query.Length != 0)
                    throw new AiProviderException("Bedrock 地址不能包含查询参数。");
                string path = endpoint.AbsolutePath.TrimEnd('/');
                const string converse = "/converse";
                const string converseStream = "/converse-stream";
                string operation = stream ? converseStream : converse;
                if (path.EndsWith(converseStream, StringComparison.Ordinal))
                    path = path[..^converseStream.Length];
                else if (path.EndsWith(converse, StringComparison.Ordinal))
                    path = path[..^converse.Length];
                else
                    path += $"/model/{Uri.EscapeDataString(connection.Model)}";
                endpoint = new UriBuilder(endpoint) { Path = path + operation }.Uri;
                return (endpoint, new
                {
                    system = BedrockSystem(messages),
                    messages = GroupToolResults(messages, BedrockMessage, "user",
                        message => new { toolResult = new { toolUseId = message.ToolCallId, content = new[] { new { text = message.Text } } } },
                        (role, parts) => new { role, content = parts }),
                    inferenceConfig = maxTokens is not null || temperature is not null ? new { maxTokens, temperature } : null,
                    toolConfig = tools is { Count: > 0 } ? new
                    {
                        tools = tools.Select(tool => new
                        {
                            toolSpec = new { name = tool.Name, description = tool.Description, inputSchema = new { json = tool.Parameters } }
                        })
                    } : null
                });
            default:
                throw new AiProviderException("不支持此模型协议。");
        }
    }

    private static bool EnableUsageOption(Uri endpoint, AiModelConnection connection)
    {
        if (bool.TryParse(Option(connection, "includeUsage"), out bool enabled))
            return enabled;
        // Compatible endpoints can reject stream_options. Default it only on documented endpoints.
        return endpoint.Host is "api.openai.com" or "api.deepseek.com" or "qianfan.baidubce.com"
            or "api.hunyuan.cloud.tencent.com" or "api.minimax.cn" or "api.minimax.io"
            or "dashscope.aliyuncs.com" || endpoint.Host.EndsWith(".maas.aliyuncs.com", StringComparison.Ordinal)
            || endpoint.Host.EndsWith(".openai.azure.com", StringComparison.Ordinal) && connection.Protocol == "azure-openai";
    }

    private static string? SystemText(IEnumerable<AiMessage> messages)
    {
        var text = string.Join("\n\n", messages.Where(message => message.Role == "system").Select(message => message.Text));
        return text.Length == 0 ? null : text;
    }

    private static IEnumerable<AiMessage> OrderedMessages(IReadOnlyList<AiMessage> messages)
    {
        if (SystemText(messages) is { } system)
            yield return new("system", system);
        foreach (var message in messages)
            if (message.Role != "system")
                yield return message;
    }

    private static object? BedrockSystem(IReadOnlyList<AiMessage> messages)
    {
        string? text = SystemText(messages);
        return text is null ? null : new[] { new { text } };
    }

    private static object ChatMessage(AiMessage message, bool templateThinking)
    {
        var (text, encrypted, native) = ReadChatContinuation(message.ProviderData ?? []);
        bool useNative = templateThinking || native;
        return new
        {
            role = message.Role,
            reasoning_content = useNative ? null : text,
            reasoning = useNative ? text : null,
            encrypted_content = encrypted,
            tool_call_id = message.Role == "tool" ? message.ToolCallId : null,
            tool_calls = message.ToolCalls?.Select(call => new
            {
                id = call.Id,
                type = "function",
                function = new { name = call.Name, arguments = call.ArgumentsDelta ?? "{}" }
            }),
            content = message.DocumentId is { } document
                ? Parts(message.Text, new { type = "file", file_id = document }, new { type = "text", text = message.Text })
                : message.Image is { } image
                ? Parts(message.Text, new { type = "text", text = message.Text },
                    new { type = "image_url", image_url = new { url = DataUri(image) } })
                : message.ToolCalls is { Count: > 0 } && message.Text.Length == 0 ? null : (object)message.Text
        };
    }

    public static IReadOnlyList<string> CompactChatContinuation(IReadOnlyList<string> parts)
    {
        var (reasoning, encrypted, native) = ReadChatContinuation(parts);
        return EncodeChatContinuation(reasoning, encrypted, native);
    }

    private static IReadOnlyList<string> EncodeChatContinuation(string? reasoning, string? encrypted, bool native)
    {
        char reasoningPart = native ? ChatNativeReasoningPart : ChatReasoningPart;
        return (reasoning, encrypted) switch
        {
            (null, null) => [],
            (null, _) => [ChatEncryptedPart + encrypted],
            (_, null) => [reasoningPart + reasoning],
            _ => [reasoningPart + reasoning, ChatEncryptedPart + encrypted]
        };
    }

    private static (string? Reasoning, string? Encrypted, bool Native) ReadChatContinuation(IReadOnlyList<string> parts)
    {
        if (parts.Count == 0) return (null, null, false);
        var reasoning = new System.Text.StringBuilder();
        string? encrypted = null;
        bool native = false;
        foreach (string part in parts)
        {
            if (part.Length == 0) continue;
            if (part[0] == ChatEncryptedPart)
                encrypted = part[1..];
            else
            {
                native |= part[0] == ChatNativeReasoningPart;
                reasoning.Append(part.AsSpan(part[0] is ChatReasoningPart or ChatNativeReasoningPart ? 1 : 0));
            }
        }
        return (reasoning.Length > 0 ? reasoning.ToString() : null, encrypted, native);
    }

    private static IEnumerable<object> ResponsesMessages(AiMessage message)
    {
        if (message.Role == "tool")
        {
            yield return new { type = "function_call_output", call_id = message.ToolCallId, output = message.Text };
            yield break;
        }
        if (message.ProviderData is { Count: > 0 } data)
        {
            foreach (string payload in data)
            {
                using var document = ParseJson(payload, "OpenAI Responses 续接数据格式无效。");
                var item = document.RootElement;
                if (ResponseReasoning(item) is null)
                    throw new AiProviderException("OpenAI Responses 续接数据格式无效。");
                yield return item.Clone();
            }
        }
        if (message.Image is not null || message.ToolCalls is not { Count: > 0 } || message.Text.Length > 0)
            yield return new
            {
                role = message.Role,
                content = message.DocumentId is { } document
                    ? Parts(message.Text, new { type = "input_file", file_id = document }, new { type = "input_text", text = message.Text })
                    : message.Image is { } image
                    ? Parts(message.Text, new { type = "input_text", text = message.Text },
                        new { type = "input_image", image_url = DataUri(image) })
                    : (object)message.Text
            };
        if (message.ToolCalls is null)
            yield break;
        foreach (var call in message.ToolCalls)
            yield return new
            {
                type = "function_call",
                call_id = call.Id,
                name = call.Name,
                arguments = call.ArgumentsDelta ?? "{}"
            };
    }

    private static object ClaudeMessage(AiMessage message) => new
    {
        role = message.Role,
        content = message.DocumentId is { } document
            ? Parts(message.Text, new { type = "document", source = new { type = "file", file_id = document } },
                new { type = "text", text = message.Text })
            : message.Image is { } image
            ? Parts(message.Text, new { type = "text", text = message.Text },
                new { type = "image", source = new { type = "base64", media_type = image.MediaType, data = image.Base64 } })
            : message.ToolCalls is { Count: > 0 } calls
                ? ClaudeToolParts(message, calls)
                : (object)message.Text
    };

    private static IEnumerable<object> ClaudeToolParts(AiMessage message, IReadOnlyList<AiToolCallDelta> calls)
    {
        object ToolUse(AiToolCallDelta call) => new { type = "tool_use", id = call.Id, name = call.Name, input = ToolInput(call) };
        if (message.ProviderData is not { Count: > 0 } data)
            return ToolParts(message.Text, new { type = "text", text = message.Text }, calls, ToolUse);

        var parts = new SortedDictionary<int, object>();
        var blocks = new SortedDictionary<int, ClaudeContinuation>();
        foreach (string payload in data)
        {
            using var document = ParseJson(payload, "Claude 续接数据格式无效。");
            int? index = Count(document.RootElement, "index");
            string? type = Text(document.RootElement, "type");
            if (index == null || type is not ("text" or "thinking" or "redacted_thinking"))
                throw new AiProviderException("Claude 续接数据格式无效。");
            if (!blocks.TryGetValue(index.Value, out var block))
                blocks.Add(index.Value, block = new ClaudeContinuation(type));
            if (block.Type != type)
                throw new AiProviderException("Claude 续接数据格式无效。");
            block.Content.Append(Text(document.RootElement, type == "redacted_thinking" ? "data" : type));
            block.Signature.Append(Text(document.RootElement, "signature"));
        }
        foreach (var (index, block) in blocks)
        {
            string content = block.Content.ToString();
            parts.Add(index, block.Type switch
            {
                "text" => (object)new { type = "text", text = content },
                "thinking" when block.Signature.Length > 0 => new { type = "thinking", thinking = content, signature = block.Signature.ToString() },
                "redacted_thinking" when content.Length > 0 => new { type = "redacted_thinking", data = content },
                _ => throw new AiProviderException("Claude 续接数据缺少完整签名。")
            });
        }
        foreach (var call in calls)
            if (!parts.TryAdd(call.Index, ToolUse(call)))
                throw new AiProviderException("Claude 续接数据格式无效。");
        // A caller may supply canonical thinking blocks and a separate assistant text.
        if (message.Text.Length > 0 && !blocks.Values.Any(block => block.Type == "text"))
        {
            int firstTool = calls.Min(call => call.Index);
            return [.. parts.Where(part => part.Key < firstTool).Select(part => part.Value),
                new { type = "text", text = message.Text }, .. parts.Where(part => part.Key >= firstTool).Select(part => part.Value)];
        }
        return parts.Values;
    }

    private sealed class ClaudeContinuation(string type)
    {
        public string Type { get; } = type;
        public System.Text.StringBuilder Content { get; } = new();
        public System.Text.StringBuilder Signature { get; } = new();
    }

    private static IEnumerable<object> GeminiMessages(IReadOnlyList<AiMessage> messages)
    {
        var calls = messages.SelectMany(message => message.ToolCalls ?? []).ToDictionary(call => call.Id!, StringComparer.Ordinal);
        return GroupToolResults(messages, GeminiMessage, "user",
            message =>
            {
                var call = calls[message.ToolCallId!];
                return new { functionResponse = new { id = GeminiNativeId(call), name = call.Name, response = new { output = message.Text } } };
            },
            (role, parts) => new { role, parts });
    }

    private static object GeminiMessage(AiMessage message) => new
    {
        role = message.Role == "assistant" ? "model" : "user",
        parts = message.Image is { } image
            ? Parts(message.Text, new { text = message.Text },
                new { inlineData = new { mimeType = image.MediaType, data = image.Base64 } })
            : message.ToolCalls is { Count: > 0 } calls
                ? ToolParts(message.Text, new { text = message.Text }, calls,
                    call => new
                    {
                        functionCall = new { id = GeminiNativeId(call), name = call.Name, args = ToolInput(call) },
                        thoughtSignature = call.ProviderData
                    })
                : [new { text = message.Text }]
    };

    private static string? GeminiNativeId(AiToolCallDelta call) =>
        call.Id?.StartsWith(GeneratedGeminiIdPrefix, StringComparison.Ordinal) == false ? call.Id : null;

    private static object BedrockMessage(AiMessage message) => new
    {
        role = message.Role,
        content = message.Image is { } image
            ? Parts(message.Text, new { text = message.Text }, new
            {
                image = new { format = image.MediaType["image/".Length..], source = new { bytes = image.Base64 } }
            })
            : message.ToolCalls is { Count: > 0 } calls
                ? [.. BedrockReasoningParts(message.ProviderData),
                    .. ToolParts(message.Text, new { text = message.Text }, calls,
                        call => new { toolUse = new { toolUseId = call.Id, name = call.Name, input = ToolInput(call) } })]
                : [new { text = message.Text }]
    };

    private static IEnumerable<object> BedrockReasoningParts(IReadOnlyList<string>? data)
    {
        if (data is not { Count: > 0 })
            yield break;
        var segments = new SortedDictionary<int, (System.Text.StringBuilder Text, string? Signature, List<byte> Redacted)>();
        foreach (var payload in data)
        {
            using var document = ParseJson(payload, "Bedrock 续接数据格式无效。");
            var item = document.RootElement;
            int index = Count(item, "index") ?? 0;
            if (!segments.TryGetValue(index, out var segment))
                segment = (new(), null, []);
            segment.Text.Append(Text(item, "text"));
            segment.Signature = Text(item, "signature") ?? segment.Signature;
            if (Text(item, "redactedContent") is { } redacted)
            {
                try
                {
                    segment.Redacted.AddRange(Convert.FromBase64String(redacted));
                }
                catch (FormatException)
                {
                    throw new AiProviderException("Bedrock 续接数据格式无效。");
                }
            }
            segments[index] = segment;
        }
        foreach (var segment in segments.Values)
        {
            if (segment.Redacted.Count > 0)
                yield return new { reasoningContent = new { redactedContent = Convert.ToBase64String(segment.Redacted.ToArray()) } };
            else if (segment.Signature is not null)
                yield return new { reasoningContent = new { reasoningText = new { text = segment.Text.ToString(), signature = segment.Signature } } };
        }
    }

    private static IEnumerable<object> GroupToolResults(
        IReadOnlyList<AiMessage> messages,
        Func<AiMessage, object> normalMessage,
        string resultRole,
        Func<AiMessage, object> resultPart,
        Func<string, object[], object> resultMessage)
    {
        for (int index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message.Role == "system")
                continue;
            if (message.Role != "tool")
            {
                yield return normalMessage(message);
                continue;
            }
            var results = new List<object> { resultPart(message) };
            while (index + 1 < messages.Count && messages[index + 1].Role == "tool")
                results.Add(resultPart(messages[++index]));
            yield return resultMessage(resultRole, [.. results]);
        }
    }

    private static object[] ToolParts(
        string text,
        object textPart,
        IEnumerable<AiToolCallDelta> toolCalls,
        Func<AiToolCallDelta, object> toolPart) =>
        text.Length == 0 ? [.. toolCalls.Select(toolPart)] : [textPart, .. toolCalls.Select(toolPart)];

    private static JsonElement ToolInput(AiToolCallDelta call)
    {
        using var document = ToolArguments(call);
        return document.RootElement.Clone();
    }

    private static object[] Parts(string text, object textPart, object imagePart) =>
        text.Length == 0 ? [imagePart] : [textPart, imagePart];

    private static string DataUri(AiImage image) => $"data:{image.MediaType};base64,{image.Base64}";

    private static Uri WithOperation(Uri uri, string operation, string? relative = null)
    {
        string path = uri.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/" + operation, StringComparison.Ordinal))
            path += "/" + (relative ?? operation);
        return new UriBuilder(uri) { Path = path }.Uri;
    }

    private static Uri AzureV1(Uri uri, string operation)
    {
        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/" + operation, StringComparison.Ordinal))
            return WithOperation(uri, operation);
        return WithOperation(uri, operation, path.EndsWith("/openai/v1", StringComparison.Ordinal)
            ? operation
            : path.EndsWith("/openai", StringComparison.Ordinal) ? "v1/" + operation : "openai/v1/" + operation);
    }

    private static Uri GeminiEndpoint(Uri uri, AiModelConnection connection)
    {
        string method = connection.Capabilities.Stream ? ":streamGenerateContent" : ":generateContent";
        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(":streamGenerateContent", StringComparison.Ordinal))
            path = path[..^":streamGenerateContent".Length];
        else if (path.EndsWith(":generateContent", StringComparison.Ordinal))
            path = path[..^":generateContent".Length];
        else if (connection.Protocol == "vertex-gemini" && !path.Contains("/publishers/", StringComparison.Ordinal))
        {
            string project = Option(connection, "project") ?? throw new AiProviderException("Vertex AI 需要配置 project。");
            string location = Option(connection, "location") ?? "global";
            if (path.Length == 0)
                path = "/v1";
            path += $"/projects/{Uri.EscapeDataString(project)}/locations/{Uri.EscapeDataString(location)}/publishers/google";
        }
        int models = path.LastIndexOf("/models/", StringComparison.Ordinal);
        if (models < 0 || path.Length == models + "/models".Length)
        {
            string model = connection.Model.StartsWith("models/", StringComparison.Ordinal) ? connection.Model["models/".Length..] : connection.Model;
            if (path.Length == 0)
                path = "/v1beta";
            if (!path.EndsWith("/models", StringComparison.Ordinal))
                path += "/models";
            path += "/" + Uri.EscapeDataString(model);
        }
        Uri target = new UriBuilder(uri) { Path = path + method }.Uri;
        return connection.Capabilities.Stream ? SetQuery(target, "alt", "sse") : target;
    }

    private static Uri SetQuery(Uri uri, string name, string value)
    {
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !string.Equals(Uri.UnescapeDataString(part.Split('=', 2)[0]), name, StringComparison.Ordinal));
        return new UriBuilder(uri)
        {
            Query = string.Join("&", query.Append($"{name}={Uri.EscapeDataString(value)}"))
        }.Uri;
    }
}
