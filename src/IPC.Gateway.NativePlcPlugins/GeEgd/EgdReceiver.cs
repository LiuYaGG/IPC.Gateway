using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace IPC.Gateway.NativePlcPlugins.GeEgd;

internal sealed record EgdFrame(ushort Sequence, uint Status, uint Signature, DateTime? SourceUtc, bool InvalidTimestamp,
    DateTime ReceivedUtc, long ReceivedTick, byte[] Payload)
{
    internal const int MaxPayload = 1400;
}

// A consumer socket must fan out unicast on a shared port. Separate sockets using SO_REUSEADDR
// can send one exchange to an arbitrary client, especially when devices use the standard port.
internal sealed class EgdReceiver
{
    private static readonly object Gate = new();
    private static readonly Dictionary<int, EgdReceiver> Ports = [];
    private readonly Dictionary<(IPAddress Producer, uint Exchange), List<Registration>> subscribers = [];
    private readonly Dictionary<(IPAddress Group, IPAddress Interface), int> memberships = [];
    private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly int port;

    private EgdReceiver(int port)
    {
        this.port = port;
        try
        {
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            socket.Bind(new IPEndPoint(IPAddress.Any, port));
        }
        catch { socket.Dispose(); throw; }
    }

    internal sealed class Registration(EgdReceiver receiver, EgdSettings settings, int ifaceIndex,
        Action<EgdFrame> deliver, Action<Exception> fail) : IDisposable
    {
        internal EgdSettings Settings => settings;
        internal Action<EgdFrame> Deliver => deliver;
        internal Action<Exception> Fail => fail;
        internal bool Matches(IPAddress source, IPPacketInformation packet) =>
            (settings.Source == null || settings.Source.Equals(source)) &&
            (settings.Group == null ? !EgdSettings.IsMulticast(packet.Address) : settings.Group.Equals(packet.Address)) &&
            (ifaceIndex == 0 || ifaceIndex == packet.Interface);

        public void Dispose() { lock (Gate) receiver.Remove(this); }
    }

    internal static Registration Open(int port, EgdSettings settings, Action<EgdFrame> deliver, Action<Exception> fail)
    {
        int ifaceIndex = 0;
        if (settings.Interface is { } iface && !iface.Equals(IPAddress.Any))
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var props = nic.GetIPProperties();
                if (props.UnicastAddresses.Any(x => x.Address.Equals(iface)))
                {
                    ifaceIndex = props.GetIPv4Properties()?.Index ?? 0;
                    break;
                }
            }
            if (ifaceIndex == 0) throw new ArgumentException($"EGD 组播网卡 {iface} 不在本机。");
        }
        lock (Gate)
        {
            bool created = !Ports.TryGetValue(port, out var receiver);
            receiver ??= new(port);
            try
            {
                if (settings.Group is { } group)
                {
                    var local = settings.Interface ?? IPAddress.Any;
                    int current = receiver.memberships.GetValueOrDefault((group, local));
                    if (current == 0)
                        receiver.socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(group, local));
                    receiver.memberships[(group, local)] = current + 1;
                }
                var reg = new Registration(receiver, settings, ifaceIndex, deliver, fail);
                var key = (settings.Producer, settings.Exchange);
                if (!receiver.subscribers.TryGetValue(key, out var matches)) receiver.subscribers[key] = matches = [];
                matches.Add(reg);
                if (created)
                {
                    Ports.Add(port, receiver);
                    _ = Task.Run(receiver.ListenAsync);
                }
                return reg;
            }
            catch
            {
                if (created) receiver.socket.Dispose();
                throw;
            }
        }
    }

    private void Remove(Registration registration)
    {
        var settings = registration.Settings;
        var key = (settings.Producer, settings.Exchange);
        if (!subscribers.TryGetValue(key, out var matches) || !matches.Remove(registration)) return;
        if (matches.Count == 0) subscribers.Remove(key);
        if (settings.Group is { } group)
        {
            var membership = (Group: group, Interface: settings.Interface ?? IPAddress.Any);
            if (--memberships[membership] == 0)
            {
                memberships.Remove(membership);
                try { socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.DropMembership, new MulticastOption(membership.Group, membership.Interface)); }
                catch (SocketException) { /* The NIC may have been disconnected. */ }
            }
        }
        if (subscribers.Count == 0)
        {
            Ports.Remove(port);
            socket.Dispose();
        }
    }

    private async Task ListenAsync()
    {
        // A larger receiving buffer also allows oversized datagrams to be discarded on Windows
        // without terminating the listener with WSAEMSGSIZE.
        byte[] buffer = new byte[65535];
        EndPoint anySender = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (true)
            {
                var packet = await socket.ReceiveMessageFromAsync(buffer.AsMemory(), SocketFlags.None, anySender).ConfigureAwait(false);
                if (packet.ReceivedBytes is < 32 or > (32 + EgdFrame.MaxPayload) || buffer[0] != 13 || buffer[1] != 1) continue;
                var producer = new IPAddress(buffer.AsSpan(4, 4));
                var exchange = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(8));
                Registration[] targets;
                lock (Gate)
                {
                    if (!subscribers.TryGetValue((producer, exchange), out var possible)) continue;
                    var from = ((IPEndPoint)packet.RemoteEndPoint).Address;
                    targets = possible.Where(item => item.Matches(from, packet.PacketInformation)).ToArray();
                }
                if (targets.Length == 0) continue;
                uint seconds = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(12));
                uint nanos = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(16));
                bool invalidTime = seconds != 0 && nanos >= 1_000_000_000;
                DateTime? source = seconds == 0 || invalidTime ? null : DateTime.UnixEpoch.AddSeconds(seconds).AddTicks(nanos / 100);
                var frame = new EgdFrame(BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(2)),
                    BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(20)), BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(24)),
                    source, invalidTime, DateTime.UtcNow, Environment.TickCount64, buffer.AsSpan(32, packet.ReceivedBytes - 32).ToArray());
                foreach (var target in targets) target.Deliver(frame);
            }
        }
        catch (Exception error) when (error is ObjectDisposedException or SocketException)
        {
            Registration[] affected;
            lock (Gate)
            {
                affected = subscribers.Values.SelectMany(list => list).ToArray();
                subscribers.Clear();
                memberships.Clear();
                if (Ports.TryGetValue(port, out var current) && current == this) Ports.Remove(port);
                socket.Dispose();
            }
            foreach (var reg in affected) reg.Fail(error);
        }
    }
}
