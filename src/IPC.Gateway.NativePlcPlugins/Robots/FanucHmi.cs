using System.Globalization;
using System.Text;
using IPC.Gateway.NativePlcPlugins.GeSrtp;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Robots;

// FANUC's HMI server publishes the robot's $SNPX_ASG table as one-based %R words over SRTP.
public sealed class FanucHmiDriver() : RobotDriver("native.fanuc-hmi", "FANUC R-30i HMI (SNPX mapping / SRTP)", 18245, NetworkTransport.Tcp, true)
{
    public override IPlcClient CreateClient(PlcConnectionOptions o) => new FanucHmiSession(o, this);
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => new Dictionary<PlcDataType, string>
    {
        [PlcDataType.Int16] = "%R1",
        [PlcDataType.UInt16] = "%R1",
        [PlcDataType.Float] = "%R1",
        [PlcDataType.Int32] = "%R1",
        [PlcDataType.UInt32] = "%R1",
        [PlcDataType.Int16Array] = "%R1",
        [PlcDataType.UInt16Array] = "%R1",
        [PlcDataType.FloatArray] = "%R1",
        [PlcDataType.Int32Array] = "%R1",
        [PlcDataType.UInt32Array] = "%R1",
        [PlcDataType.String] = "%R1"
    };
    internal override void Check(PlcConnectionOptions o, string a, PlcDataType t, int n, int offset)
    {
        int start = Start(a);
        if (!GetTagAddressExamples().ContainsKey(t) || n < 1 || offset < 0 || t != PlcDataType.String && !PlcDataTypeHelper.IsArray(t) && (n != 1 || offset != 0))
            throw new PlcTagException("FANUC HMI 数据类型、元素数或偏移无效。");
        long words = t == PlcDataType.String ? ((long)n + offset + 1) / 2 : ((long)n + offset) * PlcDataTypeHelper.GetElementSize(t) / 2;
        if (start + words - 1 > 16384) throw new PlcTagException("超出 FANUC %R1 至 %R16384 的映射范围。");
    }
    internal static int Start(string a)
    {
        if (a.StartsWith("%R", StringComparison.OrdinalIgnoreCase) && int.TryParse(a.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out int index)
           && index is >= 1 and <= 16384) return index;
        throw new PlcTagException("使用控制器 $SNPX_ASG 已映射的 %R 字地址，例如 %R1。");
    }
}
internal sealed class FanucHmiSession(PlcConnectionOptions o, FanucHmiDriver driver) : RobotSession(o, driver), IHaGuardedWriteClient
{
    private GeSrtpClient? transport;
    protected override async ValueTask Open(CancellationToken ct)
    {
        transport = new GeSrtpClient(Options);
        await transport.ConnectAsync(ct);
    }
    protected override void Close() { transport?.Dispose(); transport = null; }
    protected override async ValueTask<object> ReadValue(string a, PlcDataType t, int n, int offset, CancellationToken ct)
    {
        if (t != PlcDataType.String) return (await transport!.ReadAsync(a, t, n, offset, ct)).Value;
        int start = FanucHmiDriver.Start(a) + offset / 2;
        int skip = offset % 2;
        var words = (ushort[])(await transport!.ReadAsync("%R" + start, PlcDataType.UInt16Array, (n + skip + 1) / 2, 0, ct)).Value;
        var data = new byte[words.Length * 2];
        for (int i = 0; i < words.Length; i++) System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 2), words[i]);
        var span = data.AsSpan(skip, n);
        int zero = span.IndexOf((byte)0);
        return Encoding.ASCII.GetString(zero >= 0 ? span[..zero] : span);
    }
    protected override string GetWriteAddress(string address, PlcDataType type, int offset) =>
        PlcDataTypeHelper.IsArray(type)
            ? "%R" + (FanucHmiDriver.Start(address) + offset * PlcDataTypeHelper.GetElementSize(type) / 2).ToString(CultureInfo.InvariantCulture)
            : base.GetWriteAddress(address, type, offset);
    protected override async ValueTask SetValue(string a, PlcDataType t, string value, CancellationToken ct)
    {
        if (t == PlcDataType.String) throw new PlcTagException("映射字符串为只读。");
        int count = PlcDataTypeHelper.IsArray(t) ? value.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Length : 1;
        driver.Check(Options, a, t, count, 0);
        await transport!.WriteAsync(a, t, value, 0, ct);
    }
}
