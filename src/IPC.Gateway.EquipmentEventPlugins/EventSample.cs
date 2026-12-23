using System.Globalization;
using System.Text.Json;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.EquipmentEventPlugins;

internal sealed record EventSample(JsonElement Value, DateTime TimestampUtc)
{
    public PlcReadResult Read(string pointer, PlcDataType type, int count, int offset)
    {
        var value = Value;
        if (pointer.Length > 0)
        {
            foreach (string part in pointer.Substring(1).Split('/'))
            {
                string name = part.Replace("~1", "/").Replace("~0", "~");
                if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)) value = property;
                else if (value.ValueKind == JsonValueKind.Array && int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index < value.GetArrayLength()) value = value[index];
                else throw new PlcTagException("事件中未找到配置的字段。");
            }
        }
        try
        {
            object result;
            if (PlcDataTypeHelper.IsArray(type))
            {
                if (value.ValueKind != JsonValueKind.Array || (long)offset + count > value.GetArrayLength()) throw new PlcTagException("响应数组长度不足。");
                var array = PlcDataTypeHelper.CreateArray(type, count);
                int index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    if (index >= offset) array.SetValue(Parse(item, array.GetType().GetElementType()!), index - offset);
                    if (++index == offset + count) break;
                }
                result = array;
            }
            else if (type == PlcDataType.String) result = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
            else result = Parse(value, type switch
            {
                PlcDataType.Bool => typeof(bool),
                PlcDataType.UInt8 or PlcDataType.Byte => typeof(byte),
                PlcDataType.Int8 => typeof(sbyte),
                PlcDataType.Int16 => typeof(short),
                PlcDataType.UInt16 => typeof(ushort),
                PlcDataType.Int32 => typeof(int),
                PlcDataType.UInt32 => typeof(uint),
                PlcDataType.Int64 => typeof(long),
                PlcDataType.UInt64 => typeof(ulong),
                PlcDataType.Float => typeof(float),
                PlcDataType.Double => typeof(double),
                _ => throw new PlcTagException("不支持的数据类型。")
            });
            return new PlcReadResult(0, type.ToString(), result) { SourceTimestampUtc = TimestampUtc };
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        { throw new PlcTagException("设备数据格式与标签类型不一致。"); }
    }

    private static object Parse(JsonElement value, Type type)
    {
        string text = value.ToString();
        if (type == typeof(bool) && (text == "0" || text == "1")) return text == "1";
        // Do not interpret comma-separated instrument readings as thousands groups.
        if (type == typeof(float))
        {
            float result = float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (float.IsInfinity(result) || float.IsNaN(result)) throw new FormatException();
            return result;
        }
        if (type == typeof(double))
        {
            double result = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (double.IsInfinity(result) || double.IsNaN(result)) throw new FormatException();
            return result;
        }
        return Convert.ChangeType(text, type, CultureInfo.InvariantCulture);
    }
}
