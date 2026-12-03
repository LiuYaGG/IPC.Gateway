using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace IPC.Gateway.WebHost;

internal sealed class AiMcpStdioWire : AiMcpWire
{
    private readonly Process _process;
    private readonly Stream _input;
    private readonly AiMcpTextReader _output;
    private readonly Task _errors;

    public AiMcpStdioWire(AiMcpTarget target)
    {
        if (target.Scope != "local" || string.IsNullOrEmpty(target.Executable) || !Path.IsPathFullyQualified(target.Executable) ||
            !File.Exists(target.Executable) || string.IsNullOrEmpty(target.WorkingDirectory) ||
            !Path.IsPathFullyQualified(target.WorkingDirectory) || !Directory.Exists(target.WorkingDirectory) ||
            target.Arguments is { Length: > 48 } || target.Arguments?.Any(s => s == null || s.Length > 4096 || s.Contains('\0')) == true)
            throw GatewayAiMcpClient.Invalid("MCP 本机插件的启动配置无效。");
        var start = new ProcessStartInfo(target.Executable)
        {
            WorkingDirectory = target.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = AiMcpTextReader.Utf8,
            StandardOutputEncoding = AiMcpTextReader.Utf8
        };
        start.Environment.Clear();
        foreach (string name in new[] { "SystemRoot", "WINDIR", "TMP", "TEMP", "TMPDIR", "LANG", "LC_ALL" })
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        foreach (string arg in target.Arguments ?? []) start.ArgumentList.Add(arg);
        try { _process = Process.Start(start) ?? throw new Win32Exception(); }
        catch (Win32Exception) { throw GatewayAiMcpClient.Invalid("无法启动 MCP 本机插件，请检查运行环境。", 502); }
        _input = _process.StandardInput.BaseStream;
        _output = new AiMcpTextReader(_process.StandardOutput);
        // Drain diagnostics without exposing plugin output or credentials to the application log.
        _errors = _process.StandardError.BaseStream.CopyToAsync(Stream.Null);
    }

    public override async Task<JsonElement> SendAsync(byte[] json, int? id, CancellationToken ct, AiMcpRequestHeaders? headers = null)
    {
        await WriteAsync(json, ct);
        if (id == null) return default;
        int remaining = GatewayAiMcpClient.MaxMessageBytes;
        while (remaining > 0)
        {
            string line = await _output.ReadLineAsync(remaining, ct) ??
                throw new IOException("MCP process closed its standard output.");
            remaining -= Encoding.UTF8.GetByteCount(line) + 1;
            if (remaining < 0) break;
            if (line.Length == 0) continue;
            var packet = ParsePacket(line);
            if (MatchesResponse(packet, id.Value)) return packet;
            if (headers == null && ServerRequestResponse(packet) is { } reply) await WriteAsync(reply, ct);
        }
        throw GatewayAiMcpClient.MessageTooLarge();
    }

    private async Task WriteAsync(byte[] json, CancellationToken ct)
    {
        await _input.WriteAsync(json, ct);
        await _input.WriteAsync("\n"u8.ToArray(), ct);
        await _input.FlushAsync(ct);
    }

    public override async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync(timeout.Token);
            await _errors.WaitAsync(timeout.Token);
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException or Win32Exception or IOException) { }
        finally { _process.Dispose(); }
    }
}
