using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiMcpPackages(IConfiguration configuration, ILogger<GatewayAiMcpPackages> log)
{
    internal const string ExcelId = "excel-mcp-server";
    internal const string ExcelVersion = "2.3.8";
    internal const long MaxBundleBytes = 96L * 1024 * 1024;
    private const string ExcelWheel = "excel_mcp_server-2.3.8-py3-none-any.whl";
    private const string ExcelWheelSha256 = "081ec78d400667f61ed6db2111fe0c8f627e55ee8b229d9db48b79b0e17ca277";
    private const string SourceUrl = "https://github.com/haris-musa/excel-mcp-server";
    private const string Cli = """
        import os, sys
        package = sys.argv.pop(1)
        sys.path.insert(0, package)
        if sys.platform == "win32":
            sys.path[:0] = [os.path.join(package, name) for name in ("win32", "win32/lib", "pythonwin")]
            pywin32 = os.add_dll_directory(os.path.join(package, "pywin32_system32"))
        from excel_mcp.cli import main
        main()
        """;
    private const string PythonProbe = """
        import platform, sys
        if platform.python_implementation() != "CPython" or not (3, 11) <= sys.version_info[:2] <= (3, 14):
            raise SystemExit(1)
        print(sys.executable)
        """;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 8, AllowDuplicateProperties = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };
    private readonly SemaphoreSlim _install = new(1, 1);
    internal string Root { get; } = ResolveRoot(configuration);
    private string PackagePath => Path.Combine(Root, "packages", ExcelId, ExcelVersion);
    private string SitePath => Path.Combine(PackagePath, "site");
    private string DisabledPath => Path.Combine(Root, "excel.disabled");

    public bool IsExcelInstalled => ReadInstallation() != null;
    public bool IsExcelEnabled => IsExcelInstalled && !File.Exists(DisabledPath);

    public object[] Catalog() =>
    [
        new
        {
            id = ExcelId, name = "Excel MCP Server", description = "创建工作表、编辑 Excel 数据和生成图表。",
            sourceUrl = SourceUrl, version = ExcelVersion, installed = IsExcelInstalled, enabled = IsExcelEnabled
        }
    ];

    public Task InstallAsync(string id, CancellationToken token)
    {
        if (!string.Equals(id, ExcelId, StringComparison.Ordinal))
            throw Fault("未找到指定的社区 MCP 插件。", 404);
        return InstallCoreAsync(null, null, token);
    }

    public Task InstallOfflineAsync(Stream input, string sha256, CancellationToken token) =>
        InstallCoreAsync(input, ParseDigest(sha256), token);

    public object[] SetEnabled(string id, bool enabled)
    {
        if (id != ExcelId || !IsExcelInstalled)
            throw Fault("未找到已安装的社区 MCP 插件。", 404);
        if (enabled)
            File.Delete(DisabledPath);
        else
        {
            using var marker = new FileStream(DisabledPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        }
        return Catalog();
    }

    public AiMcpTarget ExcelTarget(string workspace)
    {
        var installation = ReadInstallation() ?? throw Fault("请先安装 Excel MCP Server。", 409);
        if (File.Exists(DisabledPath)) throw Fault("Excel MCP Server 已停用。", 409);
        if (!Path.IsPathFullyQualified(workspace) || !Directory.Exists(workspace) || IsLink(workspace))
            throw Fault("Excel MCP 工作目录无效。");
        return new("stdio", Executable: installation.Python, WorkingDirectory: workspace,
            Arguments: [.. CliArgs(SitePath), "stdio", "--allow-dir", workspace, "--max-file-mb", "32"]);
    }

    private async Task InstallCoreAsync(Stream? bundle, byte[]? digest, CancellationToken token)
    {
        if (!await _install.WaitAsync(0, token))
            throw Fault("另一个 MCP 安装任务正在运行。", 409);
        string stage = Path.Combine(Root, ".install-" + Guid.NewGuid().ToString("N"));
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(token);
        overall.CancelAfter(TimeSpan.FromMinutes(5));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
        var ct = timeout.Token;
        string step = "prepare";
        long started = Stopwatch.GetTimestamp();
        try
        {
            Directory.CreateDirectory(Root);
            if (IsLink(Root)) throw Fault("MCP 安装目录不可为链接。");
            if (bundle == null && IsExcelInstalled) return;
            Directory.CreateDirectory(stage);
            Begin("probe", 35);
            string python = await VerifyPythonAsync(stage, ct);
            string wheels = Path.Combine(stage, "wheels");
            Directory.CreateDirectory(wheels);
            if (bundle == null)
            {
                Begin("download", 150);
                string constraints = Path.Combine(stage, "constraints.txt");
                await File.WriteAllTextAsync(constraints, PackagePins.Constraints, ct);
                await DownloadWheelsAsync(python, stage, wheels, constraints, ct);
            }
            else
            {
                Begin("extract", 90);
                await ExtractBundleAsync(bundle, digest!, wheels, ct);
            }

            Begin("validate", 40);
            await ValidateWheelhouseAsync(wheels, ct);
            if (IsExcelInstalled) return;
            Begin("install", 100);
            string ready = Path.Combine(stage, "ready");
            Directory.CreateDirectory(ready);
            string site = Path.Combine(ready, "site");
            await RunPythonAsync(python, stage, "install",
                ["-I", "-m", "pip", "--isolated", "--disable-pip-version-check", "install", "--no-index",
                 "--ignore-installed", "--no-compile", "--only-binary=:all:", "--no-cache-dir", "--no-input",
                 "--find-links", wheels, "--target", site, ExcelId + "==" + ExcelVersion], ct);
            Begin("verify", 45);
            await RunPythonAsync(python, stage, "verify", [.. CliArgs(site), "stdio", "--help"], ct);
            Begin("publish", 15);
            await File.WriteAllTextAsync(Path.Combine(ready, "installed.json"),
                JsonSerializer.Serialize(new Installation(python), Json), ct);
            ct.ThrowIfCancellationRequested();
            Publish(ready, stage);
            log.LogInformation("MCP package operation {Operation} completed in {ElapsedMs:F0} ms.", step,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            log.LogWarning("MCP package operation {Operation} timed out after {ElapsedMs:F0} ms.", step,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw Fault(step switch
            {
                "probe" => "MCP 安装在检测 CPython 和 pip 时超时。请检查网关服务使用的 Python 路径。",
                "download" => "从 PyPI 下载 Excel MCP 依赖超时。请检查网关服务访问 pypi.org 和 files.pythonhosted.org 的网络、代理设置，或导入离线包。",
                "extract" => "读取 MCP 离线安装包超时。请检查本机磁盘和安装包。",
                "validate" => "校验 MCP 依赖超时。请检查安装目录所在磁盘。",
                "install" => "写入 Excel MCP 依赖超时。请检查安装目录所在磁盘。",
                "verify" => "Excel MCP 启动检查超时。请检查网关服务的 Python 运行环境。",
                _ => "保存 MCP 安装结果超时。请检查安装目录。"
            }, 504);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            log.LogWarning(error, "Managed MCP installation failed during {Operation}.", step);
            throw Fault("无法读取 MCP 插件包或写入安装目录。");
        }
        finally
        {
            try
            {
                string name = Path.GetFileName(stage);
                if (name.StartsWith(".install-", StringComparison.Ordinal) &&
                    Path.GetRelativePath(Root, stage) == name && Directory.Exists(stage) && !IsLink(stage))
                    Directory.Delete(stage, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { log.LogWarning(error, "Could not remove an unfinished MCP installation."); }
            finally { _install.Release(); }
        }

        void Begin(string operation, int seconds)
        {
            ct.ThrowIfCancellationRequested();
            if (step != "prepare")
                log.LogInformation("MCP package operation {Operation} completed in {ElapsedMs:F0} ms.", step,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            step = operation;
            started = Stopwatch.GetTimestamp();
            timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
            log.LogInformation("MCP package operation {Operation} started. Deadline: {Seconds} seconds.", step, seconds);
        }
    }

    private void Publish(string ready, string stage)
    {
        string parent = Path.GetDirectoryName(PackagePath)!;
        Directory.CreateDirectory(parent);
        if (IsLink(parent) || IsLink(Path.GetDirectoryName(parent)!))
            throw Fault("MCP 安装目录不可为链接。");
        using var installLock = new FileStream(Path.Combine(parent, "install.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        if (IsExcelInstalled) return;
        if (Directory.Exists(PackagePath) && IsLink(PackagePath))
            throw Fault("MCP 插件目录不可为链接。");
        string previous = Path.Combine(stage, "previous");
        if (Directory.Exists(PackagePath)) Directory.Move(PackagePath, previous);
        try { Directory.Move(ready, PackagePath); }
        catch
        {
            if (Directory.Exists(previous) && !Directory.Exists(PackagePath)) Directory.Move(previous, PackagePath);
            throw;
        }
    }

    private Installation? ReadInstallation()
    {
        string marker = Path.Combine(PackagePath, "installed.json");
        try
        {
            if (!File.Exists(marker) || !Directory.Exists(SitePath) || IsLink(PackagePath) || IsLink(SitePath) ||
                IsLink(marker) || !File.Exists(Path.Combine(SitePath, "excel_mcp", "cli.py"))) return null;
            using var input = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > 4096) return null;
            var installation = JsonSerializer.Deserialize<Installation>(input, Json);
            return installation?.Python is { Length: > 0 } python && Path.IsPathFullyQualified(python) &&
                File.Exists(python) ? installation : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { return null; }
    }

    private async Task<string> VerifyPythonAsync(string stage, CancellationToken token)
    {
        if (configuration["Gateway:Ai:Mcp:PythonExecutable"]?.Trim() is { Length: > 0 } configured)
        {
            if (!Path.IsPathFullyQualified(configured) || !File.Exists(configured))
                throw Fault("已配置的 MCP Python 路径不可用。请检查 Gateway:Ai:Mcp:PythonExecutable。", 409);
            return await ProbePythonAsync(configured, stage, token);
        }

        foreach (string candidate in PythonCandidates().Distinct(OperatingSystem.IsWindows()
                     ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).Where(File.Exists))
        {
            token.ThrowIfCancellationRequested();
            try { return await ProbePythonAsync(candidate, stage, token); }
            catch (GatewayAiException)
            {
                // An older Python or one without pip can precede a compatible installation.
            }
        }
        throw Fault(OperatingSystem.IsWindows() && Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService()
            ? "网关 Windows 服务未找到可用的 CPython。请为所有用户安装 CPython 3.11 至 3.14 和 pip，或设置 Gateway:Ai:Mcp:PythonExecutable。"
            : "未找到可用的 CPython 3.11 至 3.14 和 pip。请安装兼容版本，或设置 Gateway:Ai:Mcp:PythonExecutable。", 409);
    }

    private async Task<string> ProbePythonAsync(string executable, string stage, CancellationToken token)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
        probe.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            string resolved = (await RunPythonAsync(executable, stage, "probe",
                ["-I", "-S", "-X", "utf8", "-c", PythonProbe], probe.Token)).Trim();
            if (!Path.IsPathFullyQualified(resolved) || !File.Exists(resolved))
                throw Fault("MCP Python 检测未返回可用的解释器路径。请检查 Gateway:Ai:Mcp:PythonExecutable。", 409);
            await RunPythonAsync(resolved, stage, "probe-pip", ["-I", "-m", "pip", "--version"], probe.Token);
            return resolved;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw Fault("MCP Python 运行时检测超时。请检查 Gateway:Ai:Mcp:PythonExecutable。", 409); }
    }

    private async Task<string> RunPythonAsync(string python, string directory, string operation,
        string[] arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(python)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        info.Environment.Clear();
        foreach (string name in new[] { "SystemRoot", "WINDIR", "LANG", "LC_ALL" })
            if (Environment.GetEnvironmentVariable(name) is { } value) info.Environment[name] = value;
        foreach (string name in new[] { "TMP", "TEMP", "TMPDIR" }) info.Environment[name] = directory;
        info.Environment["PIP_CONFIG_FILE"] = OperatingSystem.IsWindows() ? "nul" : "/dev/null";
        using var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start()) throw Fault("无法启动 MCP Python 运行时。", 409);
        }
        catch (System.ComponentModel.Win32Exception)
        { throw Fault("无法启动 MCP Python 运行时。", 409); }

        using var drain = new CancellationTokenSource();
        var output = ReadTailAsync(process.StandardOutput, drain.Token);
        var errors = ReadTailAsync(process.StandardError, drain.Token);
        var capture = Task.WhenAll(output, errors);
        try
        {
            await Task.WhenAll(capture, process.WaitForExitAsync(ct)).WaitAsync(ct);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            { log.LogWarning(error, "Could not stop the Python process for MCP operation {Operation}.", operation); }

            drain.CancelAfter(TimeSpan.FromSeconds(3));
            try { await Task.WhenAll(capture, process.WaitForExitAsync(drain.Token)).WaitAsync(drain.Token); }
            catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException) { }
            if (ct.IsCancellationRequested)
                log.LogWarning("MCP package operation {Operation} was cancelled. Last Python output: {Output}\n{Errors}",
                    operation, output.IsCompletedSuccessfully ? output.Result : "", errors.IsCompletedSuccessfully ? errors.Result : "");
            throw;
        }
        if (process.ExitCode != 0)
        {
            log.LogWarning("MCP package operation {Operation} exited with {Code}. {Message}", operation, process.ExitCode, await errors);
            throw Fault(operation switch
            {
                "probe" => "MCP 需要 CPython 3.11 至 3.14。请检查 Gateway:Ai:Mcp:PythonExecutable。",
                "probe-pip" => "MCP Python 缺少可运行的 pip。请检查 Gateway:Ai:Mcp:PythonExecutable 指向的安装。",
                "download" => "从 PyPI 下载 Excel MCP 依赖失败。请检查网关服务访问 pypi.org 和 files.pythonhosted.org 的网络、代理设置，或导入离线包。",
                "install" => "MCP 依赖安装失败，请检查离线包的操作系统、架构和 Python 版本。",
                _ => "MCP 插件未能通过本机启动检查。"
            }, 409);
        }
        return await output;
    }

    private static async Task<string> ReadTailAsync(StreamReader reader, CancellationToken token)
    {
        const int limit = 3072;
        var tail = new StringBuilder();
        char[] buffer = new char[1024];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, token)) != 0)
            {
                tail.Append(buffer, 0, read);
                if (tail.Length > limit) tail.Remove(0, tail.Length - limit);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        return tail.ToString();
    }

    private static string[] CliArgs(string site) => ["-I", "-S", "-B", "-u", "-X", "utf8", "-c", Cli, site];

    private static string ResolveRoot(IConfiguration configuration)
    {
        if (configuration["Gateway:Ai:Mcp:Directory"]?.Trim() is { Length: > 0 } configured)
            return Path.GetFullPath(configured, AppContext.BaseDirectory);
        string history = Path.GetFullPath(configuration["Gateway:History:Directory"] ?? "Data/History", AppContext.BaseDirectory);
        return Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(history)) ?? AppContext.BaseDirectory, "Ai", "Mcp");
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    private static GatewayAiException Fault(string text, int status = 422) => new("AI_MCP_PACKAGE", text, status);
    private sealed record Installation(string Python);
}
