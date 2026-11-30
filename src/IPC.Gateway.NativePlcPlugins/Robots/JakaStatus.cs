using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Robots;

public sealed class JakaStatusDriver() : RobotDriver("native.jaka-status", "JAKA V3 TCP/IP status stream", 10000, NetworkTransport.Tcp, snapshots: true)
{
    private static readonly HashSet<string> StatusFields = new(StringComparer.Ordinal)
    {
        "len","drag_status","extio","errcode","errmsg","monitor_data","torqsensor","joint_actual_position","joint_position",
        "actual_position","position","din","dout","ain","aout","tio_key","tio_din","tio_dout","tio_ain","task_state",
        "homed","task_mode","interp_state","enabled","paused","rapidrate","current_tool_id","current_user_id","on_soft_limit",
        "emergency_stop","drag_near_limit","funcdi","powered_on","inpos","motion_mode","curr_tcp_trans_vel","protective_stop",
        "point_key","netState","relay_io","mb_slave_din","mb_slave_dout","mb_slave_ain","mb_slave_aout","pn_dev_din",
        "pn_dev_dout","pn_dev_ain","pn_dev_aout","eip_adpt_din","eip_adpt_dout","eip_adpt_ain","eip_adpt_aout"
    };
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => new Dictionary<PlcDataType, string>
    {
        [PlcDataType.Bool] = "enabled",
        [PlcDataType.BoolArray] = "din",
        [PlcDataType.Int32] = "task_state",
        [PlcDataType.Int32Array] = "funcdi",
        [PlcDataType.Double] = "joint_actual_position/0",
        [PlcDataType.DoubleArray] = "actual_position",
        [PlcDataType.String] = "errcode"
    };
    public override IPlcClient CreateClient(PlcConnectionOptions o) => new JakaStatusClient(o, this);
    internal override void Check(PlcConnectionOptions o, string a, PlcDataType t, int n, int offset)
    {
        var path = a.Split('/');
        if (path.Length > 8 || !StatusFields.Contains(path[0]) || path.Any(s => s.Length is < 1 or > 64 ||
           s.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) || t is not (PlcDataType.Bool or PlcDataType.BoolArray or
           PlcDataType.Int32 or PlcDataType.Int32Array or PlcDataType.Double or PlcDataType.DoubleArray or PlcDataType.String) ||
           offset < 0 || n < 1 || (long)n + offset > 4096 || !PlcDataTypeHelper.IsArray(t) && n != 1)
            throw new PlcTagException("JAKA 状态字段、类型或元素范围错误，例如 enabled、din/0、joint_actual_position 或 monitor_data/2。");
    }
}
internal sealed class JakaStatusClient(PlcConnectionOptions o, JakaStatusDriver d) : RobotSnapshotSession<JsonElement>(o, d)
{
    private sealed record Sample(JsonElement Value, long Tick);
    private sealed class Feed { internal volatile Sample? Latest; internal volatile Exception? Failure; }
    private TcpClient? socket;
    private Feed feed = new();
    protected override async ValueTask Open(CancellationToken ct)
    {
        socket = await OpenTcp(Options, ct);
        feed = new Feed();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Pump(socket.GetStream(), feed, first);
        await first.Task.WaitAsync(ct);
    }
    protected override void Close() { socket?.Dispose(); socket = null; }
    private static async Task Pump(NetworkStream stream, Feed current, TaskCompletionSource first)
    {
        byte[] packet = new byte[65536];
        byte[] buffer = new byte[8192];
        int length = 0, depth = 0;
        bool quoted = false, escaped = false;
        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer);
                if (read == 0) throw new EndOfStreamException("JAKA status feed closed.");
                for (int i = 0; i < read; i++)
                {
                    byte b = buffer[i];
                    if (length == 0)
                    {
                        if (b is 0 or 9 or 10 or 13 or 32) continue;
                        if (b != '{') throw new InvalidDataException("Expected a JAKA status JSON object.");
                    }
                    if (length == packet.Length) throw new InvalidDataException("JAKA status packet exceeds 64 KiB.");
                    packet[length++] = b;
                    if (quoted)
                    {
                        if (escaped) escaped = false;
                        else if (b == '\\') escaped = true;
                        else if (b == '"') quoted = false;
                        continue;
                    }
                    if (b == '"') quoted = true;
                    if (b == '{') depth++;
                    if (b != '}' || --depth != 0) continue;
                    using var doc = JsonDocument.Parse(packet.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 32 });
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("len", out var size) || !size.TryGetInt32(out int declared) || declared is < 1 or > 65536)
                        throw new InvalidDataException("Invalid JAKA status length field.");
                    current.Latest = new(root.Clone(), Stopwatch.GetTimestamp());
                    first.TrySetResult();
                    length = 0;
                }
            }
        }
        catch (Exception ex) { current.Failure = ex; first.TrySetException(ex); }
    }
    protected override JsonElement Capture()
    {
        if (feed.Failure is { } error) throw new IOException("JAKA status stream failed.", error);
        if (feed.Latest is not { } sample || Stopwatch.GetElapsedTime(sample.Tick).TotalMilliseconds > Options.TimeoutMilliseconds) throw new IOException("JAKA status stream timed out.");
        return sample.Value;
    }
    protected override object Decode(JsonElement root, string a, PlcDataType type, int count, int offset)
    {
        var item = root;
        foreach (string part in a.Split('/'))
        {
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty(part, out var next)) item = next;
            else if (item.ValueKind == JsonValueKind.Array && int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index < item.GetArrayLength()) item = item[index];
            else throw new PlcTagException($"JAKA 当前反馈中没有字段 {a}，请核对控制器反馈选项。");
        }
        if (item.ValueKind == JsonValueKind.Array)
        {
            if ((long)offset + count > item.GetArrayLength()) throw new PlcTagException("JAKA 反馈数组元素越界。");
            if (!PlcDataTypeHelper.IsArray(type)) return Scalar(item[offset], type);
            var result = PlcDataTypeHelper.CreateArray(type, count);
            for (int i = 0; i < count; i++) result.SetValue(Scalar(item[offset + i], type), i);
            return result;
        }
        if (offset != 0 || PlcDataTypeHelper.IsArray(type)) throw new PlcTagException("JAKA 该字段为单值。");
        return Scalar(item, type);
    }
    private static object Scalar(JsonElement v, PlcDataType t) => (v.ValueKind, t) switch
    {
        (JsonValueKind.String, PlcDataType.String) => v.GetString()!,
        (JsonValueKind.True or JsonValueKind.False, PlcDataType.Bool or PlcDataType.BoolArray) => v.GetBoolean(),
        (JsonValueKind.Number, PlcDataType.Bool or PlcDataType.BoolArray) when v.TryGetInt32(out var b) && b is 0 or 1 => b == 1,
        (JsonValueKind.Number, PlcDataType.Int32 or PlcDataType.Int32Array) when v.TryGetInt32(out var i) => i,
        (JsonValueKind.Number, PlcDataType.Double or PlcDataType.DoubleArray) => v.GetDouble(),
        _ => throw new PlcTagException($"JAKA 反馈字段类型与 {t} 不一致。")
    };
}
