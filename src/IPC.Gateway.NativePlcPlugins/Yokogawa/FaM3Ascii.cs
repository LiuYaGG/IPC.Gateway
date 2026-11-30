using System.Globalization;
using System.Text;
using System.Text.Json;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Yokogawa;

internal static class FaM3Ascii
{
    internal static bool IsEnabled(PlcConnectionOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.DriverOptionsJson)) return false;
        try
        {
            using var json = JsonDocument.Parse(options.DriverOptionsJson);
            if (json.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (!json.RootElement.TryGetProperty("wireFormat", out var format)) return false;
                if (format.ValueKind == JsonValueKind.String)
                {
                    if (string.Equals(format.GetString(), "Binary", StringComparison.OrdinalIgnoreCase)) return false;
                    if (string.Equals(format.GetString(), "ASCII", StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
        }
        catch (JsonException e) { throw new PlcTagException($"FA-M3 驱动配置 JSON 无效：{e.Message}"); }
        throw new PlcTagException("FA-M3 报文格式须为 Binary 或 ASCII。");
    }

    internal static (string Command, byte[] Frame) Build(byte cpu, NativeReadRange range, byte[]? payload)
    {
        bool bit = range.UnitBytes == 1;
        string command = (bit, payload == null) switch { (true, true) => "BRD", (true, false) => "BWR", (false, true) => "WRD", _ => "WWR" };
        var request = new StringBuilder(20 + range.Units * (bit ? 1 : 4));
        request.Append('0').Append((char)('0' + cpu)).Append(command).Append(range.Area);
        request.Append(range.Start.ToString(range.Area.Length == 1 ? "D5" : "D4", CultureInfo.InvariantCulture));
        request.Append(',').Append(range.Units.ToString(bit ? "D3" : "D2", CultureInfo.InvariantCulture));
        if (payload != null)
        {
            request.Append(',');
            if (bit) foreach (byte value in payload) request.Append((char)('0' + value));
            else request.Append(Convert.ToHexString(payload));
        }
        request.Append("\r\n");
        return (command, Encoding.ASCII.GetBytes(request.ToString()));
    }

    internal static byte[] Decode(byte cpu, string command, NativeReadRange range, bool write, byte[] reply)
    {
        if (reply.Length < 6 || reply[0] != '1' || reply[1] != '0' + cpu || !reply.AsSpan().EndsWith("\r\n"u8))
            throw Invalid("响应 CPU 编号、报头或 CRLF 结束符不符");
        var response = reply.AsSpan(2, reply.Length - 4);
        if (response.StartsWith("ER"u8))
        {
            // IM 34M06H24, section A5.3: ERxx + two detail characters + three-character command echo.
            if (response.Length != 9 || Encoding.ASCII.GetString(response[6..]) != command ||
                !byte.TryParse(response[2..4], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte code))
                throw Invalid("错误响应长度、结束码或命令回显不符");
            string detail = "";
            if (code is 0x03 or 0x04 or 0x05 or 0x08 or 0x52)
            {
                if (!byte.TryParse(response[4..6], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte reason))
                    throw Invalid("详细错误码无效");
                detail = $"，详细码 {reason:X2}";
            }
            var scope = code is 0x01 or 0x51 or 0x52 ? PlcReadFailureScope.Device : PlcReadFailureScope.Tag;
            throw new PlcProtocolException(scope, $"FA-M3 {command} 返回 ER{code:X2}{detail}。", $"ER{code:X2}");
        }
        bool bit = range.UnitBytes == 1;
        if (!response.StartsWith("OK"u8) || response.Length != 2 + (write ? 0 : range.Units * (bit ? 1 : 4)))
            throw Invalid("成功响应的状态或长度不符");
        if (write) return [];
        byte[] result = new byte[range.Units * range.UnitBytes];
        var data = response[2..];
        if (bit)
        {
            for (int i = 0; i < result.Length; i++)
                result[i] = data[i] switch { (byte)'0' => 0, (byte)'1' => 1, _ => throw Invalid("位数据必须是 0 或 1") };
        }
        else if (Convert.FromHexString(data, result, out _, out int written) != System.Buffers.OperationStatus.Done || written != result.Length)
            throw Invalid("字数据含无效十六进制字符");
        return result;
    }

    private static PlcProtocolException Invalid(string reason) => new(PlcReadFailureScope.Session, $"FA-M3 ASCII {reason}。");
}
