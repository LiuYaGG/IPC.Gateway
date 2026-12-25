using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace IPC.Gateway.WebHost.HighAvailability;

/// <summary>Only for retiring an already-final standalone grant. Never authorizes a takeover.</summary>
internal static class HaDetachPeerProbe
{
    private enum Outcome { Unreachable, Responded, Inconclusive }
    private sealed record LanSource(IPAddress Address, int Index);

    internal static async Task RequireIsolationAsync(HaMember[] peers, string nodeId, ILogger logger, CancellationToken ct)
    {
        var other = nodeId == "A" ? "B" : "A";
        var member = peers.FirstOrDefault(p => p.NodeId == other);
        if (nodeId is not ("A" or "B") || peers.Length != 2 || member == null || !peers.Any(p => p.NodeId == "C") ||
            !Origin(member.ClientUrl, true, out var client) || !Origin(member.PeerUrl, true, out var raft) ||
            !Origin(member.GatewayUrl, false, out var web) || client == raft)
            throw new HaManagementError(409, "HA_DETACH_PEER_CONFIG", "另一台网关的登记地址不完整或不一致。");

        var results = await Task.WhenAll(new[] { web, client, raft }.Select(url => ProbeAsync(url, logger, ct)));
        ct.ThrowIfCancellationRequested();
        if (results.Contains(Outcome.Responded))
            throw new HaManagementError(409, "HA_DETACH_PEER_ONLINE", "对端的网关或仲裁服务有响应，请先将对端停机并隔离。");
        if (results.Contains(Outcome.Inconclusive))
            throw new HaManagementError(409, "HA_DETACH_PEER_UNKNOWN", "无法确认对端是否在线，请检查代理或 TUN 设置及局域网连接。");
    }

    private static bool Origin(string? raw, bool secure, out Uri uri) =>
        Uri.TryCreate(raw, UriKind.Absolute, out uri!) && uri.Port > 0 && uri.AbsolutePath == "/" &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        (uri.Scheme == "https" || !secure && uri.Scheme == "http");

    private static async Task<Outcome> ProbeAsync(Uri uri, ILogger logger, CancellationToken ct)
    {
        try
        {
            using var socket = new TcpClient();
            if (!await ConnectAsync(socket, uri, ct)) return Outcome.Unreachable;
            // A transparent TUN can acknowledge SYN locally before ever contacting the remote host.
            // Only double-check an off-subnet tunnel when a unique directly attached LAN also exists.
            if (socket.Client.LocalEndPoint is not IPEndPoint local ||
                FindDirectSource(uri, local.Address) is not { } lan)
                return Outcome.Responded;

            var direct = ProbeLanAsync(uri, lan, ct);
            var tunnel = ProbeResponseAsync(socket.Client, uri, ct);
            await Task.WhenAll(direct, tunnel);
            ct.ThrowIfCancellationRequested();
            logger.LogInformation("HA detach {Host}:{Port}: tunnel via {Source} {Tunnel}, direct via {Lan} {Direct}",
                uri.Host, uri.Port, local.Address, tunnel.Result, lan.Address, direct.Result);
            return direct.Result == Outcome.Responded ? Outcome.Responded : tunnel.Result;
        }
        catch (Exception ex) when (ex is SocketException or NetworkInformationException or IOException
            or AuthenticationException or NotSupportedException or UnauthorizedAccessException)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogWarning("HA detach could not verify {Host}:{Port}: {Error}", uri.Host, uri.Port, ex.GetType().Name);
            return Outcome.Inconclusive;
        }
    }

    private static LanSource? FindDirectSource(Uri uri, IPAddress source)
    {
        if (!OperatingSystem.IsWindows() || uri.HostNameType != UriHostNameType.IPv4) return null;
        var target = IPAddress.Parse(uri.Host);
        var ip = target.GetAddressBytes();
        if (!(ip[0] == 10 || ip[0] == 172 && ip[1] is >= 16 and <= 31 || ip[0] == 192 && ip[1] == 168))
            return null;
        if (source.IsIPv4MappedToIPv6) source = source.MapToIPv4();
        bool tunnel = false;
        LanSource? result = null;
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.Supports(NetworkInterfaceComponent.IPv4))
                continue;
            var properties = adapter.GetIPProperties();
            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                bool isTunnel = adapter.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp ||
                    adapter.Description.Contains("Tunnel", StringComparison.OrdinalIgnoreCase) ||
                    adapter.Description.Contains("Wintun", StringComparison.OrdinalIgnoreCase);
                if (source.Equals(unicast.Address)) tunnel = isTunnel;
                if (unicast.PrefixLength is <= 0 or >= 32) continue;
                var mask = unicast.IPv4Mask.GetAddressBytes();
                var address = unicast.Address.GetAddressBytes();
                if (Enumerable.Range(0, 4).Any(i => ((ip[i] ^ address[i]) & mask[i]) != 0)) continue;
                if (isTunnel || result != null || source.Equals(unicast.Address) || target.Equals(unicast.Address) ||
                    unicast.DuplicateAddressDetectionState != DuplicateAddressDetectionState.Preferred) return null;
                result = new(unicast.Address, properties.GetIPv4Properties().Index);
            }
        }
        return tunnel ? result : null;
    }

    private static async Task<Outcome> ProbeLanAsync(Uri uri, LanSource lan, CancellationToken ct)
    {
        // Winsock IP_UNICAST_IF takes the interface index in network byte order. This applies
        // only to the new socket, never to gateway traffic or the machine's routing table.
        const SocketOptionName unicastInterface = (SocketOptionName)31;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var direct = new TcpClient(AddressFamily.InterNetwork);
            direct.Client.SetSocketOption(SocketOptionLevel.IP, unicastInterface, IPAddress.HostToNetworkOrder(lan.Index));
            direct.Client.Bind(new IPEndPoint(lan.Address, 0));
            if (await ConnectAsync(direct, uri, ct)) return Outcome.Responded;
        }
        return Outcome.Unreachable;
    }

    private static async Task<bool> ConnectAsync(TcpClient socket, Uri uri, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(1250));
        try { await socket.ConnectAsync(uri.IdnHost, uri.Port, deadline.Token); return true; }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionRefused or SocketError.TimedOut
            or SocketError.HostUnreachable or SocketError.NetworkUnreachable) { return false; }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested) { return false; }
    }

    // Even a partial TLS record is a response. A reset after those bytes must not
    // be treated like an empty tunnel which never reached a listening service.
    private sealed class ResponseStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        internal bool Received { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = await base.ReadAsync(buffer, cancellationToken);
            if (count > 0) Received = true;
            return count;
        }
    }

    private static async Task<Outcome> ProbeResponseAsync(Socket socket, Uri uri, CancellationToken ct)
    {
        using var stream = new ResponseStream(socket);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        bool certificateSeen = false;
        try
        {
            if (uri.Scheme == "http")
            {
                var request = Encoding.ASCII.GetBytes($"GET /health/ha-node HTTP/1.1\r\nHost: {uri.Authority}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(request, deadline.Token);
                return await stream.ReadAsync(new byte[1], deadline.Token) > 0 ? Outcome.Responded : Outcome.Unreachable;
            }

            // Any server certificate blocks retirement, even an expired or unexpected one.
            // Abort the handshake without sending client credentials or Raft traffic.
            using var tls = new SslStream(stream, true, (_, certificate, _, _) =>
            {
                certificateSeen = certificate != null;
                return false;
            });
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = uri.IdnHost }, deadline.Token);
            return Outcome.Responded;
        }
        catch (Exception ex) when ((stream.Received || certificateSeen) &&
            ex is AuthenticationException or IOException or OperationCanceledException) { return Outcome.Responded; }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested) { return Outcome.Unreachable; }
        catch (IOException ex) when (ex.InnerException is null or SocketException { SocketErrorCode:
            SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.TimedOut }) { return Outcome.Unreachable; }
    }
}
