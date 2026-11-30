using System.Buffers.Binary;
using System.Text;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Factory;

internal static class CipIdentity
{
    internal static ushort Attribute(string name, PlcDataType type) => (name.ToUpperInvariant(), type) switch
    {
        ("VENDORID", PlcDataType.UInt16) => 1,
        ("DEVICETYPE", PlcDataType.UInt16) => 2,
        ("PRODUCTCODE", PlcDataType.UInt16) => 3,
        ("REVISION", PlcDataType.String) => 4,
        ("STATUS", PlcDataType.UInt16) => 5,
        ("SERIALNUMBER", PlcDataType.UInt32) => 6,
        ("PRODUCTNAME", PlcDataType.String) => 7,
        _ => 0
    };

    internal static object Decode(ushort attribute, ReadOnlySpan<byte> data)
    {
        if (attribute == 7 && data.Length != 0 && (data.Length == 1 + data[0] ||
            data.Length == 2 + data[0] && (data.Length & 1) == 0 && data[^1] == 0)) return Encoding.ASCII.GetString(data.Slice(1, data[0]));
        if (attribute == 6 && data.Length == 4) return BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (attribute is 1 or 2 or 3 or 5 && data.Length == 2) return BinaryPrimitives.ReadUInt16LittleEndian(data);
        if (attribute == 4 && data.Length == 2) return $"{data[0]}.{data[1]}";
        throw new InvalidDataException("Invalid CIP Identity attribute length.");
    }
}
