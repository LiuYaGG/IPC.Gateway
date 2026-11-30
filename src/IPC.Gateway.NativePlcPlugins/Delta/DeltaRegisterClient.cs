using IPC.Gateway.NativePlcPlugins.Factory;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Delta;

internal sealed partial class DeltaRegisterClient(PlcConnectionOptions options) : CipAttributeClient(options), IAsyncPlcBatchReadClient, IPlcBatchReadClient
{
    public override async ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType type, int count, int offset, CancellationToken token)
    {
        var point = DeltaRegisterDriver.Parse(address, type, count, offset);
        int element = PlcDataTypeHelper.GetElementSize(type);
        var result = new byte[element * count];
        for (int i = 0; i < count; i++)
        {
            byte[] payload = await ExchangeAttribute(point.Class, point.Instance, checked((ushort)(point.Attribute + i)), null, token).ConfigureAwait(false);
            if (payload.Length != point.WireWidth) throw new PlcTagException($"台达返回 {payload.Length} 字节，预期 {point.WireWidth}。");
            if (type is PlcDataType.Bool or PlcDataType.BoolArray) result[i] = payload.Any(b => b != 0) ? (byte)1 : (byte)0;
            else payload.CopyTo(result, element * i);
        }
        return LittleEndianPlcValue.Decode(type, count, result);
    }
    public override async ValueTask WriteAsync(string address, PlcDataType type, string text, int offset, CancellationToken token)
    {
        var values = PlcDataTypeHelper.IsArray(type)
            ? text.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries) : [text.Trim()];
        var point = DeltaRegisterDriver.Parse(address, type, values.Length, offset);
        if (point.ReadOnly) throw new PlcTagException("该台达对象只支持读取。");
        var buffer = LittleEndianPlcValue.Encode(type, values);
        int width = PlcDataTypeHelper.GetElementSize(type);
        for (int i = 0; i < values.Length; i++)
        {
            var data = new byte[point.WireWidth];
            buffer.AsSpan(i * width, width).CopyTo(data);
            var reply = await ExchangeAttribute(point.Class, point.Instance, checked((ushort)(point.Attribute + i)), data, token).ConfigureAwait(false);
            if (reply.Length != 0) throw new PlcTagException("台达写入确认包含意外数据。");
        }
    }
}
