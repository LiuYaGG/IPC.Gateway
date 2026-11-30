using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Robots;

public sealed class KukaEkiDriver() : RobotDriver("native.kuka-ethernetkrl", "KUKA EthernetKRL XML (TCP)", 54600, NetworkTransport.Tcp, snapshots: true)
{
    public override IPlcClient CreateClient(PlcConnectionOptions o) => new KukaEkiSession(o, this);
    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var p = base.GetConnectionParameters();
        p.Add(new() { Key = "driverOptions.ekiRoot", Label = "EKI 周期报文根元素", ParameterType = "text", DefaultValue = "Robot" });
        return p;
    }
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => new Dictionary<PlcDataType, string>
    {
        [PlcDataType.String] = "Robot/Job",
        [PlcDataType.Bool] = "Robot/Ready",
        [PlcDataType.Int32] = "Robot/PartCount",
        [PlcDataType.Double] = "Robot/Pose/@X",
        [PlcDataType.Float] = "Robot/Temperature"
    };
    internal static bool IsName(string s) => s.Length is > 0 and <= 64 && (char.IsAsciiLetter(s[0]) || s[0] == '_') &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');
    internal override void Check(PlcConnectionOptions o, string a, PlcDataType t, int n, int offset)
    {
        var path = a.Split('/');
        if (n != 1 || offset != 0 || path.Length is < 2 or > 32 || path[0] != Option(o, "ekiRoot", "Robot") ||
            !path.SkipLast(1).All(IsName) || !IsName(path[^1].StartsWith('@') ? path[^1][1..] : path[^1]) ||
            !GetTagAddressExamples().ContainsKey(t)) throw new PlcTagException("EKI 地址应为根元素/子元素或根元素/子元素/@属性。");
    }
}
internal sealed class KukaEkiSession(PlcConnectionOptions o, KukaEkiDriver driver) : RobotSnapshotSession<XElement>(o, driver)
{
    private sealed class Feed
    {
        internal volatile XElement? Root;
        internal volatile Exception? Failure;
        internal long Arrival;
    }
    private Feed feed = new();
    private TcpClient? socket;
    protected override async ValueTask Open(CancellationToken ct)
    {
        var name = RobotDriver.Option(Options, "ekiRoot", "Robot");
        if (!KukaEkiDriver.IsName(name)) throw new ArgumentException("Invalid EKI XML root.");
        socket = await OpenTcp(Options, ct);
        var stream = socket.GetStream();
        var current = new Feed();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Consume(stream, current, name, first);
        await first.Task.WaitAsync(ct);
        feed = current;
    }
    protected override void Close() { socket?.Dispose(); socket = null; }
    private static async Task Consume(NetworkStream stream, Feed current, string rootName, TaskCompletionSource first)
    {
        byte[] suffix = Encoding.ASCII.GetBytes("</" + rootName + ">");
        byte[] buffer = new byte[4096];
        using var raw = new MemoryStream();
        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer);
                if (read == 0) throw new EndOfStreamException();
                for (int i = 0; i < read; i++)
                {
                    if (raw.Length == 0 && buffer[i] is 9 or 10 or 13 or 32) continue;
                    raw.WriteByte(buffer[i]);
                    if (raw.Length > 262144) throw new InvalidDataException("EKI XML exceeds 256 KiB.");
                    if (buffer[i] != '>' || !raw.GetBuffer().AsSpan(0, (int)raw.Length).EndsWith(suffix)) continue;
                    raw.Position = 0;
                    using var reader = XmlReader.Create(raw, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 262144 });
                    var xml = XElement.Load(reader);
                    if (xml.Name != rootName) throw new InvalidDataException("Unexpected EKI XML root.");
                    current.Root = xml;
                    Interlocked.Exchange(ref current.Arrival, Stopwatch.GetTimestamp());
                    first.TrySetResult();
                    raw.SetLength(0);
                }
            }
        }
        catch (Exception e) { current.Failure = e; first.TrySetException(new IOException("Cannot receive EKI cyclic XML.", e)); }
    }
    protected override XElement Capture()
    {
        if (feed.Failure is { } error) throw new IOException("EKI stream ended.", error);
        if (Stopwatch.GetElapsedTime(Interlocked.Read(ref feed.Arrival)).TotalMilliseconds > Options.TimeoutMilliseconds)
            throw new IOException("EKI cyclic snapshot timed out.");
        return feed.Root!;
    }
    protected override object Decode(XElement node, string a, PlcDataType t, int count, int offset)
    {
        string[] p = a.Split('/');
        foreach (var part in p.Skip(1))
        {
            if (part.StartsWith('@'))
                return ParseScalar((string?)node.Attribute(part[1..]) ?? throw new PlcTagException("EKI 快照中无此属性。"), t);
            node = node.Element(part) ?? throw new PlcTagException("EKI 快照中无此元素。");
        }
        if (node.HasElements) throw new PlcTagException("EKI 地址需指定叶节点。");
        return ParseScalar(node.Value, t);
    }
}
