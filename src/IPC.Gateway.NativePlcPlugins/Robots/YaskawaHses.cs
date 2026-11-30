using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Robots;

public sealed class YaskawaHsesDriver() : RobotDriver("native.yaskawa-hses", "Yaskawa Motoman HSES", 10040, NetworkTransport.Udp, true)
{
    public override IPlcClient CreateClient(PlcConnectionOptions o) => new HsesSession(o, this);
    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var parameters = base.GetConnectionParameters();
        parameters.Add(new() { Key = "driverOptions.hsesTextEncoding", Label = "示教器作业名和报警文本编码", ParameterType = "text", DefaultValue = "us-ascii" });
        return parameters;
    }
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => new Dictionary<PlcDataType, string>
    {
        [PlcDataType.UInt32] = "STATUS1",
        [PlcDataType.UInt8] = "B0",
        [PlcDataType.Byte] = "B0",
        [PlcDataType.UInt16] = "M0",
        [PlcDataType.Int16] = "I0",
        [PlcDataType.Int32] = "D0",
        [PlcDataType.Float] = "R0",
        [PlcDataType.String] = "S0",
        [PlcDataType.Bool] = "Running"
    };
    internal override void Check(PlcConnectionOptions o, string a, PlcDataType t, int n, int offset)
    {
        if (n != 1 || offset != 0) throw new PlcTagException("HSES 单变量要求元素数 1、偏移 0。");
        var (_, _, _, expected) = Address(a);
        if (t != expected && !(t == PlcDataType.Byte && expected == PlcDataType.UInt8))
            throw new PlcTagException($"HSES 地址要求 {expected}。");
    }
    internal static (ushort cmd, ushort index, byte attribute, PlcDataType t) Address(string a)
    {
        if (a is "STATUS1" or "STATUS2") return (0x72, 1, (byte)(a[^1] - '0'), PlcDataType.UInt32);
        if (StateBits.TryGetValue(a, out var status)) return (0x72, 1, status.Set, PlcDataType.Bool);
        string[] fields = a.Split('/');
        if (fields.Length is 2 or 3 && fields[0] == "IO" && ushort.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var io) && io != 0)
        {
            if (fields.Length == 2) return (0x78, io, 1, PlcDataType.UInt8);
            if (fields[2] is [>= '0' and <= '7']) return (0x78, io, 1, PlcDataType.Bool);
        }
        if (fields.Length == 3 && ushort.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var group))
        {
            if (fields[0] == "JOB" && group is >= 1 and <= 16)
            {
                byte attr = fields[2] switch { "Name" => 1, "Line" => 2, "Step" => 3, "Override" => 4, _ => 0 };
                if (attr != 0) return (0x73, group, attr, attr == 1 ? PlcDataType.String : PlcDataType.UInt32);
            }
            if (fields[0] == "ALARM" && group is >= 1 and <= 4 ||
                fields[0] == "HISTORY" && group <= 4100 && group % 1000 is >= 1 and <= 100)
            {
                byte attr = fields[2] switch { "Code" => 1, "Data" => 2, "Type" => 3, "Time" => 4, "Text" => 5, _ => 0 };
                if (attr != 0) return ((ushort)(fields[0] == "ALARM" ? 0x70 : 0x71), group, attr, attr <= 3 ? PlcDataType.UInt32 : PlcDataType.String);
            }
            if (fields[0] == "POS" && group is >= 1 and <= 8 or >= 11 and <= 18 or >= 21 and <= 44 or >= 101 and <= 108 &&
               byte.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var axis) && axis is >= 1 and <= 8)
                return (0x75, group, (byte)(5 + axis), PlcDataType.Int32);
            if (fields[0] == "INFO" && group is >= 11 and <= 18 or >= 21 and <= 44 or >= 101 and <= 108)
            {
                byte attr = fields[2] switch { "Version" => 1, "Model" => 2, "Parameters" => 3, _ => 0 };
                if (attr != 0) return (0x89, group, attr, PlcDataType.String);
            }
        }
        if (a.StartsWith("S32/", StringComparison.Ordinal) && ushort.TryParse(a.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out ushort s))
            return (0x8C, s, 1, PlcDataType.String);
        if (a.Length < 2 || !ushort.TryParse(a.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out ushort index))
            throw new PlcTagException("地址示例 STATUS1、B0、I0、D0、R0、S0、M0。");
        return a[0] switch
        {
            'M' => (0x79, index, 1, PlcDataType.UInt16),
            'B' => (0x7A, index, 1, PlcDataType.UInt8),
            'I' => (0x7B, index, 1, PlcDataType.Int16),
            'D' => (0x7C, index, 1, PlcDataType.Int32),
            'R' => (0x7D, index, 1, PlcDataType.Float),
            'S' => (0x7E, index, 1, PlcDataType.String),
            _ => throw new PlcTagException("不支持的 HSES 地址。")
        };
    }
    internal static readonly Dictionary<string, (byte Set, int Bit)> StateBits = new()
    {
        ["Step"] = (1, 0),
        ["Cycle"] = (1, 1),
        ["Auto"] = (1, 2),
        ["Running"] = (1, 3),
        ["Safeguard"] = (1, 4),
        ["Teach"] = (1, 5),
        ["Play"] = (1, 6),
        ["Remote"] = (1, 7),
        ["PendantHold"] = (2, 1),
        ["ExternalHold"] = (2, 2),
        ["CommandHold"] = (2, 3),
        ["Alarming"] = (2, 4),
        ["Error"] = (2, 5),
        ["ServoOn"] = (2, 6)
    };
}

internal sealed class HsesSession(PlcConnectionOptions o, YaskawaHsesDriver driver) : RobotSession(o, driver), IHaGuardedWriteClient
{
    private UdpClient? udp;
    private byte sequence;
    private Encoding pendantEncoding = Encoding.ASCII;
    protected override async ValueTask Open(CancellationToken ct)
    {
        var encodingName = RobotDriver.Option(Options, "hsesTextEncoding", "us-ascii");
        pendantEncoding = CodePagesEncodingProvider.Instance.GetEncoding(encodingName) ?? Encoding.GetEncoding(encodingName);
        var ips = await Dns.GetHostAddressesAsync(Options.Host, ct);
        var ip = ips.FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork) ?? ips.First();
        udp = new UdpClient(ip.AddressFamily);
        udp.Connect(ip, Options.Port);
        _ = await ReadValue("STATUS1", PlcDataType.UInt32, 1, 0, ct);
    }
    protected override void Close() { udp?.Dispose(); udp = null; }
    protected override async ValueTask<object> ReadValue(string a, PlcDataType t, int n, int offset, CancellationToken ct)
    {
        byte[] reply = await Request(a, [], ct);
        var (cmd, _, attr, _) = YaskawaHsesDriver.Address(a);
        if (cmd == 0x78)
        {
            if (reply.Length != 1 && !(reply.Length == 4 && BinaryPrimitives.ReadUInt32LittleEndian(reply) <= byte.MaxValue))
                throw new InvalidDataException("Invalid HSES I/O group data.");
            return t == PlcDataType.Bool ? (reply[0] & (1 << (a[^1] - '0'))) != 0 : reply[0];
        }
        int size = cmd switch
        {
            0x70 or 0x71 => attr switch { 4 => 16, 5 => 32, _ => 4 },
            0x73 => attr == 1 ? 32 : 4,
            0x89 => attr switch { 1 => 24, 2 => 16, _ => 8 },
            0x8C => 32,
            0x7E => 16,
            0x72 => 4,
            _ => PlcDataTypeHelper.GetElementSize(t)
        };
        if (reply.Length != size) throw new InvalidDataException($"Unexpected HSES payload length {reply.Length}.");
        if (YaskawaHsesDriver.StateBits.TryGetValue(a, out var status))
            return (BinaryPrimitives.ReadUInt32LittleEndian(reply) & (1u << status.Bit)) != 0;
        if (t == PlcDataType.String)
        {
            int end = Array.IndexOf(reply, (byte)0);
            var encoding = cmd is 0x70 or 0x71 or 0x73 ? pendantEncoding : Encoding.ASCII;
            string value = encoding.GetString(reply, 0, end < 0 ? reply.Length : end);
            return cmd is 0x70 or 0x71 or 0x73 ? value.TrimEnd(' ') : value;
        }
        if (t is PlcDataType.Byte or PlcDataType.UInt8) return reply[0];
        return LittleEndianPlcValue.Decode(t, 1, reply).Value;
    }
    protected override async ValueTask SetValue(string a, PlcDataType t, string text, CancellationToken ct)
    {
        var (cmd, _, _, _) = YaskawaHsesDriver.Address(a);
        if (cmd is < 0x79 or > 0x7E && cmd != 0x8C) throw new PlcTagException("该控制器状态或位置只读。");
        byte[] data;
        if (t == PlcDataType.String)
        {
            int width = cmd == 0x8C ? 32 : 16;
            if (text.Length > width || text.Any(c => c > 127 || c == '\0')) throw new PlcTagException($"S 变量支持最多 {width} 个 ASCII 字符。");
            data = new byte[width];
            Encoding.ASCII.GetBytes(text, data);
        }
        else if (t is PlcDataType.UInt8 or PlcDataType.Byte) data = [byte.Parse(text, CultureInfo.InvariantCulture)];
        else data = LittleEndianPlcValue.Encode(t, [text]);
        if ((await Request(a, data, ct)).Length != 0) throw new InvalidDataException("Invalid HSES write acknowledgement.");
    }
    private async ValueTask<byte[]> Request(string address, byte[] payload, CancellationToken ct)
    {
        var (command, index, attribute, _) = YaskawaHsesDriver.Address(address);
        byte service = payload.Length == 0 ? (byte)0x0E : (byte)0x10;
        byte[] frame = new byte[32 + payload.Length];
        "YERC"u8.CopyTo(frame); frame[4] = 32; frame[6] = (byte)payload.Length;
        frame[8] = 3; frame[9] = 1; frame[11] = ++sequence;
        "99999999"u8.CopyTo(frame.AsSpan(16));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(24), command);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(26), index);
        frame[28] = attribute; frame[29] = service;
        payload.CopyTo(frame, 32);
        if (payload.Length > 0) await PlcHaWrite.BeforeSegmentAsync();
        await udp!.SendAsync(frame, ct);
        PlcDiagnosticTrace.Record("TX", frame);
        while (true)
        {
            byte[] answer = (await udp.ReceiveAsync(ct)).Buffer;
            if (answer.Length < 32 || !answer.AsSpan(0, 4).SequenceEqual("YERC"u8) || answer[10] != 1 || answer[9] != 1 ||
                BinaryPrimitives.ReadUInt16LittleEndian(answer.AsSpan(4)) != 32 || BinaryPrimitives.ReadUInt16LittleEndian(answer.AsSpan(6)) != answer.Length - 32)
                throw new InvalidDataException("Malformed YERC response.");
            if (answer[11] != frame[11]) continue;
            PlcDiagnosticTrace.Record("RX", answer);
            if (answer[24] != (service | 0x80)) throw new InvalidDataException("Unexpected HSES response service.");
            if (answer[25] != 0) throw new PlcTagException($"HSES status 0x{answer[25]:X2}, additional 0x{BinaryPrimitives.ReadUInt16LittleEndian(answer.AsSpan(28)):X4}.");
            return answer[32..];
        }
    }
}
