using System.Globalization;
using System.Net;
using System.Text.Json;
using IPC.Plc.Communication.Core;
using Secs4Net;
using static Secs4Net.Item;

namespace IPC.Gateway.EquipmentEventPlugins;

public sealed class SecsDriver() : EquipmentDriver("equipment.secs-gem", "SECS-II / GEM Host (HSMS-SS)", 5000)
{
    public override IPlcClient CreateClient(PlcConnectionOptions options) => new SecsClient(options, this);
    public override PlcClientCapabilities GetCapabilities()
    {
        var capabilities = base.GetCapabilities();
        capabilities.SupportsBatchRead = true;
        capabilities.SupportsWrite = true;
        capabilities.MaxBatchItems = 100;
        return capabilities;
    }
    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var list = base.GetConnectionParameters();
        var host = list.Single(p => p.Key == "host");
        host.Label = "设备地址或本机监听地址";
        host.HelpText = "Active 填设备的 IP，Passive 填网关本机监听 IP。";
        list.Add(new() { Key = "rack", Label = "SECS 设备 ID", ParameterType = "number", DefaultValue = "0", Min = 0, Max = 32767 });
        list.Add(new() { Key = "driverOptions.hsmsMode", Label = "HSMS 连接模式", ParameterType = "select", Options = ["Active", "Passive"], DefaultValue = "Active" });
        list.Add(new() { Key = "driverOptions.idType", Label = "变量编号格式", ParameterType = "select", Options = ["U4", "U2", "U1", "U8", "I4", "I2", "I1", "I8", "A"], DefaultValue = "U4" });
        list.Add(new() { Key = "driverOptions.writableEcids", Label = "可写设备常量 ECID", Placeholder = "留空关闭，多个编号以逗号分隔" });
        list.Add(new() { Key = "driverOptions.managedRptids", Label = "网关管理的报告 RPTID", Placeholder = "留空关闭，多个编号以逗号分隔" });
        list.Add(new() { Key = "driverOptions.managedCeids", Label = "网关管理的事件 CEID", Placeholder = "留空关闭，多个编号以逗号分隔" });
        list.Add(new() { Key = "driverOptions.managedVids", Label = "可加入报告的 VID", Placeholder = "留空关闭，多个编号以逗号分隔" });
        return list;
    }
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => Enum.GetValues<PlcDataType>()
        .Where(Supported).ToDictionary(x => x, x => x == PlcDataType.String ? "CEID:100" : "SV:100");
    protected override bool ValidAddress(string value, PlcDataType type)
    {
        var (key, pointer) = EventClient.Split(value);
        if (pointer.Length > 0 && !pointer.StartsWith('/')) return false;
        int colon = key.IndexOf(':');
        if (colon <= 0 || colon == key.Length - 1 || key.Length > 128) return false;
        return key[..colon] switch
        {
            "SV" or "EC" => true,
            "SVINFO" or "ECINFO" => pointer.Length > 0 || type == PlcDataType.String,
            "CEID" or "ALID" => pointer.Length > 0 || type == PlcDataType.String,
            "RPT" or "LINK" or "EVENTENABLE" or "ACK" => pointer.Length > 0 || type == PlcDataType.String,
            _ => false
        };
    }
}

internal sealed partial class SecsClient(PlcConnectionOptions options, SecsDriver driver) : EventClient(options, driver),
    IPlcBatchReadClient, IAsyncPlcBatchReadClient
{
    private sealed class SecsLogger : ISecsGemLogger { }
    private HsmsConnection? connection;
    private SecsGem? gem;
    private CancellationTokenSource? lifetime;
    private Task? incoming;
    private volatile bool established;
    public override bool IsConnected => established && connection?.State == ConnectionState.Selected && incoming is { IsCompleted: false };
    protected override bool PollsVariables => true;
    protected override bool IsPolled(string address) => address.StartsWith("SV:", StringComparison.Ordinal) || address.StartsWith("EC:", StringComparison.Ordinal) ||
        address.StartsWith("SVINFO:", StringComparison.Ordinal) || address.StartsWith("ECINFO:", StringComparison.Ordinal);

    public override async ValueTask ConnectAsync(CancellationToken token)
    {
        if (IsConnected) return;
        await DisconnectAsync(token);
        if (Options.Rack is < 0 or > 32767) throw new ArgumentException("SECS 设备 ID 超出范围。");
        if (!IPAddress.TryParse(Options.Host, out var ip)) ip = (await Dns.GetHostAddressesAsync(Options.Host, token)).First();
        string mode = Option("hsmsMode", "Active");
        if (mode is not ("Active" or "Passive")) throw new ArgumentException("HSMS 模式无效。");
        var settings = Microsoft.Extensions.Options.Options.Create(new SecsGemOptions
        {
            DeviceId = (ushort)Options.Rack,
            IpAddress = ip.ToString(),
            Port = Options.Port,
            IsActive = mode == "Active",
            T3 = TimeoutMs,
            T6 = TimeoutMs
        });
        var logger = new SecsLogger();
        try
        {
            connection = new HsmsConnection(settings, logger);
            gem = new SecsGem(settings, connection, logger);
            var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.ConnectionChanged += (_, state) =>
            {
                if (state == ConnectionState.Selected) selected.TrySetResult();
                else { established = false; ClearEvents(); }
            };
            lifetime = new CancellationTokenSource();
            connection.Start(lifetime.Token); connection.LinkTestEnabled = true;
            incoming = ReceiveAsync(gem, lifetime.Token);
            await selected.Task.WaitAsync(TimeSpan.FromMilliseconds(TimeoutMs), token);
            using var request = new SecsMessage(1, 13) { SecsItem = L() };
            using var reply = await gem.SendAsync(request, token);
            // Secs4Net can complete a transaction inline on its single receive loop. Keep user callbacks off it.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (reply.S != 1 || reply.F != 14 || reply.SecsItem is not { Format: SecsFormat.List, Count: 2 } item ||
                item[0].Format != SecsFormat.Binary || item[0].Count != 1 || item[0].FirstValue<byte>() != 0)
                throw new IOException("设备未接受 S1F13 建立通信请求。");
            established = true;
        }
        catch { await DisconnectAsync(default); throw; }
    }
    private async Task ReceiveAsync(SecsGem session, CancellationToken token)
    {
        await foreach (var primary in session.GetPrimaryMessageAsync(token))
        {
            using var message = primary.PrimaryMessage;
            Item? response = null;
            byte function = (byte)(message.F + 1);
            try
            {
                var data = message.SecsItem;
                switch ((message.S, message.F))
                {
                    case (1, 1): response = L(); break;
                    case (1, 13): response = L(B(0), L()); break;
                    case (5, 1) when data is { Format: SecsFormat.List, Count: 3 }:
                        var alarmId = SecsValue.Id(data[1]);
                        if (data[0].Format != SecsFormat.Binary || data[0].Count != 1) throw new InvalidDataException("Invalid ALCD.");
                        byte code = data[0].FirstValue<byte>();
                        await PostAsync("ALID:" + alarmId, new(JsonSerializer.SerializeToElement(new
                        {
                            Active = (code & 128) != 0,
                            Category = code & 127,
                            ALID = alarmId,
                            Text = data[2].GetString()
                        }), DateTime.UtcNow));
                        response = B(0); break;
                    case (6, 11) when data is { Format: SecsFormat.List, Count: 3 }:
                        var eventId = SecsValue.Id(data[1]);
                        await PostAsync("CEID:" + eventId, new(JsonSerializer.SerializeToElement(new
                        {
                            CEID = eventId,
                            DataId = SecsValue.Id(data[0]),
                            Reports = SecsValue.Unpack(data[2])
                        }), DateTime.UtcNow));
                        response = B(0); break;
                    default: function = 0; break;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException or OverflowException or IndexOutOfRangeException or JsonException)
            { function = 0; }
            if (message.ReplyExpected)
            {
                using var ack = new SecsMessage(message.S, function, false) { SecsItem = response };
                await primary.TryReplyAsync(ack, token);
            }
            else response?.Dispose();
        }
    }
    private Item VariableId(string id)
    {
        try
        {
            return Option("idType", "U4") switch
            {
                "A" => Item.A(id),
                "U4" => U4(uint.Parse(id, CultureInfo.InvariantCulture)),
                "U2" => U2(ushort.Parse(id, CultureInfo.InvariantCulture)),
                "U1" => U1(byte.Parse(id, CultureInfo.InvariantCulture)),
                "U8" => U8(ulong.Parse(id, CultureInfo.InvariantCulture)),
                "I4" => I4(int.Parse(id, CultureInfo.InvariantCulture)),
                "I2" => I2(short.Parse(id, CultureInfo.InvariantCulture)),
                "I1" => I1(sbyte.Parse(id, CultureInfo.InvariantCulture)),
                "I8" => I8(long.Parse(id, CultureInfo.InvariantCulture)),
                _ => throw new PlcTagException("无效的变量编号格式。")
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException) { throw new PlcTagException("SECS 变量编号超出所选编号格式。"); }
    }
    public override async ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType type, int count, int offset, CancellationToken token)
    {
        var result = (await ReadManyAsync([new(address, type, count, offset)], token))[0];
        if (!result.Success) throw new PlcProtocolException(result.FailureScope, result.ErrorMessage);
        return result.Result!;
    }
    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests) => ReadManyAsync(requests, default).AsTask().GetAwaiter().GetResult();
    protected override ValueTask<IList<PlcBatchReadResult>> PollAsync(IList<PlcBatchReadRequest> requests, CancellationToken token) => ReadManyAsync(requests, token);
    public async ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var session = gem;
        if (!IsConnected || session == null) throw new IOException("SECS 设备未连接。");
        var results = new PlcBatchReadResult[requests.Count];
        var pending = new List<(int Index, string Key, string Pointer, Item Id)>();
        try
        {
            for (int i = 0; i < requests.Count; i++)
            {
                var q = requests[i];
                try
                {
                    Validate(q.Address, q.DataType, q.ElementCount, q.ElementOffset);
                    var (key, pointer) = Split(q.Address);
                    if (IsPolled(key))
                    {
                        int colon = key.IndexOf(':');
                        pending.Add((i, key[..colon], pointer, VariableId(key[(colon+1)..])));
                    }
                    else results[i] = PlcBatchReadResult.FromSuccess(q, ReadEvent(q.Address, q.DataType, q.ElementCount, q.ElementOffset));
                }
                catch (PlcTagException ex) { results[i] = PlcBatchReadResult.FromFailure(q, ex.Message, PlcReadFailureScope.Tag); }
            }
            foreach (var area in pending.GroupBy(x => x.Key))
                foreach (var batch in area.Chunk(100))
                {
                    (byte stream, byte function) = area.Key switch
                    {
                        "SV" => ((byte)1, (byte)3), "EC" => ((byte)2, (byte)13),
                        "SVINFO" => ((byte)1,(byte)11), _ => ((byte)2,(byte)29)
                    };
                    using var primary = new SecsMessage(stream, function) { SecsItem = L(batch.Select(x => x.Id)) };
                    using var reply = await session.SendAsync(primary, token);
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                    if (reply.S != stream || reply.F != function + 1 || reply.SecsItem is not { Format: SecsFormat.List } root || root.Count != batch.Length)
                        throw new PlcProtocolException(PlcReadFailureScope.Batch, "SECS 批读响应条数或消息类型不匹配。");
                    for (int i = 0; i < batch.Length; i++)
                    {
                        var entry = batch[i]; var q = requests[entry.Index];
                        try
                        {
                            if (root[i] is { Format: SecsFormat.List, Count: 0 }) throw new PlcTagException("设备未识别此 SECS 变量。");
                            if (area.Key is "SVINFO" or "ECINFO" && (root[i].Format != SecsFormat.List || root[i].Count < 1 ||
                                SecsValue.Id(root[i][0]) != SecsValue.Id(entry.Id)))
                                throw new PlcTagException("设备返回的资料编号与请求不匹配。");
                            var sample = new EventSample(JsonSerializer.SerializeToElement(SecsValue.Unpack(root[i], scalar: !PlcDataTypeHelper.IsArray(q.DataType))), DateTime.UtcNow);
                            results[entry.Index] = PlcBatchReadResult.FromSuccess(q, sample.Read(entry.Pointer, q.DataType, q.ElementCount, q.ElementOffset));
                        }
                        catch (Exception ex) when (ex is PlcTagException or InvalidDataException or ArgumentException or JsonException)
                        { results[entry.Index] = PlcBatchReadResult.FromFailure(q, ex.Message, PlcReadFailureScope.Tag); }
                    }
                }
            return results;
        }
        finally { foreach (var entry in pending) entry.Id.Dispose(); }
    }
    public override async ValueTask DisconnectAsync(CancellationToken token)
    {
        established = false; lifetime?.Cancel(); StopMonitors();
        try { if (incoming != null) await incoming; }
        catch (OperationCanceledException) { }
        finally
        {
            gem?.Dispose(); if (connection != null) await connection.DisposeAsync();
            lifetime?.Dispose(); lifetime = null; connection = null; gem = null; incoming = null;
        }
    }
}

internal static class SecsValue
{
    internal static string Id(Item item)
    {
        if (item.Format is SecsFormat.ASCII or SecsFormat.JIS8) return item.GetString();
        if (item.Count != 1 || item.Format is not (SecsFormat.U1 or SecsFormat.U2 or SecsFormat.U4 or SecsFormat.U8 or SecsFormat.I1 or SecsFormat.I2 or SecsFormat.I4 or SecsFormat.I8))
            throw new InvalidDataException("无效的 SECS 编号。");
        return Convert.ToString(Unpack(item), CultureInfo.InvariantCulture)!;
    }
    internal static object Unpack(Item item, int depth = 0, bool scalar = true)
    {
        if (depth > 32 || item.Count > 65536) throw new InvalidDataException("SECS 数据超出网关点位解析范围。");
        object Values<T>() where T : unmanaged, IEquatable<T>
        {
            var values = item.GetMemory<T>();
            if (values.Length == 1 && scalar) return values.Span[0];
            // Byte arrays would be emitted as base64 by System.Text.Json.
            return typeof(T) == typeof(byte) ? item.GetMemory<byte>().ToArray().Select(b => (int)b).ToArray() : values.ToArray();
        }
        return item.Format switch
        {
            SecsFormat.List => item.Items.Select(x => Unpack(x, depth + 1)).ToArray(),
            SecsFormat.ASCII or SecsFormat.JIS8 => item.GetString(),
            SecsFormat.Boolean => Values<bool>(),
            SecsFormat.Binary or SecsFormat.U1 => Values<byte>(),
            SecsFormat.I1 => Values<sbyte>(),
            SecsFormat.I2 => Values<short>(),
            SecsFormat.U2 => Values<ushort>(),
            SecsFormat.I4 => Values<int>(),
            SecsFormat.U4 => Values<uint>(),
            SecsFormat.I8 => Values<long>(),
            SecsFormat.U8 => Values<ulong>(),
            SecsFormat.F4 => Values<float>(),
            SecsFormat.F8 => Values<double>(),
            _ => throw new InvalidDataException("未识别的 SECS 类型。")
        };
    }
}
