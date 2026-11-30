using System.Globalization;
using System.Text;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Keyence;

internal sealed partial class KeyenceKvClient(PlcConnectionOptions options) : NativeTcpClient(options, supportsUdp: true),
    IAsyncPlcBatchReadClient, IPlcBatchReadClient
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public override async ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType dataType, int elementCount,
        int elementOffset, CancellationToken cancellationToken)
    {
        var spec = KeyenceAddress.Parse(address, dataType, elementCount, elementOffset);
        var tokens = await ReadTokensAsync(spec, elementCount, cancellationToken).ConfigureAwait(false);
        return Decode(dataType, tokens, 0, elementCount);
    }

    private async ValueTask<string[]> ReadTokensAsync(KeyenceAddress spec, int count, CancellationToken token)
    {
        var values = new string[count];
        for (int offset = 0; offset < count;)
        {
            int length = Math.Min(spec.MaxElementsPerCommand, count - offset);
            string address = spec.WireAddress(spec.Position + offset * spec.Width);
            string command = length == 1 ? $"RD {address}" : FormattableString.Invariant($"RDS {address} {length}");
            string reply = await CommandAsync(command, false, token).ConfigureAwait(false);
            string[] fields = reply.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != length)
                throw new PlcProtocolException(PlcReadFailureScope.Batch, "KV response contains an unexpected number of values.");
            fields.CopyTo(values, offset);
            offset += length;
        }
        return values;
    }

    public override async ValueTask WriteAsync(string address, PlcDataType dataType, string valueText,
        int elementOffset, CancellationToken cancellationToken)
    {
        string[] input = PlcDataTypeHelper.IsArray(dataType)
            ? valueText.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            : [valueText.Trim()];
        var spec = KeyenceAddress.Parse(address, dataType, input.Length, elementOffset);
        // Validate every value before the first write in a multi-frame operation.
        var fields = Array.ConvertAll(input, value => EncodeValue(dataType, value));
        for (int offset = 0; offset < fields.Length;)
        {
            int length = Math.Min(spec.MaxElementsPerCommand, fields.Length - offset);
            string device = spec.WireAddress(spec.Position + offset * spec.Width);
            string command = length == 1 ? $"WR {device} {fields[offset]}"
                : FormattableString.Invariant($"WRS {device} {length} {string.Join(" ", fields, offset, length)}");
            string reply = await CommandAsync(command, true, cancellationToken).ConfigureAwait(false);
            if (reply != "OK")
                throw new PlcProtocolException(PlcReadFailureScope.Batch, "KV write acknowledgement is invalid.");
            offset += length;
        }
    }

    private async ValueTask<string> CommandAsync(string command, bool writing, CancellationToken token)
    {
        byte[] response = await ExchangeAsync(Encoding.ASCII.GetBytes(command + "\r"), (byte)'\n', writing, token)
            .ConfigureAwait(false);
        if (response.Length < 3 || response[^2] != '\r')
            throw new PlcProtocolException(PlcReadFailureScope.Batch, "KV response must end with CR LF.");
        string reply = Encoding.ASCII.GetString(response, 0, response.Length - 2);
        if (reply.Length == 2 && reply[0] == 'E' && char.IsAsciiDigit(reply[1]))
        {
            // E0/E1 can apply to a single device address or a consecutive range.
            var scope = reply is "E0" or "E1" or "E4" or "E6" ? PlcReadFailureScope.Tag : PlcReadFailureScope.Device;
            throw new PlcProtocolException(scope, "KV Host Link PLC returned " + reply + ".", reply);
        }
        return reply;
    }

    private static PlcReadResult Decode(PlcDataType type, string[] fields, int offset, int count)
    {
        object value;
        try
        {
            if (PlcDataTypeHelper.IsArray(type))
            {
                var values = PlcDataTypeHelper.CreateArray(type, count);
                for (int i = 0; i < count; i++) values.SetValue(DecodeValue(type, fields[offset + i]), i);
                value = values;
            }
            else value = DecodeValue(type, fields[offset]);
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            throw new PlcProtocolException(PlcReadFailureScope.Tag, "Invalid value in KV response.", innerException: error);
        }
        return new PlcReadResult(0, type.ToString(), value);
    }

    private static object DecodeValue(PlcDataType type, string value) => type switch
    {
        PlcDataType.Bool or PlcDataType.BoolArray => value switch { "0" => false, "1" => true, _ => throw new FormatException() },
        PlcDataType.Int16 or PlcDataType.Int16Array => short.Parse(value, NumberStyles.AllowLeadingSign, Invariant),
        PlcDataType.UInt16 or PlcDataType.UInt16Array => ushort.Parse(value, NumberStyles.None, Invariant),
        PlcDataType.Int32 or PlcDataType.Int32Array => int.Parse(value, NumberStyles.AllowLeadingSign, Invariant),
        PlcDataType.UInt32 or PlcDataType.UInt32Array => uint.Parse(value, NumberStyles.None, Invariant),
        PlcDataType.Float or PlcDataType.FloatArray => BitConverter.UInt32BitsToSingle(uint.Parse(value, NumberStyles.None, Invariant)),
        _ => throw new ArgumentException("Unsupported KV data type.")
    };

    private static string EncodeValue(PlcDataType type, string text)
    {
        if (type is PlcDataType.Bool or PlcDataType.BoolArray && bool.TryParse(text, out bool bit))
            return bit ? "1" : "0";
        if (type is PlcDataType.Float or PlcDataType.FloatArray)
            return BitConverter.SingleToUInt32Bits(float.Parse(text, NumberStyles.Float, Invariant)).ToString(Invariant);
        object value = DecodeValue(type, text);
        return value is bool boolean ? boolean ? "1" : "0" : Convert.ToString(value, Invariant)!;
    }
}
