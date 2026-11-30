using System.Globalization;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Panasonic;

public sealed class PanasonicMewtocolDriver() : NativeProtocolDriver(
    "native.panasonic-mewtocol", "Panasonic MEWTOCOL-COM TCP/UDP", 9094, true, supportsUdp: true)
{
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new MewtocolClient(options);

    public override PlcClientCapabilities GetCapabilities()
    {
        var capabilities = base.GetCapabilities();
        capabilities.SupportsBatchRead = true;
        capabilities.PreferredReadMode = PlcPreferredReadMode.Batch;
        capabilities.MaxBatchItems = 128;
        return capabilities;
    }

    public override PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address,
        PlcDataType dataType, int elementCount, int elementOffset)
    {
        try
        {
            var point = MewtocolPoint.Parse(address, dataType, elementCount, elementOffset);
            return PlcTagValidationResult.Valid(address.Trim().ToUpperInvariant(), point.Area, point.Start);
        }
        catch (PlcTagException error)
        {
            return PlcTagValidationResult.Invalid(address, error.Message);
        }
    }
}

internal readonly record struct MewtocolPoint(string Area, int Start, int Units)
{
    public bool IsContact => Area.Length == 1;
    public char WireCode => Area[0];
    public int EndExclusive => Start + Units;
    public int UnitBytes => IsContact ? 1 : 2;
    // 24 words fit a standard frame and keep an array's 32/64-bit elements whole.
    public int MaxReadUnits => IsContact ? 8 : 24;

    public static MewtocolPoint Parse(string address, PlcDataType type, int count, int offset)
    {
        string text = (address ?? "").Trim().ToUpperInvariant();
        bool register = text.StartsWith("DT", StringComparison.Ordinal) ||
            text.StartsWith("LD", StringComparison.Ordinal) || text.StartsWith("FL", StringComparison.Ordinal);
        bool contact = !register && text.Length >= 2 && text[0] is 'X' or 'Y' or 'R' or 'L';
        if (!register && !contact)
            throw new PlcTagException("Expected a MEWTOCOL register (DT, LD, FL) or contact (X, Y, R, L).");

        string area = text[..(register ? 2 : 1)];
        ReadOnlySpan<char> digits = text.AsSpan(area.Length);
        int position;
        if (contact)
        {
            if (digits.Length is < 1 or > 4 || !char.IsAsciiHexDigit(digits[^1]))
                throw new PlcTagException("A MEWTOCOL contact uses a decimal word and a final hexadecimal bit (e.g. R10F).");
            int word = digits.Length == 1 ? 0 : DecimalNumber(digits[..^1]);
            position = word * 16 + int.Parse(digits[^1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }
        else
        {
            if (digits.Length is < 1 or > 5)
                throw new PlcTagException("A MEWTOCOL register number must be between 0 and 99999.");
            position = DecimalNumber(digits);
        }
        if (count < 1 || offset < 0 || (!PlcDataTypeHelper.IsArray(type) && (count != 1 || offset != 0)))
            throw new PlcTagException("Scalar points require count 1 and offset 0. Arrays require positive count and nonnegative offset.");

        int unitsPerElement = type switch
        {
            PlcDataType.Bool or PlcDataType.BoolArray when contact => 1,
            PlcDataType.Int16 or PlcDataType.Int16Array or PlcDataType.UInt16 or PlcDataType.UInt16Array when register => 1,
            PlcDataType.Int32 or PlcDataType.Int32Array or PlcDataType.UInt32 or PlcDataType.UInt32Array or
                PlcDataType.Float or PlcDataType.FloatArray when register => 2,
            PlcDataType.Int64 or PlcDataType.Int64Array or PlcDataType.UInt64 or PlcDataType.UInt64Array or
                PlcDataType.Double or PlcDataType.DoubleArray when register => 4,
            _ => throw new PlcTagException($"Type {type} cannot be used with MEWTOCOL area {area}.")
        };
        long start = position + (long)offset * unitsPerElement;
        long units = (long)count * unitsPerElement;
        if (start + units > (contact ? 16000 : 100000))
            throw new PlcTagException("MEWTOCOL element range exceeds the address area.");
        return new MewtocolPoint(area, (int)start, (int)units);
    }

    private static int DecimalNumber(ReadOnlySpan<char> digits) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int result) &&
        !digits.ContainsAnyExceptInRange('0', '9') ? result : throw new PlcTagException("Invalid MEWTOCOL decimal address.");
}
