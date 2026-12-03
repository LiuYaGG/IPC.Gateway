using System.Text;

namespace IPC.Gateway.WebHost;

internal sealed class AiMcpTextReader(StreamReader input)
{
    internal static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly char[] _buffer = new char[4096];
    private int _offset;
    private int _length;

    public async ValueTask<string?> ReadLineAsync(int maxLength, CancellationToken ct)
    {
        var line = new StringBuilder();
        while (true)
        {
            if (_offset == _length)
            {
                _length = await input.ReadAsync(_buffer.AsMemory(), ct);
                _offset = 0;
                if (_length == 0) return line.Length == 0 ? null : line.ToString();
            }
            int newline = Array.IndexOf(_buffer, '\n', _offset, _length - _offset);
            int segment = (newline < 0 ? _length : newline) - _offset;
            if (segment > maxLength - line.Length) throw GatewayAiMcpClient.MessageTooLarge();
            line.Append(_buffer, _offset, segment);
            _offset += segment;
            if (newline < 0) continue;
            _offset++;
            if (line.Length > 0 && line[^1] == '\r') line.Length--;
            return line.ToString();
        }
    }

    public async ValueTask<string> ReadAllAsync(int maxLength, CancellationToken ct)
    {
        var output = new StringBuilder();
        int count;
        while ((count = await input.ReadAsync(_buffer.AsMemory(), ct)) != 0)
        {
            if (count > maxLength - output.Length) throw GatewayAiMcpClient.MessageTooLarge();
            output.Append(_buffer, 0, count);
        }
        return output.ToString();
    }
}
