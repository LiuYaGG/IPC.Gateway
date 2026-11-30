using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.EquipmentEventPlugins;

public sealed partial class ScpiDriver() : EquipmentDriver("equipment.scpi-socket", "SCPI / LAN Socket", 5025)
{
    // A tag describes one query. Delimiters, embedded newlines and setter commands would desynchronise replies.
    [GeneratedRegex(@"^:?(?:\*(?:IDN|STB)|(?:MEAS(?:URE)?|FETC(?:H)?|READ|SENS(?:E)?|CALC(?:ULATE)?|STAT(?:US)?|SYST(?:EM)?|TRAC(?:E)?|OUTP(?:UT)?|SOUR(?:CE)?|FORM(?:AT)?)(?:\d+)?(?::[A-Z][A-Z0-9]*)*)\?(?: +[\d@:+.,() -]+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex QueryPattern();
    protected override bool ValidAddress(string value, PlcDataType type) => value.Length > 0 && value.All(c => c is >= ' ' and <= '~') && QueryPattern().IsMatch(value);
    public override PlcClientCapabilities GetCapabilities()
    {
        var c = base.GetCapabilities(); c.SupportsSubscription = false; c.PreferredReadMode = PlcPreferredReadMode.Single; return c;
    }
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => Enum.GetValues<PlcDataType>().Where(Supported)
        .ToDictionary(x => x, x => x == PlcDataType.String ? "*IDN?" : x == PlcDataType.Bool ? "OUTP?" : PlcDataTypeHelper.IsArray(x) ? "FETC?" : "MEAS:VOLT:DC?");
    public override IPlcClient CreateClient(PlcConnectionOptions options) => new ScpiClient(options, this);
}

internal sealed class ScpiClient(PlcConnectionOptions options, ScpiDriver driver) : EquipmentClient(options, driver)
{
    private const int MaxBytes = 1024 * 1024;
    private readonly SemaphoreSlim gate = new(1);
    private TcpClient? tcp;
    private BufferedStream? stream;
    public override bool IsConnected => tcp?.Connected == true;
    public override async ValueTask ConnectAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (IsConnected) return;
            Close();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeoutMs);
            tcp = new TcpClient { NoDelay = true };
            try
            {
                await tcp.ConnectAsync(Options.Host, Options.Port, deadline.Token);
                stream = new BufferedStream(tcp.GetStream());
                byte[] id = await QueryAsync("*IDN?", deadline.Token);
                if (id.Length == 0 || id[0] == '#' || Encoding.ASCII.GetString(id).Split(',').Length < 4)
                    throw new InvalidDataException("设备没有返回 IEEE 488.2 标准标识。");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { Close(); throw new TimeoutException("SCPI 连接超时。"); }
            catch { Close(); throw; }
        }
        finally { gate.Release(); }
    }
    private void Close() { tcp?.Dispose(); stream = null; tcp = null; }
    public override async ValueTask DisconnectAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try { Close(); } finally { gate.Release(); }
    }
    public override async ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType type, int count, int offset, CancellationToken token)
    {
        Validate(address, type, count, offset);
        await gate.WaitAsync(token);
        byte[] bytes;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeoutMs);
            try { bytes = await QueryAsync(address.Trim(), deadline.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { Close(); throw new TimeoutException("SCPI 查询超时。"); }
            catch { Close(); throw; }
        }
        finally { gate.Release(); }
        if (bytes.Length > 0 && bytes[0] == '#')
        {
            int start = 2 + bytes[1] - '0';
            if (type is not (PlcDataType.ByteArray or PlcDataType.UInt8Array) || (long)offset + count > bytes.Length - start)
                throw new PlcTagException("二进制定长块需要 ByteArray 或 UInt8Array，范围不能超过响应长度。");
            return new PlcReadResult(0, type.ToString(), bytes.AsSpan(start + offset, count).ToArray());
        }
        string response = Encoding.ASCII.GetString(bytes).TrimEnd('\r');
        if (type == PlcDataType.String) return new PlcReadResult(0, type.ToString(), response);
        var sample = new EventSample(PlcDataTypeHelper.IsArray(type) ? JsonSerializer.SerializeToElement(response.Split(',', StringSplitOptions.TrimEntries)) :
            JsonSerializer.SerializeToElement(response.Trim()), DateTime.UtcNow);
        return sample.Read("", type, count, offset);
    }
    private async Task<byte[]> QueryAsync(string query, CancellationToken token)
    {
        var channel = stream ?? throw new IOException("仪器未连接。");
        await channel.WriteAsync(Encoding.ASCII.GetBytes(query + "\n"), token);
        await channel.FlushAsync(token);
        byte[] one = new byte[1];
        async ValueTask<byte> NextByte() { await channel.ReadExactlyAsync(one, token); return one[0]; }
        byte first = await NextByte();
        if (first == '#')
        {
            int digits = await NextByte() - '0';
            if (digits is < 1 or > 9) throw new InvalidDataException("仅支持 IEEE 488.2 定长二进制块。");
            byte[] prefix = new byte[digits];
            await channel.ReadExactlyAsync(prefix, token);
            if (!int.TryParse(Encoding.ASCII.GetString(prefix), NumberStyles.None, CultureInfo.InvariantCulture, out int size) || size > MaxBytes)
                throw new InvalidDataException("SCPI 二进制块长度无效。");
            byte[] result = new byte[2 + digits + size]; result[0] = first; result[1] = (byte)('0' + digits); prefix.CopyTo(result, 2);
            await channel.ReadExactlyAsync(result.AsMemory(2 + digits), token);
            byte next = await NextByte(); if (next == '\r') next = await NextByte();
            if (next != '\n') throw new InvalidDataException("SCPI 二进制块缺少响应结束符。");
            return result;
        }
        using var buffer = new MemoryStream();
        for (byte next = first; next != '\n'; next = await NextByte())
        {
            if (buffer.Length == MaxBytes) throw new InvalidDataException("SCPI 文本响应超过上限。");
            buffer.WriteByte(next);
        }
        return buffer.ToArray();
    }
}
