using System.Buffers;
using System.Globalization;
using System.Text;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Panasonic;

internal sealed class MewtocolClient : NativeTcpClient, IPlcBatchReadClient, IAsyncPlcBatchReadClient
{
    private readonly string _station;

    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests) =>
        ReadManyAsync(requests, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken token) =>
        NativeRangeBatch.ReadAsync(this, "MEWTOCOL-COM", requests, request =>
        {
            var point = MewtocolPoint.Parse(request.Address, request.DataType, request.ElementCount, request.ElementOffset);
            return new(point.Area, point.Start, point.Units, point.UnitBytes, point.MaxReadUnits);
        }, (range, ct) => ReadAreaAsync(new(range.Area, range.Start, range.Units), ct), token);

    public MewtocolClient(PlcConnectionOptions options) : base(options, supportsUdp: true)
    {
        if (options.Rack is < 1 or > 99)
            throw new ArgumentOutOfRangeException(nameof(options.Rack), "MEWTOCOL station must be between 1 and 99.");
        _station = options.Rack.ToString("D2", CultureInfo.InvariantCulture);
    }

    public override async ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType dataType, int elementCount,
        int elementOffset, CancellationToken cancellationToken)
    {
        var point = MewtocolPoint.Parse(address, dataType, elementCount, elementOffset);
        var bytes = await ReadAreaAsync(point, cancellationToken).ConfigureAwait(false);
        return LittleEndianPlcValue.Decode(dataType, elementCount, bytes);
    }

    private async ValueTask<byte[]> ReadAreaAsync(MewtocolPoint point, CancellationToken token)
    {
        var buffer = new byte[point.Units * point.UnitBytes];
        for (int start = 0; start < point.Units;)
        {
            int count = Math.Min(point.Units - start, point.MaxReadUnits);
            int position = point.Start + start;
            string command = point.IsContact ? ContactCommand("RC", point.WireCode, position, count, null, 0)
                : RegisterCommand("RD", point.WireCode, position, count);
            string payload = await SendAsync(command, false, token).ConfigureAwait(false);
            if (point.IsContact)
            {
                if (payload.Length != count || payload.AsSpan().ContainsAnyExcept('0', '1'))
                    throw new PlcProtocolException(PlcReadFailureScope.Session, "MEWTOCOL contact payload is invalid.");
                for (int i = 0; i < count; i++)
                    buffer[start + i] = (byte)(payload[i] - '0');
            }
            else
            {
                if (payload.Length != count * 4 ||
                    Convert.FromHexString(payload, buffer.AsSpan(start * 2), out _, out _) != OperationStatus.Done)
                    throw new PlcProtocolException(PlcReadFailureScope.Session, "MEWTOCOL register payload is invalid.");
            }
            start += count;
        }
        return buffer;
    }

    public override async ValueTask WriteAsync(string address, PlcDataType dataType, string valueText,
        int elementOffset, CancellationToken cancellationToken)
    {
        string[] values = PlcDataTypeHelper.IsArray(dataType)
            ? valueText.Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)
            : [valueText.Trim()];
        var point = MewtocolPoint.Parse(address, dataType, values.Length, elementOffset);
        if (point.Area == "X")
            throw new PlcTagException("MEWTOCOL external input X is read-only.");
        byte[] bytes = LittleEndianPlcValue.Encode(dataType, values);
        // A '%' frame including CR can carry up to 118 characters. A register write
        // uses 20 fixed characters and four per word; 24 words also align 64-bit values.
        int maxUnits = point.IsContact ? 8 : 24;
        for (int start = 0; start < point.Units;)
        {
            int count = Math.Min(point.Units - start, maxUnits);
            string command = point.IsContact
                ? ContactCommand("WC", point.WireCode, point.Start + start, count, bytes, start)
                : RegisterCommand("WD", point.WireCode, point.Start + start, count) +
                    Convert.ToHexString(bytes, start * 2, count * 2);
            string payload = await SendAsync(command, true, cancellationToken).ConfigureAwait(false);
            if (payload.Length != 0)
                throw new PlcProtocolException(PlcReadFailureScope.Session, "MEWTOCOL write acknowledgment contains unexpected data.");
            start += count;
        }
    }

    private static string RegisterCommand(string operation, char code, int start, int count) =>
        FormattableString.Invariant($"{operation}{code}{start:D5}{start + count - 1:D5}");

    private static string ContactCommand(string operation, char code, int start, int count, byte[]? values, int offset)
    {
        var command = new StringBuilder(operation);
        command.Append(count == 1 ? "S" : "P" + count.ToString(CultureInfo.InvariantCulture));
        for (int i = 0; i < count; i++)
        {
            int contact = start + i;
            command.Append(code).Append((contact / 16).ToString("D3", CultureInfo.InvariantCulture))
                .Append((contact % 16).ToString("X1", CultureInfo.InvariantCulture));
            if (values != null)
                command.Append(values[offset + i] == 0 ? '0' : '1');
        }
        return command.ToString();
    }

    private async ValueTask<string> SendAsync(string command, bool writing, CancellationToken cancellationToken)
    {
        string body = "%" + _station + "#" + command;
        byte[] request = Encoding.ASCII.GetBytes(body + Checksum(body).ToString("X2", CultureInfo.InvariantCulture) + "\r");
        byte[] response = await ExchangeAsync(request, 13, writing, cancellationToken).ConfigureAwait(false);
        if (response.Length is < 9 or > 118 || response[^1] != 13 || response.AsSpan().ContainsAnyInRange((byte)128, byte.MaxValue))
            throw new PlcProtocolException(PlcReadFailureScope.Session, "Invalid MEWTOCOL response frame.");
        string reply = Encoding.ASCII.GetString(response, 0, response.Length - 3);
        if (!reply.StartsWith("%" + _station, StringComparison.Ordinal))
            throw new PlcProtocolException(PlcReadFailureScope.Session, "MEWTOCOL response station or header mismatch.");
        if (!byte.TryParse(response.AsSpan(response.Length - 3, 2), NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out var received) || Checksum(reply) != received)
            throw new PlcProtocolException(PlcReadFailureScope.Session, "MEWTOCOL response BCC mismatch.");
        if (reply[3] == '!' && reply.Length == 6 &&
            byte.TryParse(reply.AsSpan(4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
        {
            var scope = code is >= 0x60 and <= 0x67 ? PlcReadFailureScope.Tag : PlcReadFailureScope.Device;
            throw new PlcProtocolException(scope, $"MEWTOCOL {command[..2]} returned error 0x{code:X2}.", $"0x{code:X2}");
        }
        if (reply[3] != '$' || !reply.AsSpan(4, 2).SequenceEqual(command.AsSpan(0, 2)))
            throw new PlcProtocolException(PlcReadFailureScope.Session, "Unexpected MEWTOCOL response command.");
        return reply[6..];
    }

    private static byte Checksum(string payload)
    {
        byte bcc = 0;
        foreach (char value in payload)
            bcc ^= (byte)value;
        return bcc;
    }
}
