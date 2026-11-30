using System.Globalization;
using System.Net.Sockets;
using System.Text;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Robots;

public sealed class DobotDashboardDriver() : RobotDriver("native.dobot-dashboard", "Dobot CR V4 Dashboard TCP", 29999, NetworkTransport.Tcp, true)
{
    public override IPlcClient CreateClient(PlcConnectionOptions o) => new DobotClient(o, this);
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => new Dictionary<PlcDataType, string>
    {
        [PlcDataType.Bool] = "InputBool/0",
        [PlcDataType.Int32] = "RobotMode",
        [PlcDataType.Float] = "InputFloat/0",
        [PlcDataType.DoubleArray] = "GetAngle",
        [PlcDataType.Double] = "GetPose",
        [PlcDataType.String] = "GetErrorID"
    };
    internal override void Check(PlcConnectionOptions o, string a, PlcDataType t, int n, int offset)
    {
        if (a is "GetAngle" or "GetPose")
        {
            if (t is PlcDataType.Double or PlcDataType.DoubleArray && n >= 1 && offset >= 0 && (long)n + offset <= 6 && (t == PlcDataType.DoubleArray || n == 1)) return;
        }
        else if (offset == 0 && n == 1)
        {
            if (a == "RobotMode" && t == PlcDataType.Int32 || a == "GetErrorID" && t == PlcDataType.String) return;
            var p = a.Split('/');
            if (p.Length == 2 && int.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out int i))
            {
                if (p[0] is "InputBool" or "OutputBool" && i <= 63 && t == PlcDataType.Bool) return;
                if (p[0] is "InputFloat" or "OutputFloat" && i <= 23 && t == PlcDataType.Float) return;
                if (p[0] is "InputInt" or "OutputInt" && i <= 23 && t == PlcDataType.Int32) return;
            }
        }
        throw new PlcTagException("Dobot 地址、元素范围或数据类型无效。");
    }
}

internal sealed class DobotClient(PlcConnectionOptions o, DobotDashboardDriver driver) : RobotSession(o, driver), IHaGuardedWriteClient
{
    private TcpClient? socket;
    protected override async ValueTask Open(CancellationToken ct)
    {
        socket = await OpenTcp(Options, ct);
        _ = ParseScalar(await Command("RobotMode()", false, ct), PlcDataType.Int32);
    }
    protected override void Close() { socket?.Dispose(); socket = null; }
    protected override async ValueTask<object> ReadValue(string a, PlcDataType t, int n, int offset, CancellationToken ct)
    {
        var parts = a.Split('/');
        string raw = await Command(parts.Length == 1 ? a + "()" : $"Get{parts[0]}({parts[1]})", false, ct);
        if (a is "GetAngle" or "GetPose")
        {
            var fields = raw.Split(',');
            if (fields.Length != 6) throw new InvalidDataException("Dobot pose must have six components.");
            double[] points = fields.Skip(offset).Take(n).Select(v => (double)ParseScalar(v, PlcDataType.Double)).ToArray();
            return t == PlcDataType.Double ? (object)points[0] : points;
        }
        return ParseScalar(raw, t);
    }
    protected override async ValueTask SetValue(string a, PlcDataType t, string text, CancellationToken ct)
    {
        if (!a.StartsWith("Output", StringComparison.Ordinal)) throw new PlcTagException("仅支持写入 Dobot 输出数据寄存器。");
        var parts = a.Split('/');
        object value = ParseScalar(text, t);
        if (value is float f && !float.IsFinite(f)) throw new PlcTagException("请输入有限数值。");
        string arg = value is bool b ? (b ? "1" : "0") : Convert.ToString(value, CultureInfo.InvariantCulture)!;
        await Command($"Set{parts[0]}({parts[1]},{arg})", true, ct);
    }
    private async ValueTask<string> Command(string command, bool write, CancellationToken ct)
    {
        var stream = socket!.GetStream();
        byte[] request = Encoding.ASCII.GetBytes(command);
        if (write) await PlcHaWrite.BeforeSegmentAsync();
        await stream.WriteAsync(request, ct);
        PlcDiagnosticTrace.Record("TX", request);
        using var frame = new MemoryStream();
        byte[] buffer = new byte[1024];
        while (frame.Length < 65536)
        {
            int len = await stream.ReadAsync(buffer, ct);
            if (len == 0) throw new EndOfStreamException();
            int end = Array.IndexOf(buffer, (byte)';', 0, len);
            frame.Write(buffer, 0, end < 0 ? len : end);
            if (end < 0) continue;
            if (frame.Length > 65536 || buffer.AsSpan(end + 1, len - end - 1).IndexOfAnyExcept((byte)'\r', (byte)'\n', (byte)' ') >= 0)
                throw new InvalidDataException("Dobot response framing is invalid.");
            var data = frame.ToArray();
            PlcDiagnosticTrace.Record("RX", data);
            string s = Encoding.ASCII.GetString(data).Trim();
            int first = s.IndexOf(',');
            int last = s.LastIndexOf("},", StringComparison.Ordinal);
            if (first < 1 || !int.TryParse(s[..first], NumberStyles.Integer, CultureInfo.InvariantCulture, out int code) || last < first + 2
                || s[first + 1] != '{' || !s[(last + 2)..].Trim().Equals(command, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unexpected Dobot response or command echo.");
            if (code != 0) throw new PlcTagException($"Dobot controller error {code}.");
            return s[(first + 2)..last];
        }
        throw new InvalidDataException("Dobot response exceeds 64 KiB.");
    }
}
