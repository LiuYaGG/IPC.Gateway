using System.Net;
using System.Net.Sockets;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiPluginStore
{
    private const int MaxRedirects = 5;

    public async Task<AiInstalledPlugin> DownloadAsync(string url, string sha256, CancellationToken token)
    {
        VerifySha256(sha256);
        if (url?.Trim() is not { Length: > 0 and <= 4096 } address || !Uri.TryCreate(address, UriKind.Absolute, out var destination))
            throw Invalid("请填写有效的 HTTPS 插件 ZIP 下载地址。");

        string[] allowedOrigins = configuration.GetSection("Gateway:Ai:PluginDownloadOrigins").GetChildren()
            .Select(item => item.Value ?? "").Where(item => item.Length > 0).ToArray();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            MaxResponseHeadersLength = 32,
            ConnectCallback = (context, signal) => ConnectPublicAsync(context.DnsEndPoint, signal)
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

        try
        {
            for (int redirects = 0; ; redirects++)
            {
                ValidateDownloadUri(destination, allowedOrigins);
                using var response = await client.GetAsync(destination, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (redirects >= MaxRedirects || response.Headers.Location is not { } location ||
                        !Uri.TryCreate(destination, location, out var next))
                        throw Invalid("插件下载地址跳转过多或无效。", 502);
                    destination = next;
                    continue;
                }
                if (!response.IsSuccessStatusCode) throw Invalid($"插件下载服务返回 HTTP {(int)response.StatusCode}。", 502);
                if (response.Content.Headers.ContentLength > MaxPackageBytes) throw Invalid("插件 ZIP 超过 128 MiB。", 413);
                await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
                return await InstallAsync(input, sha256, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw Invalid("下载或安装插件超时。", 504); }
        catch (HttpRequestException)
        { throw Invalid("无法下载插件，请检查公网 HTTPS 地址、域名和服务器证书。", 502); }
    }

    private static void ValidateDownloadUri(Uri uri, string[] allowedOrigins)
    {
        string origin = uri.GetLeftPart(UriPartial.Authority);
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Fragment.Length != 0 || uri.AbsoluteUri.Length > 8192 ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            IPAddress.TryParse(uri.IdnHost, out var literal) && !GatewayAiTransport.AllowsAddress(literal, "cloud") ||
            allowedOrigins.Length > 0 && !allowedOrigins.Any(item =>
                item.Trim().TrimEnd('/').Equals(origin, StringComparison.OrdinalIgnoreCase)))
            throw Invalid("插件下载仅支持允许来源的公网 HTTPS 地址。");
    }

    private static async ValueTask<Stream> ConnectPublicAsync(DnsEndPoint endpoint, CancellationToken token)
    {
        var addresses = IPAddress.TryParse(endpoint.Host, out var literal) ? [literal] :
            await Dns.GetHostAddressesAsync(endpoint.Host, token);
        foreach (var address in addresses)
        {
            if (!GatewayAiTransport.AllowsAddress(address, "cloud")) continue;
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                // Connect to the checked IP directly. TLS still validates the original URL hostname.
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
                token.ThrowIfCancellationRequested();
            }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("No public address is reachable for this plugin download.");
    }
}
