using System.Text.Json;
using IPC.Plc.Communication.Core;
using Secs4Net;
using static Secs4Net.Item;

namespace IPC.Gateway.EquipmentEventPlugins;

internal sealed partial class SecsClient
{
    public override async ValueTask WriteAsync(string address, PlcDataType type, string valueText, int offset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Validate(address, type, 1, offset);
        if (offset != 0 || address.Contains('#') || valueText.Length > 65536)
            throw new PlcTagException("写入需要完整常量或管理地址，写入文本上限为 64 KiB。");
        var session = gem;
        if (!IsConnected || session == null) throw new IOException("SECS 设备未连接。");
        var key = address.Trim();
        var parts = key.Split(':', 2);
        string id = parts[1];
        string area = parts[0];
        byte function;
        Item body;
        switch (area)
        {
            case "EC":
                RequireAllowed("writableEcids", id);
                function = 15;
                body = L(L(VariableId(id), EncodeConstant(type, valueText)));
                break;
            case "RPT":
                RequireAllowed("managedRptids", id);
                string[] vids = ReadIdList(valueText);
                foreach (var vid in vids) RequireAllowed("managedVids", vid);
                function = 33;
                body = L(U4(0), L(L(VariableId(id), L(vids.Select(VariableId)))));
                break;
            case "LINK":
                RequireAllowed("managedCeids", id);
                string[] reports = ReadIdList(valueText);
                foreach (var report in reports) RequireAllowed("managedRptids", report);
                function = 35;
                body = L(U4(0), L(L(VariableId(id), L(reports.Select(VariableId)))));
                break;
            case "EVENTENABLE":
                RequireAllowed("managedCeids", id);
                if (!bool.TryParse(valueText, out bool enabled)) throw new PlcTagException("写入值应为 true 或 false。");
                function = 37;
                body = L(Boolean(enabled), L(VariableId(id)));
                break;
            default:
                throw new PlcTagException("此 SECS 地址只读。");
        }

        using var request = new SecsMessage(2, function) { SecsItem = body };
        // Secs4Net owns the final socket send lock. This client intentionally does not implement IHaGuardedWriteClient.
        // One request has one device acknowledgement and is never automatically replayed.
        using var reply = await session.SendAsync(request, token);
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (reply.S != 2 || reply.F != function + 1 || reply.SecsItem is not { Format: SecsFormat.Binary, Count: 1 } result)
            throw new IOException($"S2F{function} 没有收到有效的 S2F{function + 1} 应答；设备结果未知。");
        byte ack = result.FirstValue<byte>();
        string ackName = function switch { 15 => "EAC", 33 => "DRACK", 35 => "LRACK", _ => "ERACK" };
        string ackKey = area == "EC" ? "ACK:" + key : key;
        await PostAsync(ackKey, new(JsonSerializer.SerializeToElement(new { Reply = $"S2F{reply.F}", Name = ackName, Code = ack, Accepted = ack == 0 }), DateTime.UtcNow));
        if (ack != 0) throw new PlcTagException($"设备拒绝 S2F{function}，S2F{reply.F} 返回 {ackName}=0x{ack:X2}。");
    }

    private void RequireAllowed(string setting, string id)
    {
        var identifiers = Option(setting, "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (!identifiers.Contains(id, StringComparer.Ordinal))
            throw new PlcTagException($"编号 {id} 未在本设备的 {setting} 中开放。");
    }

    private static string[] ReadIdList(string value)
    {
        try
        {
            using var doc = JsonDocument.Parse(value);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() is < 1 or > 100)
                throw new PlcTagException("需要 1 至 100 个设备编号，空列表可能清空设备已有配置。");
            var result = new List<string>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) throw new PlcTagException("编号应为数字或字符串。");
                var id = item.ToString();
                if (id.Length is < 1 or > 128 || result.Contains(id, StringComparer.Ordinal)) throw new PlcTagException("编号为空、过长或重复。");
                result.Add(id);
            }
            return result.ToArray();
        }
        catch (JsonException) { throw new PlcTagException("设备编号列表需要 JSON 数组，例如 [100,101]。"); }
    }

    private static Item EncodeConstant(PlcDataType type, string text)
    {
        if (type == PlcDataType.String)
        {
            if (text.Any(c => c > 127)) throw new PlcTagException("此设备常量使用 SECS ASCII 文本。");
            return Item.A(text);
        }
        try
        {
            bool array = PlcDataTypeHelper.IsArray(type);
            // PlcTag serializes typed arrays as invariant CSV. Direct calls also accept JSON.
            JsonElement json = !array ? JsonSerializer.SerializeToElement(text)
                : text.TrimStart().StartsWith("[", StringComparison.Ordinal)
                    ? JsonSerializer.Deserialize<JsonElement>(text)
                    : JsonSerializer.SerializeToElement(text.Split(',').Select(part => part.Trim()).ToArray());
            if (array && (json.ValueKind != JsonValueKind.Array || json.GetArrayLength() is < 1 or > 4096))
                throw new PlcTagException("常量数组应包含 1 至 4096 个元素。");
            var parsed = new EventSample(json, DateTime.UtcNow).Read("", type, array ? json.GetArrayLength() : 1, 0).Value;
            // The CLR allows signed and unsigned arrays of the same width to match
            // each other's type patterns. Preserve the configured SECS item format.
            return parsed switch
            {
                bool n => Boolean(n), bool[] n => Boolean(n),
                byte n when type == PlcDataType.Byte => B(n), byte[] n when type == PlcDataType.ByteArray => B(n),
                byte n => U1(n), byte[] n when type == PlcDataType.UInt8Array => U1(n),
                sbyte n => I1(n), sbyte[] n => I1(n),
                ushort n => U2(n), ushort[] n when type == PlcDataType.UInt16Array => U2(n),
                short n => I2(n), short[] n => I2(n),
                uint n => U4(n), uint[] n when type == PlcDataType.UInt32Array => U4(n),
                int n => I4(n), int[] n => I4(n),
                ulong n => U8(n), ulong[] n when type == PlcDataType.UInt64Array => U8(n),
                long n => I8(n), long[] n => I8(n),
                float n when float.IsFinite(n) => F4(n), float[] n when n.All(float.IsFinite) => F4(n),
                double n when double.IsFinite(n) => F8(n), double[] n when n.All(double.IsFinite) => F8(n),
                _ => throw new PlcTagException("设备常量的数据类型或数值无效。")
            };
        }
        catch (JsonException) { throw new PlcTagException("设备常量数组需使用逗号分隔的数值或 JSON 数组。"); }
    }
}
