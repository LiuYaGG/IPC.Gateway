using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Azbil;

public sealed class CplTcpDriver() : NativeBlockDriver("native.azbil-cpl", "Azbil NX CPL/TCP", 1252, true, 127)
{
    protected override string[] AddressExamples => ["4096"];
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new CplTcpClient(options);
    private protected override NativeReadRange Parse(string address, PlcDataType type, int count, int offset) =>
        CplTcpClient.Address(address, type, count, offset);
    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var parameters = base.GetConnectionParameters();
        parameters.Single(p => p.Key == "rack").Min = 0;
        return parameters;
    }
}

internal sealed class CplTcpClient : NativeBlockClient
{
    private readonly string header;
    public CplTcpClient(PlcConnectionOptions options) : base(options, "Azbil CPL/TCP")
    {
        if (options.Rack is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(options.Rack));
        header = $"\u0002{options.Rack:X2}00X";
    }

    protected override NativeReadRange Parse(string address, PlcDataType type, int count, int offset) => Address(address, type, count, offset);
    internal static NativeReadRange Address(string address, PlcDataType type, int count, int offset)
    {
        string text = (address ?? "").Trim();
        bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (!ushort.TryParse(text.AsSpan(hex ? 2 : 0), hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out var start) ||
            type is not (PlcDataType.Int16 or PlcDataType.UInt16 or PlcDataType.Int16Array or PlcDataType.UInt16Array))
            throw new PlcTagException("CPL/TCP 使用 16 位参数地址及 Int16/UInt16，例如 4096 或 0x1000。");
        return ValidateRange("CPL", start, type, count, offset, 1, 2, 28, 65536);
    }

    protected override async ValueTask<byte[]> ReadBlockAsync(NativeReadRange range, CancellationToken token)
    {
        string payload = await SendAsync($"RD{range.Start:X4}{range.Units:X4}", false, token).ConfigureAwait(false);
        if (payload.Length != range.Units * 4) throw Invalid("Invalid CPL read data length.");
        var bytes = new byte[range.Units * 2];
        for (int i = 0; i < range.Units; i++)
        {
            if (!ushort.TryParse(payload.AsSpan(i * 4, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
                throw Invalid("Invalid CPL read data.");
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), value);
        }
        return bytes;
    }

    protected override async ValueTask WriteBlockAsync(NativeReadRange range, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        var command = new StringBuilder($"WD{range.Start:X4}");
        for (int i = 0; i < data.Length; i += 2)
            command.Append(BinaryPrimitives.ReadUInt16LittleEndian(data.Span[i..]).ToString("X4", CultureInfo.InvariantCulture));
        if ((await SendAsync(command.ToString(), true, token).ConfigureAwait(false)).Length != 0)
            throw Invalid("Unexpected CPL write acknowledgement data.");
    }

    private async ValueTask<string> SendAsync(string command, bool writing, CancellationToken token)
    {
        byte[] prefix = Encoding.ASCII.GetBytes(header + command + "\u0003");
        byte[] request = [.. prefix, .. Encoding.ASCII.GetBytes($"{Checksum(prefix):X2}\r\n")];
        byte[] reply = await ExchangeAsync(request, 10, writing, token).ConfigureAwait(false);
        if (reply.Length < 13 || !reply.AsSpan(0, 6).SequenceEqual(prefix.AsSpan(0, 6)) ||
            reply[^5] != 3 || reply[^2] != 13 || reply[^1] != 10 ||
            !byte.TryParse(reply.AsSpan(reply.Length - 4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var checksum) ||
            Checksum(reply.AsSpan(0, reply.Length - 4)) != checksum)
            throw Invalid("Invalid CPL/TCP response header or checksum.");
        string code = Encoding.ASCII.GetString(reply, 6, 2);
        if (code != "00") throw new PlcProtocolException(PlcReadFailureScope.Tag, $"CPL/TCP {command[..2]} returned {code}.", code);
        return Encoding.ASCII.GetString(reply, 8, reply.Length - 13);
    }

    private static byte Checksum(ReadOnlySpan<byte> bytes)
    {
        byte sum = 0;
        foreach (byte b in bytes) sum = unchecked((byte)(sum - b));
        return sum;
    }
    private static PlcProtocolException Invalid(string message) => new(PlcReadFailureScope.Session, message);
}
