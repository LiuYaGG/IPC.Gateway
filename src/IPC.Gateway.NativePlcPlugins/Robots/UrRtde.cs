using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Robots;

public sealed class UrRtdeDriver() : RobotDriver("native.ur-rtde", "Universal Robots RTDE v2", 30004, NetworkTransport.Tcp, true, snapshots: true)
{
    internal const string Defaults = "timestamp,robot_mode,actual_q,actual_TCP_pose,actual_TCP_speed,joint_temperatures,actual_digital_input_bits,actual_digital_output_bits,speed_scaling";
    public override IPlcClient CreateClient(PlcConnectionOptions o) => new RtdeSession(o, this);
    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var list = base.GetConnectionParameters();
        list.Add(new() { Key = "driverOptions.rtdeFields", Label = "RTDE 输出字段（逗号分隔）", ParameterType = "text", DefaultValue = Defaults });
        list.Add(new() { Key = "driverOptions.rtdeInputs", Label = "可写通用输入寄存器（逗号分隔）", ParameterType = "text" });
        list.Add(new() { Key = "driverOptions.rtdeHz", Label = "输出频率", Unit = "Hz", ParameterType = "number", Min = 1, Max = 125, DefaultValue = "10" });
        return list;
    }
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => new Dictionary<PlcDataType, string>
    {
        [PlcDataType.Double] = "timestamp",
        [PlcDataType.DoubleArray] = "actual_q",
        [PlcDataType.Int32] = "robot_mode",
        [PlcDataType.UInt64] = "actual_digital_input_bits",
        [PlcDataType.Bool] = "input_bit_register_64",
        [PlcDataType.UInt8] = "tool_output_mode",
        [PlcDataType.UInt32] = "robot_status_bits",
        [PlcDataType.Int32Array] = "joint_mode"
    };
    internal override void Check(PlcConnectionOptions o, string a, PlcDataType t, int n, int offset)
    {
        if (a.Length is < 1 or > 128 || a.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')) || !(GetTagAddressExamples().ContainsKey(t) || t == PlcDataType.UInt32Array) ||
            n < 1 || offset < 0 || (long)n + offset > 6 || (!PlcDataTypeHelper.IsArray(t) && n != 1))
            throw new PlcTagException("RTDE 字段或元素范围无效。");
    }
    internal static PlcDataType InputType(string s)
    {
        int split = s.LastIndexOf('_');
        if (split > 0 && int.TryParse(s.AsSpan(split + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int i))
        {
            if (s[..split] == "input_bit_register" && i is >= 64 and <= 127) return PlcDataType.Bool;
            if (s[..split] == "input_int_register" && i is >= 24 and <= 47) return PlcDataType.Int32;
            if (s[..split] == "input_double_register" && i is >= 24 and <= 47) return PlcDataType.Double;
        }
        throw new PlcTagException("RTDE 写入仅适用于控制器分配给外部客户端的通用寄存器。");
    }
}
internal sealed class RtdeSession(PlcConnectionOptions o, UrRtdeDriver driver) : RobotSnapshotSession<byte[]>(o, driver), IHaGuardedWriteClient
{
    private sealed class Feed
    {
        internal volatile byte[]? Latest;
        internal long Arrival;
        internal volatile Exception? Failure;
    }
    private sealed record Field(string Name, PlcDataType Type, int Elements, int Position, int Size);
    private Dictionary<string, Field> outputs = [];
    private readonly Dictionary<string, (byte Id, PlcDataType Type)> inputs = [];
    private readonly Dictionary<string, string> rejected = [];
    private TcpClient? tcp;
    private Feed feed = new();
    private int hz;
    private static string[] Names(string s) => s.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    protected override async ValueTask Open(CancellationToken ct)
    {
        string[] input = Names(RobotDriver.Option(Options, "rtdeInputs", ""));
        if (input.Length > 112 || input.Distinct().Count() != input.Length) throw new ArgumentException("Invalid RTDE input list.");
        foreach (string name in input) UrRtdeDriver.InputType(name);
        string[] names = Names(RobotDriver.Option(Options, "rtdeFields", UrRtdeDriver.Defaults)).Concat(input).Distinct().ToArray();
        string recipe = string.Join(',', names);
        if (recipe.Length is < 1 or > 2048 || names.Any(x => x.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_'))))
            throw new ArgumentException("Invalid RTDE field list.");
        if (!int.TryParse(RobotDriver.Option(Options, "rtdeHz", "10"), NumberStyles.None, CultureInfo.InvariantCulture, out hz) || hz is < 1 or > 125)
            throw new ArgumentException("RTDE frequency must be 1–125 Hz.");
        tcp = await OpenTcp(Options, ct);
        var stream = tcp.GetStream();
        if (!(await Control(stream, (byte)'V', [0, 2], ct)).AsSpan().SequenceEqual(new byte[] { 1 }))
            throw new InvalidDataException("Controller does not accept RTDE v2.");
        async ValueTask<byte[]> Setup(string fields)
        {
            byte[] config = new byte[8 + fields.Length];
            BinaryPrimitives.WriteDoubleBigEndian(config, hz);
            Encoding.ASCII.GetBytes(fields, config.AsSpan(8));
            var reply = await Control(stream, (byte)'O', config, ct);
            if (reply.Length < 2) throw new InvalidDataException("Truncated RTDE output recipe.");
            return reply;
        }
        rejected.Clear();
        byte[] setup = await Setup(recipe);
        string[] types = Encoding.ASCII.GetString(setup, 1, setup.Length - 1).Split(',');
        if (setup[0] == 0 && types.Length == names.Length && types.Contains("NOT_FOUND"))
        {
            foreach (var (name, type) in names.Zip(types))
                if (type == "NOT_FOUND") rejected[name] = "NOT_FOUND";
            names = names.Where(n => !rejected.ContainsKey(n)).ToArray();
            if (names.Length == 0) throw new InvalidDataException("All requested RTDE outputs are unavailable.");
            setup = await Setup(string.Join(',', names));
            types = Encoding.ASCII.GetString(setup, 1, setup.Length - 1).Split(',');
        }
        if (setup[0] == 0 || types.Length != names.Length)
            throw new InvalidDataException($"RTDE output recipe rejected: {string.Join(',', names.Zip(types, (n, t) => n + '=' + t))}");
        outputs = [];
        int pos = 1;
        for (int i = 0; i < types.Length; i++)
        {
            var (type, count, width) = Shape(types[i]);
            outputs.Add(names[i], new(names[i], type, count, pos, width));
            pos += count * width;
        }
        inputs.Clear();
        foreach (string name in input)
        {
            byte[] result = await Control(stream, (byte)'I', Encoding.ASCII.GetBytes(name), ct);
            if (result.Length < 2) throw new InvalidDataException("Truncated RTDE input setup response.");
            if (result[0] == 0) { rejected["write/" + name] = Encoding.ASCII.GetString(result, 1, result.Length - 1); continue; }
            var shape = Shape(Encoding.ASCII.GetString(result, 1, result.Length - 1));
            if (shape.Item1 != UrRtdeDriver.InputType(name)) throw new InvalidDataException($"RTDE input type mismatch: {name}.");
            inputs.Add(name, (result[0], shape.Item1));
        }
        if (!(await Control(stream, (byte)'S', [], ct)).AsSpan().SequenceEqual(new byte[] { 1 })) throw new InvalidDataException("RTDE start rejected.");
        feed = new Feed();
        byte[] first = await Receive(stream, (byte)'U', ct);
        CheckPacket(first, setup[0], pos);
        feed.Latest = first;
        feed.Arrival = Stopwatch.GetTimestamp();
        _ = Pump(stream, feed, setup[0], pos);
    }
    private static void CheckPacket(byte[] body, byte id, int size)
    {
        if (body.Length != size || body[0] != id) throw new InvalidDataException("Unexpected RTDE recipe ID or packet length.");
    }
    private static async Task Pump(NetworkStream stream, Feed current, byte id, int size)
    {
        try
        {
            while (true)
            {
                var next = await Receive(stream, (byte)'U', CancellationToken.None, trace: false);
                CheckPacket(next, id, size);
                current.Latest = next;
                Interlocked.Exchange(ref current.Arrival, Stopwatch.GetTimestamp());
            }
        }
        catch (Exception e) { current.Failure = e; }
    }
    protected override void Close() { tcp?.Dispose(); tcp = null; }
    protected override byte[] Capture()
    {
        if (feed.Failure is { } error) throw new IOException("RTDE stream ended.", error);
        if (Stopwatch.GetElapsedTime(Interlocked.Read(ref feed.Arrival)).TotalMilliseconds > Math.Max(3000 / hz, Options.TimeoutMilliseconds))
            throw new IOException("RTDE data is stale.");
        return feed.Latest!;
    }
    protected override object Decode(byte[] data, string a, PlcDataType t, int n, int offset)
    {
        if (!outputs.TryGetValue(a, out var f)) throw new PlcTagException(rejected.ContainsKey(a) ? $"RTDE 输出字段 {a} 在此固件上不存在。" : "请在设备 RTDE 输出字段中添加该地址。");
        if (offset + n > f.Elements || f.Elements == 1 && PlcDataTypeHelper.IsArray(t))
            throw new PlcTagException("RTDE 元素越界或字段不是向量。");
        var scalar = t switch
        {
            PlcDataType.DoubleArray => PlcDataType.Double,
            PlcDataType.Int32Array => PlcDataType.Int32,
            PlcDataType.UInt32Array => PlcDataType.UInt32,
            _ => t
        };
        if (f.Type != scalar) throw new PlcTagException($"RTDE {a} 返回 {f.Type}。");
        object Element(int i)
        {
            var s = data.AsSpan(f.Position + i * f.Size);
            return f.Type switch
            {
                PlcDataType.Double => (object)BinaryPrimitives.ReadDoubleBigEndian(s),
                PlcDataType.Int32 => BinaryPrimitives.ReadInt32BigEndian(s),
                PlcDataType.UInt32 => BinaryPrimitives.ReadUInt32BigEndian(s),
                PlcDataType.UInt64 => BinaryPrimitives.ReadUInt64BigEndian(s),
                PlcDataType.Bool => s[0] != 0,
                PlcDataType.UInt8 => s[0],
                _ => throw new InvalidDataException()
            };
        }
        if (!PlcDataTypeHelper.IsArray(t)) return Element(offset);
        var values = PlcDataTypeHelper.CreateArray(t, n);
        for (int i = 0; i < n; i++) values.SetValue(Element(offset + i), i);
        return values;
    }
    protected override async ValueTask SetValue(string a, PlcDataType t, string text, CancellationToken ct)
    {
        if (!inputs.TryGetValue(a, out var input) || input.Type != t)
            throw new PlcTagException(rejected.TryGetValue("write/" + a, out var reason) ? $"RTDE input {a}: {reason}." : "字段未被配置为可写 RTDE 通用寄存器。");
        if (!outputs.TryGetValue(a, out var readback) || readback.Type != t)
            throw new PlcTagException("控制器无法读回该寄存器。");
        byte[] data = new byte[1 + PlcDataTypeHelper.GetElementSize(t)];
        data[0] = input.Id;
        object value = ParseScalar(text, t);
        if (t == PlcDataType.Bool) data[1] = (bool)value ? (byte)1 : (byte)0;
        else if (t == PlcDataType.Int32) BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(1), (int)value);
        else BinaryPrimitives.WriteDoubleBigEndian(data.AsSpan(1), (double)value);
        await PlcHaWrite.BeforeSegmentAsync();
        await Send(tcp!.GetStream(), (byte)'U', data, ct);
        byte[]? previous = feed.Latest;
        while (true)
        {
            if (feed.Failure is { } e) throw new IOException("RTDE input readback interrupted.", e);
            byte[]? latest = feed.Latest;
            if (latest != null && !ReferenceEquals(previous, latest) && latest.AsSpan(readback.Position, readback.Size).SequenceEqual(data.AsSpan(1))) return;
            await Task.Delay(Math.Clamp(500 / hz, 5, 50), ct);
        }
    }
    private static (PlcDataType, int, int) Shape(string type) => type switch
    {
        "BOOL" => (PlcDataType.Bool, 1, 1),
        "UINT8" => (PlcDataType.UInt8, 1, 1),
        "UINT32" => (PlcDataType.UInt32, 1, 4),
        "INT32" => (PlcDataType.Int32, 1, 4),
        "UINT64" => (PlcDataType.UInt64, 1, 8),
        "DOUBLE" => (PlcDataType.Double, 1, 8),
        "VECTOR3D" => (PlcDataType.Double, 3, 8),
        "VECTOR6D" => (PlcDataType.Double, 6, 8),
        "VECTOR6INT32" => (PlcDataType.Int32, 6, 4),
        "VECTOR6UINT32" => (PlcDataType.UInt32, 6, 4),
        _ => throw new InvalidDataException($"Unsupported RTDE wire type {type}.")
    };
    private static async ValueTask Send(NetworkStream s, byte command, byte[] data, CancellationToken ct)
    {
        byte[] frame = new byte[3 + data.Length];
        BinaryPrimitives.WriteUInt16BigEndian(frame, checked((ushort)frame.Length));
        frame[2] = command; data.CopyTo(frame, 3);
        await s.WriteAsync(frame, ct);
        PlcDiagnosticTrace.Record("TX", frame);
    }
    private static async ValueTask<byte[]> Control(NetworkStream s, byte command, byte[] data, CancellationToken ct)
    {
        await Send(s, command, data, ct);
        return await Receive(s, command, ct);
    }
    private static async ValueTask<byte[]> Receive(NetworkStream s, byte command, CancellationToken ct, bool trace = true)
    {
        byte[] header = new byte[3];
        while (true)
        {
            await s.ReadExactlyAsync(header, ct);
            int length = BinaryPrimitives.ReadUInt16BigEndian(header);
            if (length is < 3 or > 16384) throw new InvalidDataException("Invalid RTDE frame size.");
            byte[] payload = new byte[length - 3];
            await s.ReadExactlyAsync(payload, ct);
            if (trace) PlcDiagnosticTrace.Record("RX", header, payload);
            if (header[2] == 'M') continue;
            if (header[2] != command) throw new InvalidDataException("Unexpected RTDE package type.");
            return payload;
        }
    }
}
