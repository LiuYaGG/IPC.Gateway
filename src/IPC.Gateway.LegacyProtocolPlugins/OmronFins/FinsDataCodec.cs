/*----------------------------------------------------------------
* 项目名称 ：IPC.Plc.Communication.OmronFins
* 项目描述 ：
* 类 名 称 ：FinsDataCodec
* 类 描 述 ：
* 所在的域 ：
* 命名空间 ：IPC.Plc.Communication.OmronFins
* 机器名称 ：UNKNOWN 
* CLR 版本 ：10.0.0
* 作    者 ：ipc
* 创建时间 ：2026-06-23 17:52:06
* 更新时间 ：2026-06-23 17:52:06
* 版 本 号 ：v1.0.0.0
*******************************************************************
* Copyright @ ipc 2026. All rights reserved.
*******************************************************************
//----------------------------------------------------------------*/
using System;
using System.Globalization;
using System.IO;
using System.Text;
using IPC.Plc.Communication.Core;

namespace IPC.Plc.Communication.OmronFins
{
    
    
    
    
    
    
    
    
    
    internal static class FinsDataCodec
    {
        public const int DefaultStringBytes = 82;

        public static void EnsureSupportedType(PlcDataType dataType, int elementOffset)
        {
            if (elementOffset < 0)
                throw new ArgumentOutOfRangeException(nameof(elementOffset));
            if (elementOffset != 0 && !PlcDataTypeHelper.IsArray(dataType))
                throw new ArgumentException("FINS 仅数组支持元素偏移，请直接指定起始地址。", nameof(elementOffset));

            switch (GetScalarType(dataType))
            {
                case PlcDataType.Bool:
                case PlcDataType.Int16:
                case PlcDataType.UInt16:
                case PlcDataType.Int32:
                case PlcDataType.UInt32:
                case PlcDataType.Int64:
                case PlcDataType.UInt64:
                case PlcDataType.Float:
                case PlcDataType.Double:
                case PlcDataType.String:
                    return;
                default:
                    throw new NotSupportedException("FINS 不支持数据类型 " + dataType + "，请使用 Bool、16/32/64 位数值、相应数组或字符串。");
            }
        }

        public static bool IsBitType(PlcDataType dataType)
        {
            return dataType == PlcDataType.Bool || dataType == PlcDataType.BoolArray;
        }

        public static PlcDataType GetScalarType(PlcDataType dataType)
        {
            switch (dataType)
            {
                case PlcDataType.BoolArray:
                    return PlcDataType.Bool;
                case PlcDataType.Int16Array:
                    return PlcDataType.Int16;
                case PlcDataType.UInt16Array:
                    return PlcDataType.UInt16;
                case PlcDataType.Int32Array:
                    return PlcDataType.Int32;
                case PlcDataType.UInt32Array:
                    return PlcDataType.UInt32;
                case PlcDataType.Int64Array:
                    return PlcDataType.Int64;
                case PlcDataType.UInt64Array:
                    return PlcDataType.UInt64;
                case PlcDataType.FloatArray:
                    return PlcDataType.Float;
                case PlcDataType.DoubleArray:
                    return PlcDataType.Double;
                default:
                    return dataType;
            }
        }

        public static int GetWordCount(PlcDataType dataType, int elementCount)
        {
            if (dataType == PlcDataType.String)
                return (int)((GetStringByteCount(elementCount) + 1L) / 2);

            return checked((int)(((long)PlcDataTypeHelper.GetElementSize(dataType) * elementCount + 1) / 2));
        }

        public static int GetElementCount(PlcDataType dataType, string writeText, int readCount)
        {
            if (!PlcDataTypeHelper.IsArray(dataType))
                return 1;
            if (!string.IsNullOrWhiteSpace(writeText))
                return SplitValues(writeText).Length;
            return readCount;
        }

        public static int GetWordOffset(PlcDataType dataType, int elementOffset)
        {
            EnsureSupportedType(dataType, elementOffset);
            if (!PlcDataTypeHelper.IsArray(dataType))
                return 0;
            return GetWordCount(GetScalarType(dataType), elementOffset);
        }

        public static object DecodeWords(PlcDataType dataType, byte[] data, int count, FinsDataFormat dataFormat)
        {
            switch (dataType)
            {
                case PlcDataType.Int16:
                    Require(data, 2);
                    return (short)ReadUInt16(data, 0, dataFormat);
                case PlcDataType.UInt16:
                    Require(data, 2);
                    return ReadUInt16(data, 0, dataFormat);
                case PlcDataType.Int32:
                    Require(data, 4);
                    return (int)ReadUInt32(GetElementBytes(data, 0, 4, dataFormat), 0);
                case PlcDataType.UInt32:
                    Require(data, 4);
                    return ReadUInt32(GetElementBytes(data, 0, 4, dataFormat), 0);
                case PlcDataType.Int64:
                    Require(data, 8);
                    return (long)ReadUInt64(GetElementBytes(data, 0, 8, dataFormat), 0);
                case PlcDataType.UInt64:
                    Require(data, 8);
                    return ReadUInt64(GetElementBytes(data, 0, 8, dataFormat), 0);
                case PlcDataType.Float:
                    Require(data, 4);
                    return ReadSingle(GetElementBytes(data, 0, 4, dataFormat), 0);
                case PlcDataType.Double:
                    Require(data, 8);
                    return ReadDouble(GetElementBytes(data, 0, 8, dataFormat), 0);
                case PlcDataType.String:
                    return DecodeString(data, count);
                case PlcDataType.Int16Array:
                    return DecodeArray<short>(data, count, 2, delegate(byte[] b, int o) { return (short)ReadUInt16(b, o, dataFormat); });
                case PlcDataType.UInt16Array:
                    return DecodeArray<ushort>(data, count, 2, delegate(byte[] b, int o) { return ReadUInt16(b, o, dataFormat); });
                case PlcDataType.Int32Array:
                    return DecodeArray<int>(data, count, 4, delegate(byte[] b, int o) { return (int)ReadUInt32(GetElementBytes(b, o, 4, dataFormat), 0); });
                case PlcDataType.UInt32Array:
                    return DecodeArray<uint>(data, count, 4, delegate(byte[] b, int o) { return ReadUInt32(GetElementBytes(b, o, 4, dataFormat), 0); });
                case PlcDataType.Int64Array:
                    return DecodeArray<long>(data, count, 8, delegate(byte[] b, int o) { return (long)ReadUInt64(GetElementBytes(b, o, 8, dataFormat), 0); });
                case PlcDataType.UInt64Array:
                    return DecodeArray<ulong>(data, count, 8, delegate(byte[] b, int o) { return ReadUInt64(GetElementBytes(b, o, 8, dataFormat), 0); });
                case PlcDataType.FloatArray:
                    return DecodeArray<float>(data, count, 4, delegate(byte[] b, int o) { return ReadSingle(GetElementBytes(b, o, 4, dataFormat), 0); });
                case PlcDataType.DoubleArray:
                    return DecodeArray<double>(data, count, 8, delegate(byte[] b, int o) { return ReadDouble(GetElementBytes(b, o, 8, dataFormat), 0); });
                default:
                    throw new NotSupportedException("该数据类型不能按 FINS 字区域解码: " + dataType);
            }
        }

        public static object DecodeBits(PlcDataType dataType, byte[] data, int count)
        {
            if (dataType == PlcDataType.Bool)
            {
                Require(data, 1);
                return data[0] != 0;
            }

            if (dataType == PlcDataType.BoolArray)
            {
                Require(data, count);
                bool[] values = new bool[count];
                for (int i = 0; i < count; i++)
                    values[i] = data[i] != 0;
                return values;
            }

            throw new NotSupportedException("该数据类型不能按 FINS 位区域解码: " + dataType);
        }

        public static byte[] EncodeWords(PlcDataType dataType, string text, FinsDataFormat dataFormat)
        {
            switch (dataType)
            {
                case PlcDataType.Int16:
                    return ApplyDataFormat(GetBytes((ushort)short.Parse(text, CultureInfo.InvariantCulture)), dataFormat);
                case PlcDataType.UInt16:
                    return ApplyDataFormat(GetBytes(ushort.Parse(text, CultureInfo.InvariantCulture)), dataFormat);
                case PlcDataType.Int32:
                    return ApplyDataFormat(GetBytes((uint)int.Parse(text, CultureInfo.InvariantCulture)), dataFormat);
                case PlcDataType.UInt32:
                    return ApplyDataFormat(GetBytes(uint.Parse(text, CultureInfo.InvariantCulture)), dataFormat);
                case PlcDataType.Int64:
                    return ApplyDataFormat(GetBytes((ulong)long.Parse(text, CultureInfo.InvariantCulture)), dataFormat);
                case PlcDataType.UInt64:
                    return ApplyDataFormat(GetBytes(ulong.Parse(text, CultureInfo.InvariantCulture)), dataFormat);
                case PlcDataType.Float:
                    return ApplyDataFormat(GetBytes(float.Parse(text, CultureInfo.InvariantCulture)), dataFormat);
                case PlcDataType.Double:
                    return ApplyDataFormat(GetBytes(double.Parse(text, CultureInfo.InvariantCulture)), dataFormat);
                case PlcDataType.String:
                    return EncodeString(text);
                case PlcDataType.Int16Array:
                    return EncodeArray(SplitValues(text), delegate(string s) { return ApplyDataFormat(GetBytes((ushort)short.Parse(s, CultureInfo.InvariantCulture)), dataFormat); });
                case PlcDataType.UInt16Array:
                    return EncodeArray(SplitValues(text), delegate(string s) { return ApplyDataFormat(GetBytes(ushort.Parse(s, CultureInfo.InvariantCulture)), dataFormat); });
                case PlcDataType.Int32Array:
                    return EncodeArray(SplitValues(text), delegate(string s) { return ApplyDataFormat(GetBytes((uint)int.Parse(s, CultureInfo.InvariantCulture)), dataFormat); });
                case PlcDataType.UInt32Array:
                    return EncodeArray(SplitValues(text), delegate(string s) { return ApplyDataFormat(GetBytes(uint.Parse(s, CultureInfo.InvariantCulture)), dataFormat); });
                case PlcDataType.Int64Array:
                    return EncodeArray(SplitValues(text), delegate(string s) { return ApplyDataFormat(GetBytes((ulong)long.Parse(s, CultureInfo.InvariantCulture)), dataFormat); });
                case PlcDataType.UInt64Array:
                    return EncodeArray(SplitValues(text), delegate(string s) { return ApplyDataFormat(GetBytes(ulong.Parse(s, CultureInfo.InvariantCulture)), dataFormat); });
                case PlcDataType.FloatArray:
                    return EncodeArray(SplitValues(text), delegate(string s) { return ApplyDataFormat(GetBytes(float.Parse(s, CultureInfo.InvariantCulture)), dataFormat); });
                case PlcDataType.DoubleArray:
                    return EncodeArray(SplitValues(text), delegate(string s) { return ApplyDataFormat(GetBytes(double.Parse(s, CultureInfo.InvariantCulture)), dataFormat); });
                default:
                    throw new NotSupportedException("该数据类型不能按 FINS 字区域编码: " + dataType);
            }
        }

        public static byte[] EncodeBits(PlcDataType dataType, string text)
        {
            string[] values = PlcDataTypeHelper.IsArray(dataType) ? SplitValues(text) : new[] { text };
            byte[] result = new byte[values.Length];
            for (int i = 0; i < values.Length; i++)
                result[i] = ParseBool(values[i]) ? (byte)1 : (byte)0;
            return result;
        }

        private static T[] DecodeArray<T>(byte[] data, int count, int elementSize, Func<byte[], int, T> converter)
        {
            Require(data, count * elementSize);
            T[] values = new T[count];
            for (int i = 0; i < count; i++)
                values[i] = converter(data, i * elementSize);
            return values;
        }

        private static byte[] EncodeString(string text)
        {
            if (text == null)
                text = string.Empty;

            byte[] bytes = Encoding.ASCII.GetBytes(text);
            int byteCountWithTerminator = checked(bytes.Length + 1);
            int paddedLength = (byteCountWithTerminator + 1) & ~1;
            byte[] result = new byte[paddedLength];
            Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
            return result;
        }

        private static byte[] GetElementBytes(byte[] data, int offset, int length, FinsDataFormat dataFormat)
        {
            byte[] result = new byte[length];
            Buffer.BlockCopy(data, offset, result, 0, length);
            return ApplyDataFormat(result, dataFormat);
        }

        private static byte[] ApplyDataFormat(byte[] bytes, FinsDataFormat dataFormat)
        {
            if (dataFormat == FinsDataFormat.ABCD)
                return bytes;

            bool swapBytes = dataFormat == FinsDataFormat.BADC || dataFormat == FinsDataFormat.DCBA;
            bool reverseWords = dataFormat == FinsDataFormat.CDAB || dataFormat == FinsDataFormat.DCBA;
            byte[] result = new byte[bytes.Length];
            int wordCount = bytes.Length / 2;
            for (int i = 0; i < wordCount; i++)
            {
                int source = (reverseWords ? wordCount - 1 - i : i) * 2;
                int target = i * 2;
                result[target] = bytes[source + (swapBytes ? 1 : 0)];
                result[target + 1] = bytes[source + (swapBytes ? 0 : 1)];
            }
            return result;
        }

        private static string DecodeString(byte[] data, int maxBytes)
        {
            int limit = GetStringByteCount(maxBytes);
            Require(data, limit);
            int length = 0;
            while (length < limit && data[length] != 0)
                length++;
            return Encoding.ASCII.GetString(data, 0, length);
        }

        private static int GetStringByteCount(int requestedLength)
        {
            return requestedLength > 0 ? requestedLength : DefaultStringBytes;
        }

        private static byte[] EncodeArray(string[] values, Func<string, byte[]> converter)
        {
            MemoryStream stream = new MemoryStream();
            for (int i = 0; i < values.Length; i++)
            {
                byte[] bytes = converter(values[i]);
                stream.Write(bytes, 0, bytes.Length);
            }
            return stream.ToArray();
        }

        private static string[] SplitValues(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return new string[0];

            return text.Split(new[] { ',', ';', '\r', '\n', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static bool ParseBool(string text)
        {
            string value = (text ?? string.Empty).Trim();
            if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("on", StringComparison.OrdinalIgnoreCase))
                return true;
            if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase) || value.Equals("off", StringComparison.OrdinalIgnoreCase))
                return false;
            return bool.Parse(value);
        }

        private static ushort ReadUInt16(byte[] data, int offset)
        {
            Require(data, offset + 2);
            return (ushort)((data[offset] << 8) | data[offset + 1]);
        }

        private static ushort ReadUInt16(byte[] data, int offset, FinsDataFormat dataFormat)
        {
            Require(data, offset + 2);
            return dataFormat == FinsDataFormat.BADC || dataFormat == FinsDataFormat.DCBA
                ? (ushort)((data[offset + 1] << 8) | data[offset])
                : ReadUInt16(data, offset);
        }

        private static uint ReadUInt32(byte[] data, int offset)
        {
            Require(data, offset + 4);
            return (uint)((data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3]);
        }

        private static ulong ReadUInt64(byte[] data, int offset)
        {
            Require(data, offset + 8);
            return ((ulong)ReadUInt32(data, offset) << 32) | ReadUInt32(data, offset + 4);
        }

        private static float ReadSingle(byte[] data, int offset)
        {
            Require(data, offset + 4);
            byte[] bytes = new[] { data[offset + 3], data[offset + 2], data[offset + 1], data[offset] };
            return BitConverter.ToSingle(bytes, 0);
        }

        private static double ReadDouble(byte[] data, int offset)
        {
            Require(data, offset + 8);
            byte[] bytes = new byte[8];
            Buffer.BlockCopy(data, offset, bytes, 0, 8);
            Array.Reverse(bytes);
            return BitConverter.ToDouble(bytes, 0);
        }

        private static byte[] GetBytes(ushort value)
        {
            return new[] { (byte)(value >> 8), (byte)(value & 0xFF) };
        }

        private static byte[] GetBytes(uint value)
        {
            return new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)(value & 0xFF) };
        }

        private static byte[] GetBytes(ulong value)
        {
            byte[] result = new byte[8];
            byte[] high = GetBytes((uint)(value >> 32));
            byte[] low = GetBytes((uint)(value & 0xFFFFFFFF));
            Buffer.BlockCopy(high, 0, result, 0, 4);
            Buffer.BlockCopy(low, 0, result, 4, 4);
            return result;
        }

        private static byte[] GetBytes(float value)
        {
            byte[] bytes = BitConverter.GetBytes(value);
            Array.Reverse(bytes);
            return bytes;
        }

        private static byte[] GetBytes(double value)
        {
            byte[] bytes = BitConverter.GetBytes(value);
            Array.Reverse(bytes);
            return bytes;
        }

        private static void Require(byte[] data, int minLength)
        {
            if (data == null || data.Length < minLength)
                throw new InvalidOperationException("PLC 返回的数据长度不足。");
        }
    }
}
