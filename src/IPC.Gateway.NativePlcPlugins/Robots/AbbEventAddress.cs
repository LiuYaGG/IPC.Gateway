using System.Globalization;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Robots;

internal readonly record struct AbbEventAddress(int Domain, int? Sequence, string Field, PlcDataType Type)
{
    internal bool Localized => Field is "title" or "desc" or "conseqs" or "causes" or "actions";

    internal static AbbEventAddress Parse(string address)
    {
        string[] parts = address.Split('/');
        if (parts.Length is not (3 or 4) || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int domain))
            throw new PlcTagException("ABB 事件域使用控制器定义的非负编号。");
        if (parts.Length == 3 && parts[2] == "COUNT") return new(domain, null, "numevts", PlcDataType.Int32);
        if (parts.Length != 4) throw new PlcTagException("ABB 事件地址示例 ELOG/0/COUNT 或 ELOG/0/LATEST/Title。");
        int? sequence = null;
        if (parts[2] != "LATEST")
        {
            if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int parsed))
                throw new PlcTagException("ABB 事件序号应为非负整数或 LATEST。");
            sequence = parsed;
        }
        (string field, PlcDataType type) = parts[3] switch
        {
            "Sequence" => ("sequence", PlcDataType.Int32),
            "Type" => ("msgtype", PlcDataType.Int32),
            "Code" => ("code", PlcDataType.Int32),
            "Time" => ("tstamp", PlcDataType.String),
            "Source" => ("srcname", PlcDataType.String),
            "Title" => ("title", PlcDataType.String),
            "Description" => ("desc", PlcDataType.String),
            "Consequences" => ("conseqs", PlcDataType.String),
            "Causes" => ("causes", PlcDataType.String),
            "Actions" => ("actions", PlcDataType.String),
            _ => throw new PlcTagException("未知的 ABB 事件日志字段。")
        };
        return new(domain, sequence, field, type);
    }
}
