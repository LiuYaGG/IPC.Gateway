using System.Net;
using System.Net.Sockets;

namespace IPC.Gateway.WebHost;

internal static class GatewayAiTransport
{
    public static Uri ParseEndpoint(string? value, string scope)
    {
        if (value is null || value.Length > 512 || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out Uri? endpoint) ||
            endpoint.Scheme is not ("http" or "https") || endpoint.HostNameType == UriHostNameType.Unknown ||
            endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
            scope == "cloud" && endpoint.Scheme != "https" ||
            IPAddress.TryParse(endpoint.IdnHost, out var address) && !AllowsAddress(address, scope))
            throw GatewayAiConfig.Invalid("请填写有效的模型服务地址。云端连接需要 HTTPS，内网连接需要内网地址。");
        return endpoint;
    }

    public static bool IsVertexHost(string host) => host.Equals("aiplatform.googleapis.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("-aiplatform.googleapis.com", StringComparison.OrdinalIgnoreCase);
    public static bool IsBedrockHost(string host) => host.StartsWith("bedrock-runtime.", StringComparison.OrdinalIgnoreCase) &&
        (host.EndsWith(".amazonaws.com", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".amazonaws.com.cn", StringComparison.OrdinalIgnoreCase));

    public static HttpClient Create(AiProviderSetting provider)
    {
        Uri endpoint = ParseEndpoint(provider.Endpoint, provider.Scope);
        bool oauth = provider.Scope == "cloud" && provider.Protocol == "vertex-gemini" && provider.AuthType == "google-oauth";
        var sockets = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            ConnectCallback = (context, token) => ConnectAsync(context.DnsEndPoint, provider.Scope, token)
        };
        return new HttpClient(new DestinationGuard(endpoint, oauth, sockets))
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 4 * 1024 * 1024
        };
    }

    private sealed class DestinationGuard(Uri endpoint, bool oauth, HttpMessageHandler handler) : DelegatingHandler(handler)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var destination = request.RequestUri;
            bool primary = destination is not null && destination.Scheme == endpoint.Scheme &&
                destination.Port == endpoint.Port && destination.IdnHost.Equals(endpoint.IdnHost, StringComparison.OrdinalIgnoreCase);
            bool googleToken = oauth && destination is not null && destination.Scheme == "https" && destination.Port == 443 &&
                destination.IdnHost.Equals("oauth2.googleapis.com", StringComparison.OrdinalIgnoreCase) && destination.AbsolutePath == "/token";
            if ((!primary && !googleToken) || destination!.UserInfo.Length > 0)
                throw new HttpRequestException("Model endpoint is outside the configured destination.");
            return base.SendAsync(request, token);
        }
    }

    private static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, string scope, CancellationToken token)
    {
        var addresses = IPAddress.TryParse(endpoint.Host, out var literal) ? [literal] :
            await Dns.GetHostAddressesAsync(endpoint.Host, token).ConfigureAwait(false);
        bool allowed = false;
        foreach (var address in addresses)
        {
            if (!AllowsAddress(address, scope)) continue;
            allowed = true;
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
                token.ThrowIfCancellationRequested();
            }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException(allowed ? "Model endpoint is unreachable." : "Model endpoint is outside the selected network.");
    }

    internal static bool AllowsAddress(IPAddress address, string scope)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        bool loopback = IPAddress.IsLoopback(address);
        if (bytes.Length == 16)
        {
            bool privateV6 = (bytes[0] & 0xfe) == 0xfc;
            if (scope == "local") return loopback || privateV6;
            // Require global-unicast space and reject transition, documentation and special protocol ranges.
            return !loopback && (bytes[0] & 0xe0) == 0x20 &&
                !(bytes[0] == 0x20 && bytes[1] == 0x01 && (bytes[2] < 2 || bytes[2] == 0x0d && bytes[3] == 0xb8)) &&
                !(bytes[0] == 0x20 && bytes[1] == 0x02);
        }
        int first = bytes[0], second = bytes[1];
        bool privateV4 = first == 10 || first == 172 && second is >= 16 and <= 31 || first == 192 && second == 168;
        if (scope == "local") return loopback || privateV4;
        return !loopback && !privateV4 && first is > 0 and < 224 &&
            !(first == 169 && second == 254) && !(first == 100 && second is >= 64 and <= 127) &&
            !(first == 192 && second == 0) && !(first == 192 && second == 88 && bytes[2] == 99) &&
            !(first == 198 && second is 18 or 19) && !(first == 198 && second == 51 && bytes[2] == 100) &&
            !(first == 203 && second == 0 && bytes[2] == 113);
    }
}
