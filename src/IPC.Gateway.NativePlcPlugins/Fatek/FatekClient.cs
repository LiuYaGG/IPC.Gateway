using System.Globalization;
using System.Text;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Fatek;

internal sealed partial class FatekClient : NativeTcpClient, IPlcBatchReadClient, IAsyncPlcBatchReadClient
{
    private readonly int station;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public FatekClient(PlcConnectionOptions options) : base(options, supportsUdp: true)
    {
        if (options.Rack is < 1 or > 254)
            throw new ArgumentOutOfRangeException(nameof(options), "永宏 FACON 站号应为 1～254。");
        station = options.Rack;
    }

    public override async ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType dataType, int elementCount, int elementOffset, CancellationToken cancellationToken)
    {
        var point = FatekAddress.Parse(address, dataType, elementCount, elementOffset);
        var array = PlcDataTypeHelper.IsArray(dataType) ? PlcDataTypeHelper.CreateArray(dataType, elementCount) : null;
        for (int i = 0; i < elementCount;)
        {
            int length = Math.Min(elementCount - i, point.MaxElementsPerFrame);
            string data = await RequestAsync(point.IsBit ? "44" : "46", CountHex(length) + point.At(elementOffset + i),
                length * point.Width, false, cancellationToken).ConfigureAwait(false);
            if (array == null) return Result(dataType, Decode(data.AsSpan(), dataType));
            for (int j = 0; j < length; j++)
                array.SetValue(Decode(data.AsSpan(j * point.Width, point.Width), dataType), i + j);
            i += length;
        }
        return Result(dataType, array!);
    }

    public override async ValueTask WriteAsync(string address, PlcDataType dataType, string valueText, int elementOffset, CancellationToken cancellationToken)
    {
        var values = PlcDataTypeHelper.IsArray(dataType)
            ? valueText.Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : new[] { valueText.Trim() };
        var point = FatekAddress.Parse(address, dataType, values.Length, elementOffset);
        if (point.Area == "X")
            throw new FormatException("永宏 X 输入触点只读。");

        // Validate the complete value before sending the first chunk of a large write.
        var payload = new StringBuilder(values.Length * point.Width);
        foreach (var value in values) payload.Append(Encode(value, dataType));
        for (int i = 0; i < values.Length;)
        {
            int length = Math.Min(values.Length - i, point.MaxElementsPerFrame);
            string body = CountHex(length) + point.At(elementOffset + i) + payload.ToString(i * point.Width, length * point.Width);
            await RequestAsync(point.IsBit ? "45" : "47", body, 0, true, cancellationToken).ConfigureAwait(false);
            i += length;
        }
    }

    private static string CountHex(int count) => (count & 255).ToString("X2", Invariant); // 00 encodes 256 bits
    private static PlcReadResult Result(PlcDataType type, object value) => new((ushort)type, type.ToString(), value);

    private static object Decode(ReadOnlySpan<char> text, PlcDataType type)
    {
        if (!uint.TryParse(text, NumberStyles.AllowHexSpecifier, Invariant, out uint raw))
            throw InvalidFrame("数据不是十六进制数字");
        return type switch
        {
            PlcDataType.Bool or PlcDataType.BoolArray => raw switch { 0 => false, 1 => true, _ => throw InvalidFrame("触点值无效") },
            PlcDataType.Int16 or PlcDataType.Int16Array => (short)raw,
            PlcDataType.UInt16 or PlcDataType.UInt16Array => (ushort)raw,
            PlcDataType.Int32 or PlcDataType.Int32Array => (int)raw,
            PlcDataType.UInt32 or PlcDataType.UInt32Array => raw,
            PlcDataType.Float or PlcDataType.FloatArray => BitConverter.UInt32BitsToSingle(raw),
            _ => throw new NotSupportedException(type.ToString())
        };
    }

    private static string Encode(string text, PlcDataType type) => type switch
    {
        PlcDataType.Bool or PlcDataType.BoolArray => text.ToUpperInvariant() switch
        {
            "1" or "TRUE" or "ON" => "1", "0" or "FALSE" or "OFF" => "0",
            _ => throw new FormatException("永宏触点值应为 0、1、true 或 false。")
        },
        PlcDataType.Int16 or PlcDataType.Int16Array => short.Parse(text, Invariant).ToString("X4", Invariant),
        PlcDataType.UInt16 or PlcDataType.UInt16Array => ushort.Parse(text, Invariant).ToString("X4", Invariant),
        PlcDataType.Int32 or PlcDataType.Int32Array => int.Parse(text, Invariant).ToString("X8", Invariant),
        PlcDataType.UInt32 or PlcDataType.UInt32Array => uint.Parse(text, Invariant).ToString("X8", Invariant),
        PlcDataType.Float or PlcDataType.FloatArray => BitConverter.SingleToUInt32Bits(float.Parse(text, NumberStyles.Float, Invariant)).ToString("X8", Invariant),
        _ => throw new NotSupportedException(type.ToString())
    };

    private async ValueTask<string> RequestAsync(string command, string data, int expectedLength, bool writing, CancellationToken token)
    {
        string header = station.ToString("X2", Invariant) + command;
        string body = "\u0002" + header + data;
        var request = Encoding.ASCII.GetBytes(body + Checksum(Encoding.ASCII.GetBytes(body)).ToString("X2", Invariant) + "\u0003");
        var reply = await ExchangeAsync(request, 3, writing, token).ConfigureAwait(false);
        if (reply.Length < 9 || reply[0] != 2 || reply[^1] != 3 || !reply.AsSpan(1, 4).SequenceEqual(request.AsSpan(1, 4)))
            throw InvalidFrame("帧头、站号或命令不匹配");
        if (!byte.TryParse(reply.AsSpan(reply.Length - 3, 2), NumberStyles.AllowHexSpecifier, Invariant, out byte actual) ||
            Checksum(reply.AsSpan(0, reply.Length - 3)) != actual)
            throw InvalidFrame("校验和错误");
        if (reply[5] != '0')
        {
            var code = (char)reply[5];
            var reason = code switch { '2' => "数值无效", '4' => "命令或格式无效", '9' => "不支持的功能", 'A' => "地址无效", _ => "设备拒绝请求" };
            var scope = code is '5' or '6' or '7' ? PlcReadFailureScope.Device : PlcReadFailureScope.Tag;
            throw new PlcProtocolException(scope, $"永宏 FACON 返回 {code}（{reason}）。", code.ToString());
        }
        if (reply.Length != 9 + expectedLength) throw InvalidFrame("数据长度不符");
        return Encoding.ASCII.GetString(reply, 6, expectedLength);
    }

    private static byte Checksum(ReadOnlySpan<byte> bytes)
    {
        int sum = 0;
        foreach (byte value in bytes) sum += value;
        return (byte)sum;
    }

    private static PlcProtocolException InvalidFrame(string detail) =>
        new(PlcReadFailureScope.Session, $"永宏 FACON 响应无效（{detail}）。");
}
