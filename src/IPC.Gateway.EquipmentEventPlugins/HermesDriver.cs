using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.EquipmentEventPlugins;

public sealed class HermesDriver() : EquipmentDriver("equipment.hermes-supervisory", "IPC-HERMES-9852 / Supervisory", 1248)
{
    public override IPlcClient CreateClient(PlcConnectionOptions options) => new HermesClient(options, this);
    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var list = base.GetConnectionParameters();
        list[1].Label = "设备垂直监控端口";
        list.Add(new() { Key = "driverOptions.systemId", Label = "监控系统 ID", ParameterType = "text", DefaultValue = "IPC-Gateway", Required = true });
        return list;
    }
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => Enum.GetValues<PlcDataType>().Where(Supported)
        .ToDictionary(x => x, x => x == PlcDataType.String ? "BoardArrived#/BoardId" : "BoardArrived#/UpstreamLaneId");
    protected override bool ValidAddress(string value, PlcDataType type)
    {
        var (name, pointer) = EventClient.Split(value);
        return name is "BoardArrived" or "BoardDeparted" or "Notification" or "SupervisoryServiceDescription" &&
            (pointer.Length == 0 ? type == PlcDataType.String : pointer.StartsWith('/'));
    }
}

internal sealed class HermesClient(PlcConnectionOptions options, HermesDriver driver) : EventClient(options, driver)
{
    protected override string InitialEventName => "SupervisoryServiceDescription";
    private TcpClient? tcp;
    private CancellationTokenSource? lifetime;
    private Task? receiveTask;
    public override bool IsConnected => tcp?.Connected == true && receiveTask is { IsCompleted: false };
    public override async ValueTask ConnectAsync(CancellationToken token)
    {
        if (IsConnected) return;
        await DisconnectAsync(token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeoutMs);
        try
        {
            tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(Options.Host, Options.Port, deadline.Token);
            var stream = tcp.GetStream();
            var frames = new HermesReader(stream);
            var handshake = new XElement("SupervisoryServiceDescription", new XAttribute("SystemId", Option("systemId", "IPC-Gateway")),
                new XAttribute("Version", "1.5"), new XElement("SupportedFeatures", new XElement("FeatureBoardTracking")));
            await SendAsync(stream, handshake, deadline.Token);
            XElement peer = await frames.NextAsync(deadline.Token);
            if (peer.Name != "SupervisoryServiceDescription" || peer.Element("SupportedFeatures")?.Element("FeatureBoardTracking") == null)
                throw new InvalidDataException("设备未在此端口协商 Hermes 垂直通道板件追踪。");
            await PostAsync(peer.Name.LocalName, new(JsonSerializer.SerializeToElement(ToObject(peer)), DateTime.UtcNow));
            lifetime = new CancellationTokenSource();
            receiveTask = RunAsync(stream, frames, lifetime.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { await DisconnectAsync(default); throw new TimeoutException("Hermes 握手超时。"); }
        catch { await DisconnectAsync(default); throw; }
    }
    private static ValueTask SendAsync(NetworkStream stream, XElement body, CancellationToken token)
    {
        string frame = new XElement("Hermes", body).ToString(SaveOptions.DisableFormatting);
        return stream.WriteAsync(Encoding.UTF8.GetBytes(frame), token);
    }
    private async Task RunAsync(NetworkStream stream, HermesReader reader, CancellationToken token)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
        var heartbeat = KeepAlive();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var message = await reader.NextAsync(session.Token);
                string kind = message.Name.LocalName;
                if (kind is "BoardArrived" or "BoardDeparted" or "Notification")
                    await PostAsync(kind, new(JsonSerializer.SerializeToElement(ToObject(message)), DateTime.UtcNow));
            }
        }
        finally { session.Cancel(); try { await heartbeat; } catch (OperationCanceledException) { } }
        async Task KeepAlive()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
                while (await timer.WaitForNextTickAsync(session.Token)) await SendAsync(stream, new XElement("CheckAlive"), session.Token);
            }
            finally { session.Cancel(); }
        }
    }
    private static Dictionary<string, object> ToObject(XElement e, int depth = 0)
    {
        if (depth > 24) throw new InvalidDataException("Hermes 元素嵌套过深。");
        var result = e.Attributes().ToDictionary(x => x.Name.ToString(), x => (object)x.Value);
        foreach (var group in e.Elements().GroupBy(x => x.Name.ToString()))
            result[group.Key] = group.Select(x => ToObject(x, depth + 1)).ToArray();
        return result;
    }
    public override ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType type, int count, int offset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Validate(address, type, count, offset); return ValueTask.FromResult(ReadEvent(address, type, count, offset));
    }
    public override async ValueTask DisconnectAsync(CancellationToken token)
    {
        lifetime?.Cancel(); tcp?.Dispose();
        if (receiveTask != null) { try { await receiveTask; } catch (Exception) when (lifetime?.IsCancellationRequested == true) { } }
        lifetime?.Dispose(); lifetime = null; tcp = null; receiveTask = null; StopMonitors();
    }
    private sealed class HermesReader(NetworkStream stream)
    {
        private readonly byte[] buffer = new byte[65536];
        private int count;
        public async Task<XElement> NextAsync(CancellationToken token)
        {
            int search = 0;
            while (true)
            {
                int end = buffer.AsSpan(search, count - search).IndexOf("</Hermes>"u8);
                if (end >= 0)
                {
                    int length = search + end + 9;
                    using var input = new MemoryStream(buffer, 0, length, false);
                    // XML declarations may be present in every message, including after a CR/LF between frames.
                    while (input.Position < input.Length && buffer[(int)input.Position] is 9 or 10 or 13 or 32) input.Position++;
                    using var xml = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 65536 });
                    var root = XElement.Load(xml);
                    if (root.Name != "Hermes" || root.Elements().Take(2).Count() != 1) throw new InvalidDataException("Hermes 消息结构无效。");
                    Buffer.BlockCopy(buffer, length, buffer, 0, count - length); count -= length;
                    return root.Elements().First();
                }
                if (count == buffer.Length) throw new InvalidDataException("Hermes 报文超过 64 KiB。");
                search = Math.Max(0, count - 8);
                int got = await stream.ReadAsync(buffer.AsMemory(count), token); if (got == 0) throw new EndOfStreamException("Hermes 设备关闭连接。");
                count += got;
            }
        }
    }
}
