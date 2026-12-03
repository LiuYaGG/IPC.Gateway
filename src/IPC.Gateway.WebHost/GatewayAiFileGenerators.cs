using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using IPC.Gateway.Core.Infrastructure.Persistence;

namespace IPC.Gateway.WebHost;

internal sealed record AiFileFormat(string Name, string MimeType, string? Executable = null, string? PluginId = null,
    string? Sha256 = null, bool UseMcp = false);

/// <summary>Administrator-installed generators accept a document as JSON on stdin and return a file on stdout.</summary>
internal sealed class GatewayAiFileGenerators
{
    private readonly GatewayAiPluginStore _plugins;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<string, AiFileFormat> _formats = new(StringComparer.Ordinal)
    {
        ["xlsx"] = new("xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
        ["csv"] = new("csv", "text/csv"),
        ["png"] = new("png", "image/png")
    };
    public GatewayAiFileGenerators(IConfiguration config, GatewayAiPluginStore plugins, ILogger<GatewayAiFileGenerators> log)
    {
        _plugins = plugins;
        foreach (var item in config.GetSection("Gateway:Ai:FileGenerators").GetChildren())
        {
            string name = item["Format"] ?? "", mime = item["MimeType"] ?? "", exe = item["Executable"] ?? "";
            if (!Regex.IsMatch(name, "^[a-z][a-z0-9]{0,11}$") || !Regex.IsMatch(mime, "^[A-Za-z0-9.+-]+/[A-Za-z0-9.+-]+$") ||
                !Path.IsPathFullyQualified(exe) || !File.Exists(exe) || !_formats.TryAdd(name, new(name, mime, exe)))
                log.LogWarning("已跳过文件生成器配置项 {Section}，请检查扩展名、MIME 类型和程序路径。",item.Key);
        }
    }
    public Dictionary<string, AiFileFormat> ForTurn(IReadOnlyList<AiInstalledPlugin> plugins)
    {
        var formats = new Dictionary<string, AiFileFormat>(_formats, StringComparer.Ordinal);
        foreach (var plugin in plugins)
        {
            var manifest = plugin.Manifest;
            formats[manifest.Format] = new(manifest.Format, manifest.MimeType, plugin.ExecutablePath, manifest.Id, plugin.Sha256);
        }
        return formats;
    }

    public static async Task RenderChildAsync(string format)
    {
        var doc = await JsonSerializer.DeserializeAsync<AiFileDocument>(Console.OpenStandardInput(), Json) ?? throw new InvalidDataException();
        using var output = Console.OpenStandardOutput();
        GatewayAiFileRenderer.Render(format, doc, output, CancellationToken.None);
    }

    public async Task RenderAsync(AiFileFormat format, AiFileDocument document, Stream output, CancellationToken token)
    {
        if (format.PluginId is { } id)
        {
            var plugin = _plugins.List().FirstOrDefault(p => p.Manifest.Id == id && p.Enabled &&
                p.Sha256 == format.Sha256 && p.ExecutablePath == format.Executable);
            if (plugin == null || !_plugins.IsIntact(plugin))
                throw new GatewayAiException("AI_PLUGIN_UNAVAILABLE", "生成器插件已停用或更换，请重新生成文件。", 409);
        }
        string executable = format.Executable ?? BuiltInHost();
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (format.Executable == null)
        {
            if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add(typeof(GatewayAiFileGenerators).Assembly.Location);
            info.ArgumentList.Add("--render-ai-file");
        }
        else if (format.PluginId != null)
        {
            info.WorkingDirectory = Path.GetDirectoryName(executable)!;
            info.Environment.Clear();
            foreach (string name in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "TMPDIR", "LANG", "LC_ALL" })
                if (Environment.GetEnvironmentVariable(name) is { } value) info.Environment[name] = value;
            string runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
            info.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(runtime, "..", "..", ".."));
        }
        info.ArgumentList.Add(format.Name);
        using var process = Process.Start(info) ?? throw new IOException("无法启动文件生成器。");
        void Kill()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        using var stop = token.Register(Kill);
        try
        {
            var write = SendDocumentAsync();
            var read = CopyOutputAsync();
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await Task.WhenAll(write, read, errors, process.WaitForExitAsync(token));
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || output.Length == 0) throw new InvalidDataException("生成器未成功输出文件。");
        }
        finally { Kill(); }

        async Task SendDocumentAsync()
        {
            try { await JsonSerializer.SerializeAsync(process.StandardInput.BaseStream, document, Json, token); }
            catch { Kill(); throw; }
            finally { process.StandardInput.Close(); }
        }
        async Task CopyOutputAsync()
        {
            try
            {
                var buffer = new byte[65536];
                int count;
                while ((count = await process.StandardOutput.BaseStream.ReadAsync(buffer, token)) > 0)
                {
                    if (output.Length + count > GatewayAiArchive.MaxFileBytes) throw new InvalidDataException("AI_FILE_SIZE");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                }
            }
            catch { Kill(); throw; }
        }
    }

    private static string BuiltInHost()
    {
        string host = Environment.ProcessPath ?? throw new IOException("无法定位网关程序。");
        var gateway = typeof(GatewayAiFileGenerators).Assembly;
        if (string.Equals(Path.GetFileNameWithoutExtension(host), "dotnet", StringComparison.OrdinalIgnoreCase) ||
            System.Reflection.Assembly.GetEntryAssembly() == gateway) return host;

        // In an embedded host such as IIS the current executable is the web server.
        string? directory = Path.GetDirectoryName(gateway.Location);
        if (directory != null)
        {
            string appHost = Path.Combine(directory, gateway.GetName().Name + (OperatingSystem.IsWindows() ? ".exe" : ""));
            if (File.Exists(appHost)) return appHost;
        }
        string runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        string muxer = Path.GetFullPath(Path.Combine(runtime, "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        return File.Exists(muxer) ? muxer : throw new IOException("无法定位文件生成器的 .NET 主机。");
    }
}
