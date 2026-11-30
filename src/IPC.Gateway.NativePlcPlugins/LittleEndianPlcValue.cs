using System.Buffers.Binary;
using System.Globalization;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins;

internal static class LittleEndianPlcValue
{
    public static PlcReadResult Decode(PlcDataType type, int count, ReadOnlySpan<byte> bytes)
    {
        if (!PlcDataTypeHelper.IsArray(type))
            return new PlcReadResult(0, type.ToString(), ReadElement(type, bytes));

        var array = PlcDataTypeHelper.CreateArray(type, count);
        int width = PlcDataTypeHelper.GetElementSize(type);
        for (int i = 0; i < count; i++)
            array.SetValue(ReadElement(type, bytes.Slice(i * width, width)), i);
        return new PlcReadResult(0, type.ToString(), array);
    }

    private static object ReadElement(PlcDataType type, ReadOnlySpan<byte> value) => type switch
    {
        PlcDataType.Bool or PlcDataType.BoolArray => value[0] != 0,
        PlcDataType.Int8 or PlcDataType.Int8Array => unchecked((sbyte)value[0]),
        PlcDataType.Byte or PlcDataType.ByteArray or PlcDataType.UInt8 or PlcDataType.UInt8Array => value[0],
        PlcDataType.Int16 or PlcDataType.Int16Array => BinaryPrimitives.ReadInt16LittleEndian(value),
        PlcDataType.UInt16 or PlcDataType.UInt16Array => BinaryPrimitives.ReadUInt16LittleEndian(value),
        PlcDataType.Int32 or PlcDataType.Int32Array => BinaryPrimitives.ReadInt32LittleEndian(value),
        PlcDataType.UInt32 or PlcDataType.UInt32Array => BinaryPrimitives.ReadUInt32LittleEndian(value),
        PlcDataType.Int64 or PlcDataType.Int64Array => BinaryPrimitives.ReadInt64LittleEndian(value),
        PlcDataType.UInt64 or PlcDataType.UInt64Array => BinaryPrimitives.ReadUInt64LittleEndian(value),
        PlcDataType.Float or PlcDataType.FloatArray => BinaryPrimitives.ReadSingleLittleEndian(value),
        PlcDataType.Double or PlcDataType.DoubleArray => BinaryPrimitives.ReadDoubleLittleEndian(value),
        _ => throw new PlcTagException($"Unsupported little-endian data type {type}.")
    };

    public static byte[] Encode(PlcDataType type, string[] values)
    {
        int width = PlcDataTypeHelper.GetElementSize(type);
        var bytes = new byte[values.Length * width];
        for (int i = 0; i < values.Length; i++)
        {
            var target = bytes.AsSpan(i * width, width);
            var text = values[i];
            var culture = CultureInfo.InvariantCulture;
            switch (type)
            {
                case PlcDataType.Int8 or PlcDataType.Int8Array:
                    target[0] = unchecked((byte)sbyte.Parse(text, culture)); break;
                case PlcDataType.Byte or PlcDataType.ByteArray or PlcDataType.UInt8 or PlcDataType.UInt8Array:
                    target[0] = byte.Parse(text, culture); break;
                case PlcDataType.Bool or PlcDataType.BoolArray:
                    target[0] = text.ToUpperInvariant() switch {
                        "1" or "ON" or "TRUE" => 1, "0" or "OFF" or "FALSE" => 0,
                        _ => throw new FormatException("Expected a boolean value (0/1, true/false or on/off).")
                    };
                    break;
                case PlcDataType.Int16 or PlcDataType.Int16Array:
                    BinaryPrimitives.WriteInt16LittleEndian(target, short.Parse(text, culture)); break;
                case PlcDataType.UInt16 or PlcDataType.UInt16Array:
                    BinaryPrimitives.WriteUInt16LittleEndian(target, ushort.Parse(text, culture)); break;
                case PlcDataType.Int32 or PlcDataType.Int32Array:
                    BinaryPrimitives.WriteInt32LittleEndian(target, int.Parse(text, culture)); break;
                case PlcDataType.UInt32 or PlcDataType.UInt32Array:
                    BinaryPrimitives.WriteUInt32LittleEndian(target, uint.Parse(text, culture)); break;
                case PlcDataType.Int64 or PlcDataType.Int64Array:
                    BinaryPrimitives.WriteInt64LittleEndian(target, long.Parse(text, culture)); break;
                case PlcDataType.UInt64 or PlcDataType.UInt64Array:
                    BinaryPrimitives.WriteUInt64LittleEndian(target, ulong.Parse(text, culture)); break;
                case PlcDataType.Float or PlcDataType.FloatArray:
                    BinaryPrimitives.WriteSingleLittleEndian(target, float.Parse(text, NumberStyles.Float, culture)); break;
                case PlcDataType.Double or PlcDataType.DoubleArray:
                    BinaryPrimitives.WriteDoubleLittleEndian(target, double.Parse(text, NumberStyles.Float, culture)); break;
                default: throw new PlcTagException($"Unsupported little-endian data type {type}.");
            }
        }
        return bytes;
    }
}
