using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IPC.Gateway.NativePlcPlugins.Factory;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Invt;

public sealed class InvtGoodriveInputDriver() : FactoryTelemetryDriver("native.invt-gd350-input", "INVT Goodrive350 EC-TX510 T→O multicast monitor", 2222)
{
    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var p = base.GetConnectionParameters();
        p[0].Label = "变频器源 IPv4"; p[1].Label = "本地 UDP 监听端口";
        p[2].Options = ["Udp"]; p[2].DefaultValue = "Udp";
        p.Add(new() { Key = "driverOptions.group", Label = "T→O 组播 IPv4", Required = true, ParameterType = "text" });
        p.Add(new() { Key = "driverOptions.nic", Label = "本地组播网卡 IPv4", ParameterType = "text", DefaultValue = "0.0.0.0" });
        p.Add(new() { Key = "driverOptions.connectionId", Label = "T→O 连接 ID（十进制或 0x 开头）", Required = true, ParameterType = "text" });
        p.Add(new() { Key = "driverOptions.inputAssembly", Label = "GD350 输入 Assembly", ParameterType = "select", Options = ["70", "71", "72", "73", "74", "75", "76", "77"], DefaultValue = "70" });
        p.Add(new() { Key = "driverOptions.runIdle", Label = "带 32 位 Run/Idle 头", ParameterType = "switch", DefaultValue = "false" });
        return p;
    }
    public override IPlcClient CreateClient(PlcConnectionOptions options) => new InvtMonitor(this, options);
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => new Dictionary<PlcDataType, string>
    {
        [PlcDataType.Bool] = "Fault",
        [PlcDataType.Int16] = "ActualSpeed",
        [PlcDataType.UInt16] = "StatusWord"
    };
    internal static string Option(PlcConnectionOptions o, string key, string fallback)
    {
        if (string.IsNullOrWhiteSpace(o.DriverOptionsJson)) return fallback;
        using var d = JsonDocument.Parse(o.DriverOptionsJson);
        return d.RootElement.TryGetProperty(key, out var field) ? field.ToString() : fallback;
    }
    internal static int Assembly(PlcConnectionOptions o) => int.TryParse(Option(o, "inputAssembly", "70"), NumberStyles.None, CultureInfo.InvariantCulture, out int a) && a is >= 70 and <= 77 ? a : throw new ArgumentException("GD350 支持输入 Assembly 70–77。");
    internal static int ImageLength(int a) => a <= 71 ? 4 : a <= 73 ? 6 : 24;
    internal static (int Word, int Bit) Parse(string a, PlcDataType t, int assembly)
    {
        if (a == "StatusWord" && t == PlcDataType.UInt16) return (0, -1);
        if (a == "ActualSpeed" && t == PlcDataType.Int16) return (1, -1);
        if (a == "ActualTorque" && t == PlcDataType.Int16 && assembly is 72 or 73 or 76 or 77) return (2, -1);
        if (a.StartsWith("PZD", StringComparison.Ordinal) && assembly >= 74 && t is PlcDataType.Int16 or PlcDataType.UInt16 &&
            int.TryParse(a.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index is >= 4 and <= 12) return (index - 1, -1);
        int bit = a switch { "Fault" => 0, "Overload" => 1, "RunningForward" => 2, "RunningReverse" => 3, "NotReady" => 4, "RemoteControl" => 5, "RemoteReference" => 6, "AtReference" => 7, _ => -1 };
        if (t == PlcDataType.Bool && bit >= 0 && (bit is 0 or 2 || (assembly & 1) != 0)) return (0, bit);
        throw new PlcTagException("所选 GD350 输入 Assembly 未提供该字段或类型。");
    }
    internal static object DecodeImage(string address, PlcDataType type, int assembly, ReadOnlySpan<byte> image)
    {
        var (word, bit) = Parse(address, type, assembly);
        var span = image[(word * 2)..];
        if (bit >= 0) return (BinaryPrimitives.ReadUInt16LittleEndian(span) & (1u << bit)) != 0;
        return type == PlcDataType.Int16 ? (object)BinaryPrimitives.ReadInt16LittleEndian(span) : BinaryPrimitives.ReadUInt16LittleEndian(span);
    }
    public override PlcTagValidationResult ValidateTag(PlcConnectionOptions o, string a, PlcDataType t, int n, int offset)
    {
        try
        {
            if (string.IsNullOrEmpty(a) || n != 1 || offset != 0) throw new PlcTagException("GD350 字段为单值。");
            Parse(a, t, Assembly(o)); return PlcTagValidationResult.Valid(a);
        }
        catch (Exception e) when (e is PlcTagException or ArgumentException or JsonException) { return PlcTagValidationResult.Invalid(a, e.Message); }
    }
}
internal sealed class InvtMonitor(InvtGoodriveInputDriver driver, PlcConnectionOptions options) : FactoryTelemetryClient(driver, options)
{
    private sealed record Sample(byte[] Image, long Tick, DateTime Time, uint Sequence);
    private sealed class Feed { internal volatile Sample? Latest; internal volatile Exception? Failure; }
    private readonly SemaphoreSlim lifecycle = new(1);
    private UdpClient? socket;
    private volatile Feed feed = new();
    private int assembly;
    public override bool IsConnected => feed is { Failure: null, Latest: { } s } && Stopwatch.GetElapsedTime(s.Tick).TotalMilliseconds <= TimeoutMs;
    public override async ValueTask ConnectAsync(CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            if (IsConnected) return;
            Close();
            var source = Ipv4(Options.Host);
            var group = Ipv4(InvtGoodriveInputDriver.Option(Options, "group", ""));
            var nic = Ipv4(InvtGoodriveInputDriver.Option(Options, "nic", "0.0.0.0"));
            string id = InvtGoodriveInputDriver.Option(Options, "connectionId", "");
            bool hex = id.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            if (Options.Transport != NetworkTransport.Udp || group.GetAddressBytes()[0] is < 224 or > 239 ||
               !uint.TryParse(hex ? id.AsSpan(2) : id, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out uint cid) || cid == 0)
                throw new ArgumentException("请填写现场 IPv4 组播组和非零 T→O 连接 ID，并选用 UDP。");
            assembly = InvtGoodriveInputDriver.Assembly(Options);
            bool runIdle = bool.Parse(InvtGoodriveInputDriver.Option(Options, "runIdle", "false"));
            socket = new UdpClient(AddressFamily.InterNetwork);
            socket.ExclusiveAddressUse = false;
            socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            socket.Client.Bind(new IPEndPoint(IPAddress.Any, Options.Port));
            socket.JoinMulticastGroup(group, nic);
            var current = new Feed(); feed = current;
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Pump(socket.Client, current, first, source, group, cid, runIdle, InvtGoodriveInputDriver.ImageLength(assembly));
            await first.Task.WaitAsync(TimeSpan.FromMilliseconds(TimeoutMs), ct);
        }
        catch { Close(); throw; }
        finally { lifecycle.Release(); }
    }
    private static IPAddress Ipv4(string s) => IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork ? ip : throw new ArgumentException("需要有效的 IPv4 地址。");
    private void Close() { socket?.Dispose(); socket = null; feed = new(); }
    public override async ValueTask DisconnectAsync(CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try { Close(); } finally { lifecycle.Release(); }
    }
    internal static bool TryExtract(ReadOnlySpan<byte> p, uint cid, bool runIdle, int size, out uint seq, out byte[] image)
    {
        image = []; seq = 0;
        int data = runIdle ? 24 : 20;
        if (p.Length != data + size || BinaryPrimitives.ReadUInt16LittleEndian(p) != 2 || BinaryPrimitives.ReadUInt16LittleEndian(p[2..]) != 0x8002 ||
           BinaryPrimitives.ReadUInt16LittleEndian(p[4..]) != 8 || BinaryPrimitives.ReadUInt32LittleEndian(p[6..]) != cid ||
           BinaryPrimitives.ReadUInt16LittleEndian(p[14..]) != 0xb1 || BinaryPrimitives.ReadUInt16LittleEndian(p[16..]) != p.Length - 18 ||
           runIdle && (BinaryPrimitives.ReadUInt32LittleEndian(p[20..]) & 1) == 0) return false;
        seq = BinaryPrimitives.ReadUInt32LittleEndian(p[10..]);
        image = p[data..].ToArray(); return true;
    }
    private static async Task Pump(Socket socket, Feed current, TaskCompletionSource first, IPAddress source, IPAddress group, uint cid, bool runIdle, int size)
    {
        byte[] buffer = new byte[2048]; EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (true)
            {
                var reply = await socket.ReceiveMessageFromAsync(buffer.AsMemory(), SocketFlags.None, remote);
                if (reply.SocketFlags.HasFlag(SocketFlags.Truncated) || !((IPEndPoint)reply.RemoteEndPoint).Address.Equals(source) ||
                   !reply.PacketInformation.Address.Equals(group) || !TryExtract(buffer.AsSpan(0, reply.ReceivedBytes), cid, runIdle, size, out var seq, out var value)) continue;
                if (current.Latest is { } last && unchecked((int)(seq - last.Sequence)) <= 0) continue;
                current.Latest = new(value, Stopwatch.GetTimestamp(), DateTime.UtcNow, seq);
                first.TrySetResult();
            }
        }
        catch (Exception e) { current.Failure = e; first.TrySetException(e); }
    }
    public override ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var current = feed;
        if (current.Failure != null || current.Latest is not { } sample || Stopwatch.GetElapsedTime(sample.Tick).TotalMilliseconds > TimeoutMs)
            throw new IOException("GD350 组播输入连接超时或已关闭。", current.Failure);
        var result = new List<PlcBatchReadResult>(requests.Count);
        foreach (var r in requests)
        {
            var validation = driver.ValidateTag(Options, r.Address, r.DataType, r.ElementCount, r.ElementOffset);
            if (!validation.IsValid) { result.Add(PlcBatchReadResult.FromFailure(r, validation.ErrorMessage, PlcReadFailureScope.Tag)); continue; }
            object value = InvtGoodriveInputDriver.DecodeImage(r.Address, r.DataType, assembly, sample.Image);
            result.Add(PlcBatchReadResult.FromSuccess(r, new(0, r.DataType.ToString(), value) { SourceTimestampUtc = sample.Time }));
        }
        return ValueTask.FromResult<IList<PlcBatchReadResult>>(result);
    }
}
