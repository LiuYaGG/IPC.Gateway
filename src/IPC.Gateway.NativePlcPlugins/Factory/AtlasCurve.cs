using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Factory;

internal static class AtlasCurve
{
    internal static readonly string[] Names = ["", "Angle", "Torque", "Current", "Gradient", "Stroke", "Force"];
    internal static readonly Dictionary<string, PlcDataType> Fields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ResultId"] = PlcDataType.UInt64,
        ["Timestamp"] = PlcDataType.String,
        ["Count"] = PlcDataType.UInt32,
        ["UnitCode"] = PlcDataType.UInt32,
        ["Transducer"] = PlcDataType.UInt32,
        ["Bytes"] = PlcDataType.ByteArray,
        ["Values"] = PlcDataType.DoubleArray,
        ["ResolutionJson"] = PlcDataType.String,
        ["ParametersJson"] = PlcDataType.String,
        ["RequestMid"] = PlcDataType.String,
        ["ObjectId"] = PlcDataType.UInt32,
        ["ObjectType"] = PlcDataType.UInt32,
        ["ReferenceObjectId"] = PlcDataType.UInt32,
        ["PlotCount"] = PlcDataType.UInt32
    };
    internal static readonly Dictionary<string, PlcDataType> AlarmFields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Code"] = PlcDataType.String,
        ["Event"] = PlcDataType.String,
        ["Active"] = PlcDataType.Bool,
        ["Timestamp"] = PlcDataType.String,
        ["ControllerReady"] = PlcDataType.Bool,
        ["ToolReady"] = PlcDataType.Bool
    };
    internal static string SubscriptionData(int[] types, string revision)
    {
        string extra = "0" + new string(' ', 29) + types.Length.ToString("D2", CultureInfo.InvariantCulture) +
            string.Concat(types.Select(x => x.ToString("D3", CultureInfo.InvariantCulture)));
        return "0900" + revision + extra.Length.ToString("D2", CultureInfo.InvariantCulture) + extra;
    }
    internal static (string Group, Dictionary<string, object> Fields) Decode(string frame, string format)
    {
        var revision = frame[8..11] switch { "001" or "000" or "   " => 1, "002" => 2, "003" => 3, _ => throw new InvalidDataException("MID 0900 曲线版本不受支持。") };
        int pos = 20;
        string Text(int length)
        {
            if (length > frame.Length - pos) throw new InvalidDataException("MID 0900 变长字段越界。");
            string value = frame.Substring(pos, length); pos += length; return value;
        }
        int Num(int n) => int.TryParse(Text(n), NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : throw new InvalidDataException("MID 0900 数字字段无效。");
        string id = Text(10);
        if (!ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong number)) throw new InvalidDataException("曲线结果 ID 无效。");
        string timestamp = Text(19);
        var fields = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["ResultId"] = number, ["Timestamp"] = timestamp };
        if (revision == 3)
        {
            fields["ObjectId"] = (uint)Num(4);
            fields["ObjectType"] = (uint)Num(1);
            fields["ReferenceObjectId"] = (uint)Num(4);
        }
        var parameters = new List<object>();
        double? coefficient = null;
        bool multiply = false;
        void Parameters(string scope)
        {
            int count = Num(3);
            for (int i = 0; i < count; i++)
            {
                int pid = Num(5), length = Num(3), type = Num(2), unit = Num(3), step = Num(4); string value = Text(length);
                parameters.Add(new { scope, pid, type, unit, step, value });
                if (pid is 2213 or 2214)
                {
                    if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var k) || !double.IsFinite(k) || (pid == 2213 && k == 0))
                        throw new InvalidDataException("曲线系数无效。");
                    if (coefficient != null && (coefficient != k || multiply != (pid == 2214))) throw new InvalidDataException("曲线系数冲突。");
                    coefficient = k; multiply = pid == 2214;
                }
            }
        }
        Parameters("result");
        int trace = Num(2);
        if (revision == 3) fields["PlotCount"] = (uint)Num(2);
        fields["Transducer"] = (uint)Num(2);
        fields["UnitCode"] = (uint)Num(3);
        if (revision >= 2) fields["RequestMid"] = Text(4);
        if (trace is < 1 or > 6) throw new InvalidDataException("曲线类型无效。");
        Parameters("trace");
        var resolutions = new List<object>();
        int segments = Num(3);
        for (int i = 0; i < segments; i++)
        {
            int first = Num(5), last = Num(5), length = Num(3), type = Num(2), unit = Num(3);
            if (last < first) throw new InvalidDataException("时间分段索引无效。");
            resolutions.Add(new { first, last, type, unit, value = Text(length) });
        }
        int count = Num(5);
        if (Text(1) != "\0" || frame.Length - pos != count * 2) throw new InvalidDataException("曲线采样数、分隔符或二进制长度不符。");
        byte[] bytes = Encoding.Latin1.GetBytes(frame[pos..]);
        fields["Count"] = (uint)count;
        fields["Bytes"] = bytes;
        fields["ParametersJson"] = JsonSerializer.Serialize(parameters);
        fields["ResolutionJson"] = JsonSerializer.Serialize(resolutions);
        if (format != "RawOnly" && coefficient.HasValue)
        {
            var values = new double[count];
            for (int i = 0; i < count; i++)
            {
                var encoded = bytes.AsSpan(2 * i, 2);
                int raw = format switch
                {
                    "Int16LE" => BinaryPrimitives.ReadInt16LittleEndian(encoded),
                    "Int16BE" => BinaryPrimitives.ReadInt16BigEndian(encoded),
                    "UInt16LE" => BinaryPrimitives.ReadUInt16LittleEndian(encoded),
                    "UInt16BE" => BinaryPrimitives.ReadUInt16BigEndian(encoded),
                    _ => throw new InvalidDataException("曲线字节序无效。")
                };
                values[i] = multiply ? raw * coefficient.Value : raw / coefficient.Value;
            }
            fields["Values"] = values;
        }
        return ("Trace." + Names[trace], fields);
    }
    internal static Dictionary<string, object> Alarm(string frame)
    {
        string mid = frame.Substring(4, 4);
        int pos = 20;
        string Field(int id, int size)
        {
            if (pos + 2 + size > frame.Length || frame.Substring(pos, 2) != id.ToString("D2", CultureInfo.InvariantCulture))
                throw new InvalidDataException("报警字段长度或编号无效。");
            string result = frame.Substring(pos + 2, size); pos += 2 + size; return result;
        }
        static bool Bit(string text) => text switch { "0" => false, "1" => true, _ => throw new InvalidDataException("无效的报警状态。") };
        if (frame[8..11] is not ("001" or "000" or "   ")) throw new InvalidDataException("报警上报需要 revision 1。");
        if (mid == "0074" && frame.Length == 24) return new(StringComparer.OrdinalIgnoreCase) { ["Event"] = "Acknowledged", ["Code"] = frame[20..].Trim() };
        bool status = mid == "0076";
        if (frame.Length != (status ? 56 : 53)) throw new InvalidDataException("报警帧长度不符。");
        int index = 1;
        bool active = !status || Bit(Field(index++, 1));
        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["Event"] = status ? "Status" : "Occurred", ["Active"] = active, ["Code"] = Field(index++, 4).Trim() };
        string controller = Field(index++, 1), tool = Field(index++, 1);
        if (!string.IsNullOrWhiteSpace(controller)) result["ControllerReady"] = Bit(controller);
        if (!string.IsNullOrWhiteSpace(tool)) result["ToolReady"] = Bit(tool);
        result["Timestamp"] = Field(index, 19).Trim(); return result;
    }
}
