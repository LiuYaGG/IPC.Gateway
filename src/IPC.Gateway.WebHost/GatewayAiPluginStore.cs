using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IPC.Gateway.WebHost;

internal sealed record AiPluginManifest(string Id, string Name, string Version, string Format, string MimeType,
    string Executable, string Runtime, string ToolCalling = "either", string[]? ProviderPresets = null,
    string[]? Protocols = null, int ApiVersion = 1);

internal sealed record AiInstalledPlugin(AiPluginManifest Manifest, bool Enabled, string ExecutablePath, string Sha256);

internal sealed partial class GatewayAiPluginStore(IConfiguration configuration, ILogger<GatewayAiPluginStore> log)
{
    internal const int MaxPackageBytes = 128 * 1024 * 1024;
    internal const int MaxPlugins = 32;
    private const int MaxRegistryBytes = 192 * 1024;
    private const int MaxGenerations = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 12
    };

    private readonly SemaphoreSlim _installSlot = new(1, 1);
    internal string Root { get; } = ResolveRoot(configuration);
    private string Registry => Path.Combine(Root, "installed.json");
    private string PackageRoot => Path.Combine(Root, "packages");

    public IReadOnlyList<AiInstalledPlugin> List()
    {
        try { return ReadRegistry().Select(Resolve).ToArray(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or GatewayAiException)
        {
            log.LogWarning(error, "AI plugin registry could not be read.");
            return [];
        }
    }

    public AiInstalledPlugin SetEnabled(string id, bool enabled)
    {
        if (!ValidIdentifier(id)) throw Missing();
        using var update = LockRegistry();
        var entries = ReadRegistry();
        int index = Array.FindIndex(entries, item => item.Manifest.Id == id);
        if (index < 0) throw Missing();
        var next = entries[index] with { Enabled = enabled };
        var plugin = Resolve(next);
        if (enabled && !IsIntact(plugin))
            throw Invalid("插件文件不可用，请重新安装与本网关架构匹配的插件包。", 409);
        entries[index] = next;
        WriteRegistry(entries);
        return plugin;
    }

    internal bool IsIntact(AiInstalledPlugin plugin)
    {
        try
        {
            ValidateManifest(plugin.Manifest);
            VerifySha256(plugin.Sha256);
            string directory = PackageDirectory(plugin.Manifest.Id, plugin.Sha256);
            string path = Path.Combine(directory, RelativePath(plugin.Manifest.Executable, false));
            return plugin.ExecutablePath == path && HasPlainPath(path) && HasNativeHeader(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or GatewayAiException)
        {
            return false;
        }
    }

    private static string ResolveRoot(IConfiguration configuration)
    {
        if (configuration["Gateway:Ai:PluginDirectory"]?.Trim() is { Length: > 0 } configured)
            return Path.GetFullPath(configured, AppContext.BaseDirectory);
        string history = Path.GetFullPath(configuration["Gateway:History:Directory"] ?? "Data/History", AppContext.BaseDirectory);
        return Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(history)) ?? AppContext.BaseDirectory,
            "Ai", "ToolPlugins");
    }

    private Entry[] ReadRegistry()
    {
        if (!File.Exists(Registry)) return [];
        if (!HasPlainPath(Registry)) throw Invalid("插件注册文件路径无效。");
        using var stream = new FileStream(Registry, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaxRegistryBytes) throw Invalid("插件注册文件超过容量上限。");
        var entries = JsonSerializer.Deserialize<Entry[]>(stream, Json) ?? throw Invalid("插件注册文件无效。");
        if (entries.Length > MaxPlugins) throw Invalid("插件注册表超过数量上限。");
        foreach (var entry in entries)
        {
            if (entry?.Manifest is null) throw Invalid("插件注册文件无效。");
            ValidateManifest(entry.Manifest, requireCurrentRuntime: false);
            VerifySha256(entry.Sha256);
        }
        if (entries.Select(entry => entry.Manifest.Id).Distinct(StringComparer.Ordinal).Count() != entries.Length)
            throw Invalid("插件注册文件含有重复标识。");
        return entries;
    }

    private void WriteRegistry(Entry[] entries)
    {
        string temporary = Path.Combine(Root, $".registry-{Guid.NewGuid():N}");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, entries, Json);
                if (stream.Length > MaxRegistryBytes) throw Invalid("插件注册文件超过容量上限。");
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, Registry, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private FileStream LockRegistry()
    {
        CreateDirectory(Root);
        string path = Path.Combine(Root, ".install.lock");
        if (!HasPlainPath(Root) || File.Exists(path) && !HasPlainPath(path)) throw Invalid("插件安装目录路径无效。");
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
        catch (IOException) { throw Invalid("插件正由另一个进程更新，请稍后重试。", 409); }
    }

    private string PackageDirectory(string id, string sha256) => Path.Combine(PackageRoot, id, sha256);

    private AiInstalledPlugin Resolve(Entry entry) => new(entry.Manifest, entry.Enabled,
        Path.Combine(PackageDirectory(entry.Manifest.Id, entry.Sha256), RelativePath(entry.Manifest.Executable, false)), entry.Sha256);

    private bool HasPlainPath(string path)
    {
        string relative = Path.GetRelativePath(Root, path);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return false;
        string current = Root;
        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        if (relative == ".") return true;
        foreach (string name in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, name);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        }
        return true;
    }

    private static void CreateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void ValidateManifest(AiPluginManifest manifest, bool requireCurrentRuntime = true)
    {
        if (manifest.ApiVersion != 1 || !ValidIdentifier(manifest.Id) ||
            manifest.Name is not { Length: > 0 and <= 100 } || string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name.Any(char.IsControl) ||
            manifest.Version is not { Length: > 0 and <= 32 } || !manifest.Version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+') ||
            manifest.ToolCalling is not ("either" or "native" or "structured") ||
            !ValidFilter(manifest.ProviderPresets) || !ValidFilter(manifest.Protocols))
            throw Invalid("插件清单无效，请检查版本、名称、模型匹配条件和接口版本。");

        string? mime = manifest.Format switch
        {
            "xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            "pdf" => "application/pdf",
            "png" => "image/png",
            "csv" => "text/csv",
            _ => null
        };
        if (mime is null || manifest.MimeType != mime)
            throw Invalid("插件清单的文件格式或媒体类型无效。支持 xlsx、docx、pdf、png 和 csv。");

        string entry = RelativePath(manifest.Executable, false);
        if (manifest.Runtime is not ("win-x64" or "win-arm64" or "win-x86" or "linux-x64" or "linux-arm64") ||
            requireCurrentRuntime && manifest.Runtime != CurrentRuntime ||
            manifest.Runtime.StartsWith("win-", StringComparison.Ordinal) && !entry.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw Invalid("插件入口或运行环境与当前网关不兼容。");

        static bool ValidFilter(string[]? values) => values == null ||
            (values.Length <= 16 && values.All(ValidIdentifier) && values.Distinct(StringComparer.Ordinal).Count() == values.Length);
    }

    private static string CurrentRuntime => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 when OperatingSystem.IsWindows() => "win-x64",
        Architecture.Arm64 when OperatingSystem.IsWindows() => "win-arm64",
        Architecture.X86 when OperatingSystem.IsWindows() => "win-x86",
        Architecture.X64 when OperatingSystem.IsLinux() => "linux-x64",
        Architecture.Arm64 when OperatingSystem.IsLinux() => "linux-arm64",
        _ => ""
    };

    private static bool ValidIdentifier(string? text) => text is { Length: > 0 and <= 48 } &&
        IsIdentifierLetter(text[0]) && text.All(c => IsIdentifierLetter(c) || c is '_' or '-') && !IsReservedWindowsName(text);

    private static bool IsIdentifierLetter(char value) => value is >= 'a' and <= 'z' or >= '0' and <= '9';

    private static GatewayAiException Invalid(string message, int status = 422) => new("AI_PLUGIN_INVALID", message, status);
    private static GatewayAiException Missing() => new("AI_PLUGIN_NOT_FOUND", "未找到此工具插件。", 404);
    private sealed record Entry(AiPluginManifest Manifest, bool Enabled, string Sha256);
}
