using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace IPC.Gateway.Ai;

public sealed partial class AiProviderClient
{
    private const int MaxFrameBytes = 1024 * 1024;
    private static readonly uint[] CrcTable = CreateCrcTable();

    private static async IAsyncEnumerable<string> ReadSseAsync(Stream stream, [EnumeratorCancellation] CancellationToken token)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var buffer = new char[8192];
        var line = new StringBuilder();
        var data = new StringBuilder();
        int total = 0;
        bool afterCarriageReturn = false;
        while (await reader.ReadAsync(buffer.AsMemory(), token) is int read && read != 0)
        {
            total += Encoding.UTF8.GetByteCount(buffer.AsSpan(0, read));
            if (total > MaxResponseBytes)
                throw OversizedResponse();
            for (int index = 0; index < read; index++)
            {
                char character = buffer[index];
                if (character == '\n' && afterCarriageReturn)
                {
                    afterCarriageReturn = false;
                    continue;
                }
                afterCarriageReturn = character == '\r';
                if (character is not ('\r' or '\n'))
                {
                    line.Append(character);
                    if (line.Length > MaxFrameBytes)
                        throw OversizedResponse();
                    continue;
                }
                if (line.Length == 0 && data.Length != 0)
                {
                    yield return data.ToString();
                    data.Clear();
                }
                else
                    AppendDataLine(line, data);
                line.Clear();
            }
        }
        AppendDataLine(line, data);
        if (data.Length != 0)
            yield return data.ToString();
    }

    private static void AppendDataLine(StringBuilder line, StringBuilder data)
    {
        if (line.Length < 5 || line[0] != 'd' || line[1] != 'a' || line[2] != 't' || line[3] != 'a' || line[4] != ':')
            return;
        int start = line.Length > 5 && line[5] == ' ' ? 6 : 5;
        if (data.Length != 0)
            data.Append('\n');
        data.Append(line, start, line.Length - start);
        if (data.Length > MaxFrameBytes)
            throw OversizedResponse();
    }

    private static async Task<JsonDocument> ReadJsonAsync(Stream stream, int limit, CancellationToken token)
    {
        var buffer = new byte[8192];
        using var content = new MemoryStream();
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            if (content.Length + read > limit)
                throw OversizedResponse();
            content.Write(buffer, 0, read);
        }
        try
        {
            return JsonDocument.Parse(content.ToArray());
        }
        catch (JsonException)
        {
            throw InvalidReply();
        }
    }

    private static JsonDocument ParseJson(string json, string? invalidMessage = null)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw invalidMessage is null ? InvalidReply() : new AiProviderException(invalidMessage);
        }
    }

    private static async IAsyncEnumerable<AiReplyEvent> ReadBedrockStreamAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken token)
    {
        byte[] prelude = new byte[12];
        int responseSize = 0;
        bool complete = false;
        while (await stream.ReadAtLeastAsync(prelude, prelude.Length, false, token) is int read && read != 0)
        {
            if (read != prelude.Length || BinaryPrimitives.ReadUInt32BigEndian(prelude.AsSpan(8)) != Crc32(prelude.AsSpan(0, 8)))
                throw InvalidReply();
            int length = BinaryPrimitives.ReadInt32BigEndian(prelude);
            int headerLength = BinaryPrimitives.ReadInt32BigEndian(prelude.AsSpan(4));
            if (length < 16 || headerLength < 0 || headerLength > length - 16)
                throw InvalidReply();
            if (length > MaxFrameBytes || responseSize + length > MaxResponseBytes)
                throw OversizedResponse();
            responseSize += length;

            var frame = new byte[length];
            prelude.CopyTo(frame, 0);
            if (await stream.ReadAtLeastAsync(frame.AsMemory(prelude.Length), length - prelude.Length, false, token)
                != length - prelude.Length
                || BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(length - 4)) != Crc32(frame.AsSpan(0, length - 4)))
                throw InvalidReply();
            var (messageType, eventType) = BedrockHeaders(frame.AsSpan(prelude.Length, headerLength));
            if (messageType is "error" or "exception")
                throw new AiProviderException("Bedrock 在处理请求时返回错误。");
            if (messageType != "event")
                continue;

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(frame.AsMemory(prelude.Length + headerLength, length - 16 - headerLength));
            }
            catch (JsonException)
            {
                throw InvalidReply();
            }
            using var payload = document;
            var root = payload.RootElement;
            switch (eventType)
            {
                case "contentBlockDelta":
                    var delta = Property(root, "delta");
                    if (Text(delta, "text") is { Length: > 0 } text)
                        yield return new(text);
                    if (Text(Property(delta, "toolUse"), "input") is { } arguments)
                        yield return new("", ToolCalls: [new(Count(root, "contentBlockIndex") ?? 0, null, null, arguments)]);
                    var reasoningContent = Property(delta, "reasoningContent");
                    if (BedrockReasoning(reasoningContent, Count(root, "contentBlockIndex") ?? 0, streaming: true) is { } reasoning)
                        yield return new("", ProviderData: [reasoning], ThinkingText: Text(reasoningContent, "text"));
                    break;
                case "contentBlockStart":
                    var tool = Property(Property(root, "start"), "toolUse");
                    if (tool.ValueKind == JsonValueKind.Object)
                        yield return new("", ToolCalls: [new(Count(root, "contentBlockIndex") ?? 0, Text(tool, "toolUseId"), Text(tool, "name"), null)]);
                    break;
                case "metadata":
                    var usage = Property(root, "usage");
                    complete = true;
                    yield return new("", Count(usage, "inputTokens"), Count(usage, "outputTokens"));
                    break;
            }
        }
        if (!complete)
            throw new AiProviderException("Bedrock 响应流提前结束。");
    }

    private static (string? MessageType, string? EventType) BedrockHeaders(ReadOnlySpan<byte> headers)
    {
        string? message = null;
        string? eventName = null;
        while (headers.Length > 0)
        {
            int nameLength = headers[0];
            if (nameLength == 0 || headers.Length < 2 + nameLength)
                throw InvalidReply();
            string name = Encoding.ASCII.GetString(headers.Slice(1, nameLength));
            int type = headers[1 + nameLength];
            headers = headers[(2 + nameLength)..];
            int length = type switch
            {
                0 or 1 => 0,
                2 => 1,
                3 => 2,
                4 => 4,
                5 or 8 => 8,
                6 or 7 when headers.Length >= 2 => BinaryPrimitives.ReadUInt16BigEndian(headers) + 2,
                9 => 16,
                _ => throw InvalidReply()
            };
            if (headers.Length < length)
                throw InvalidReply();
            if (type == 7)
            {
                if (name == ":message-type")
                    message = Encoding.UTF8.GetString(headers[2..length]);
                else if (name == ":event-type")
                    eventName = Encoding.UTF8.GetString(headers[2..length]);
            }
            headers = headers[length..];
        }
        return (message, eventName);
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes)
            crc = CrcTable[(crc ^ value) & 0xff] ^ (crc >> 8);
        return ~crc;
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint value = 0; value < table.Length; value++)
        {
            uint crc = value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xedb88320u);
            table[value] = crc;
        }
        return table;
    }

    private static AiProviderException InvalidReply() => new("模型服务响应格式无效。");

    private static AiProviderException OversizedResponse() => new("模型服务响应超过大小限制。");
}
