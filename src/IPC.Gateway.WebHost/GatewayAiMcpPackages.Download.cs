namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiMcpPackages
{
    private const long MaxPipCacheBytes = 192L * 1024 * 1024;

    private async Task DownloadWheelsAsync(string python, string stage, string wheels, string constraints, CancellationToken token)
    {
        var proxy = DownloadProxy();
        string cache = Path.Combine(Root, "pip-download-cache");
        Directory.CreateDirectory(cache);
        if (IsLink(cache)) throw Fault("MCP 下载缓存目录不可为链接。");
        string[] proxyOptions = proxy == null ? [] : ["--proxy", proxy];
        try
        {
            // Reuse PyPI responses between attempts. Each resolved wheel is staged and validated separately.
            log.LogInformation("Downloading locked Excel MCP {Version} packages from PyPI. Proxy configured: {ProxyConfigured}.",
                ExcelVersion, proxy != null);
            await RunPythonAsync(python, stage, "download",
                ["-I", "-m", "pip", "--isolated", "--disable-pip-version-check", "download", "--progress-bar", "off",
                 "--only-binary=:all:", "--no-input", "--retries", "1", "--timeout", "12", "--cache-dir", cache,
                 "--index-url", "https://pypi.org/simple", "--dest", wheels, "--constraint", constraints,
                 .. proxyOptions, ExcelId + "==" + ExcelVersion], token);
        }
        finally { PrunePipCache(cache); }
    }

    private string? DownloadProxy()
    {
        if (configuration["Gateway:Ai:Mcp:DownloadProxy"]?.Trim() is not { Length: > 0 } value) return null;
        if (value.Length > 512 || !Uri.TryCreate(value, UriKind.Absolute, out var proxy) ||
            (proxy.Scheme != Uri.UriSchemeHttp && proxy.Scheme != Uri.UriSchemeHttps) ||
            proxy.HostNameType == UriHostNameType.Unknown || proxy.Host.Length == 0 || proxy.Port <= 0 ||
            proxy.UserInfo.Length != 0 || proxy.AbsolutePath != "/" || proxy.Query.Length != 0 || proxy.Fragment.Length != 0)
            throw Fault("MCP 下载代理地址无效。请在 Gateway:Ai:Mcp:DownloadProxy 中填写不带凭据的 HTTP 或 HTTPS 代理地址。");
        return proxy.GetLeftPart(UriPartial.Authority);
    }

    private void PrunePipCache(string cache)
    {
        try
        {
            if (IsLink(cache)) return;
            var files = new DirectoryInfo(cache).EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = 10,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true
            }).ToArray();
            long size = files.Sum(file => file.Length);
            if (size <= MaxPipCacheBytes) return;
            foreach (var entry in files.GroupBy(file => file.FullName.EndsWith(".body", StringComparison.Ordinal)
                         ? file.FullName[..^5] : file.FullName).OrderBy(group => group.Max(file => file.LastWriteTimeUtc)))
            {
                foreach (var file in entry)
                {
                    long length = file.Length;
                    file.Delete();
                    size -= length;
                }
                if (size <= MaxPipCacheBytes) break;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { log.LogWarning(error, "Could not prune the MCP download cache."); }
    }
}
