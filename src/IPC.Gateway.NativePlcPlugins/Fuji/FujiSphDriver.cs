using System.Globalization;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Fuji;

public sealed class FujiSphDriver() : NativeProtocolDriver("native.fuji-sph", "Fuji MICREX-SX SPH Ethernet", 507)
{
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new FujiSphClient(options);

    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var items = base.GetConnectionParameters();
        items.Add(new() { Key = "rack", Label = "CPU", ParameterType = "number", Required = true, Min = 0, Max = 7, DefaultValue = "0" });
        return items;
    }

    public override PlcClientCapabilities GetCapabilities()
    {
        var caps = base.GetCapabilities();
        caps.SupportsBatchRead = true;
        caps.PreferredReadMode = PlcPreferredReadMode.Batch;
        caps.MaxBatchItems = 64;
        return caps;
    }

    public override PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address, PlcDataType dataType, int elementCount, int elementOffset)
    {
        try
        {
            var range = Parse(address, dataType, elementCount, elementOffset);
            return PlcTagValidationResult.Valid(address.Trim().ToUpperInvariant(), range.Area, range.Start);
        }
        catch (PlcTagException e) { return PlcTagValidationResult.Invalid(address, e.Message); }
    }

    internal static NativeReadRange Parse(string address, PlcDataType type, int count, int offset)
    {
        var raw = (address ?? "").Trim().ToUpperInvariant();
        int dot = raw.IndexOf('.');
        if (dot < 1 || !int.TryParse(raw.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int start))
            throw new PlcTagException("富士 SPH 地址格式应为 M1.1000、M3.1 或 M10.0。");
        var area = raw[..dot];
        if (area.StartsWith("%MW", StringComparison.Ordinal)) area = "M" + area[3..];
        if (area is not ("M1" or "M3" or "M10"))
            throw new PlcTagException("富士 SPH 支持标准、保持和系统字存储区。");
        if (type is not (PlcDataType.Int16 or PlcDataType.UInt16 or PlcDataType.Int32 or PlcDataType.UInt32 or
            PlcDataType.Int64 or PlcDataType.UInt64 or PlcDataType.Float or PlcDataType.Double or
            PlcDataType.Int16Array or PlcDataType.UInt16Array or PlcDataType.Int32Array or PlcDataType.UInt32Array or
            PlcDataType.Int64Array or PlcDataType.UInt64Array or PlcDataType.FloatArray or PlcDataType.DoubleArray))
            throw new PlcTagException("富士 SPH 字存储区支持 16/32/64 位数值及其数组。");
        int width = PlcDataTypeHelper.GetElementSize(type) / 2;
        if (offset < 0 || count < 1 || (!PlcDataTypeHelper.IsArray(type) && count != 1) || start + ((long)offset + count) * width > 0x1000000)
            throw new PlcTagException("富士 SPH 地址、元素数量或偏移超出范围。");
        return new(area, start + offset * width, count * width, 2, FujiSphClient.MaxWords);
    }
}
