using System.Globalization;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Yaskawa;

public sealed class YaskawaMemobusDriver() : NativeProtocolDriver("native.yaskawa-memobus",
    "Yaskawa MP Extended MEMOBUS TCP/UDP", 10001, true, 15, "目标 CPU 号", supportsUdp: true)
{
    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var fields = base.GetConnectionParameters();
        fields.Single(field => field.Key == "rack").Min = 0;
        return fields;
    }

    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new MemobusClient(options);

    public override PlcClientCapabilities GetCapabilities()
    {
        var capabilities = base.GetCapabilities();
        capabilities.PreferredReadMode = PlcPreferredReadMode.Batch;
        capabilities.SupportsBatchRead = true;
        capabilities.MaxBatchItems = 128;
        return capabilities;
    }

    public override PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address, PlcDataType dataType,
        int elementCount, int elementOffset)
    {
        try
        {
            var range = Parse(address, dataType, elementCount, elementOffset);
            return PlcTagValidationResult.Valid(address.Trim().ToUpperInvariant(), range.Area, range.Start);
        }
        catch (PlcTagException error)
        {
            return PlcTagValidationResult.Invalid(address, error.Message);
        }
    }

    internal static NativeReadRange Parse(string address, PlcDataType type, int count, int offset)
    {
        string text = (address ?? "").Trim().ToUpperInvariant();
        int i = 0;
        while (i < text.Length && char.IsAsciiLetter(text[i])) i++;
        string area = text[..i];
        bool bits = area is "COIL" or "INPUT";
        if (!bits && area is not ("HR" or "IR"))
            throw new PlcTagException("Use an Extended MEMOBUS mapped reference, e.g. HR0, IR0, COIL0 or INPUT0.");
        var digits = text.AsSpan(i);
        if (digits.Length == 0 || digits.ContainsAnyExceptInRange('0','9') ||
            !ushort.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out ushort position))
            throw new PlcTagException("MEMOBUS reference address must be a decimal value from 0 to 65535.");
        if (count < 1 || offset < 0 || (!PlcDataTypeHelper.IsArray(type) && (count != 1 || offset != 0)))
            throw new PlcTagException("Scalar points require count 1 and offset 0. Arrays require positive count and nonnegative offset.");
        int width = type switch
        {
            PlcDataType.Bool or PlcDataType.BoolArray when bits => 1,
            PlcDataType.UInt16 or PlcDataType.UInt16Array or PlcDataType.Int16 or PlcDataType.Int16Array when !bits => 1,
            PlcDataType.UInt32 or PlcDataType.UInt32Array or PlcDataType.Int32 or PlcDataType.Int32Array or
                PlcDataType.Float or PlcDataType.FloatArray when !bits => 2,
            PlcDataType.Int64 or PlcDataType.Int64Array or PlcDataType.UInt64 or PlcDataType.UInt64Array or
                PlcDataType.Double or PlcDataType.DoubleArray when !bits => 4,
            _ => throw new PlcTagException($"Type {type} cannot be used with MEMOBUS area {area}.")
        };
        long start = position + (long)offset * width;
        long units = (long)count * width;
        if (start + units > 65536)
            throw new PlcTagException("MEMOBUS reference range exceeds address 65535.");
        return new(area, (int)start, (int)units, bits ? 1 : 2, bits ? 2000 : 508);
    }
}
