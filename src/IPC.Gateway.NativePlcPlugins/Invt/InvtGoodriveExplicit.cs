using IPC.Gateway.NativePlcPlugins.Factory;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Invt;

public sealed class InvtGoodriveExplicitDriver() : NativeProtocolDriver("native.invt-gd350-explicit", "INVT Goodrive350 EC-TX510 explicit read", 44818)
{
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new InvtExplicitClient(options);
    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var parameters = base.GetConnectionParameters();
        parameters.Add(new() { Key = "driverOptions.inputAssembly", Label = "GD350 输入 Assembly", ParameterType = "select", Options = ["70", "71", "72", "73", "74", "75", "76", "77"], DefaultValue = "70" });
        return parameters;
    }
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => new Dictionary<PlcDataType, string>
    {
        [PlcDataType.String] = "ProductName",
        [PlcDataType.UInt32] = "SerialNumber",
        [PlcDataType.UInt16] = "VendorId",
        [PlcDataType.Bool] = "Fault",
        [PlcDataType.Int16] = "ActualSpeed"
    };
    public override PlcClientCapabilities GetCapabilities()
    {
        var caps = base.GetCapabilities();
        caps.SupportsWrite = false; caps.SupportsBatchRead = true; caps.MaxBatchItems = 512; caps.PreferredReadMode = PlcPreferredReadMode.Batch;
        return caps;
    }
    internal static ushort Identify(string a, PlcDataType t, int count, int offset, int assembly)
    {
        if (string.IsNullOrWhiteSpace(a) || count != 1 || offset != 0) throw new PlcTagException("GD350 显式读取字段要求元素数 1，偏移 0。");
        ushort attr = CipIdentity.Attribute(a, t);
        if (attr == 0) InvtGoodriveInputDriver.Parse(a, t, assembly);
        return attr;
    }
    public override PlcTagValidationResult ValidateTag(PlcConnectionOptions o, string a, PlcDataType t, int n, int offset)
    {
        try { Identify(a, t, n, offset, InvtGoodriveInputDriver.Assembly(o)); return PlcTagValidationResult.Valid(a); }
        catch (Exception e) when (e is PlcTagException or ArgumentException or System.Text.Json.JsonException) { return PlcTagValidationResult.Invalid(a, e.Message); }
    }
}
internal sealed class InvtExplicitClient(PlcConnectionOptions o) : CipAttributeClient(o), IPlcBatchReadClient, IAsyncPlcBatchReadClient
{
    private readonly ushort assembly = (ushort)InvtGoodriveInputDriver.Assembly(o);
    public override ValueTask WriteAsync(string a, PlcDataType t, string v, int offset, CancellationToken ct) =>
        ValueTask.FromException(new PlcTagException("GD350 显式监测仅发送 Get_Attribute_Single 读请求。"));
    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests) => ReadManyAsync(requests, default).AsTask().GetAwaiter().GetResult();
    public override async ValueTask<PlcReadResult> ReadAsync(string a, PlcDataType t, int n, int offset, CancellationToken ct)
    {
        var res = (await ReadManyAsync([new(a, t, n, offset)], ct))[0];
        return res.Result ?? throw new PlcProtocolException(res.FailureScope, res.ErrorMessage);
    }
    public async ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken ct)
    {
        var results = new List<PlcBatchReadResult>(requests.Count);
        // All process fields are in one image. Read (or reject) that image just once in this scan.
        var seen = new Dictionary<ushort, (byte[] Bytes, string? Error)>();
        foreach (var r in requests)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var attr = InvtGoodriveExplicitDriver.Identify(r.Address, r.DataType, r.ElementCount, r.ElementOffset, assembly);
                if (!seen.TryGetValue(attr, out var item))
                {
                    try
                    {
                        var raw = attr == 0 ? await ExchangeAttribute(4, assembly, 3, null, ct) : await ExchangeAttribute(1, 1, attr, null, ct);
                        item = attr == 0 && raw.Length != InvtGoodriveInputDriver.ImageLength(assembly)
                            ? ([], $"Assembly {assembly} 返回 {raw.Length} 字节，与所选 GD350 模式不符。") : (raw, null);
                    }
                    catch (PlcProtocolException ex) when (ex.FailureScope == PlcReadFailureScope.Tag) { item = ([], ex.Message); }
                    seen.Add(attr, item);
                }
                if (item.Error != null) throw new PlcTagException(item.Error);
                object value = attr == 0 ? InvtGoodriveInputDriver.DecodeImage(r.Address, r.DataType, assembly, item.Bytes) : CipIdentity.Decode(attr, item.Bytes);
                results.Add(PlcBatchReadResult.FromSuccess(r, new(0, r.DataType.ToString(), value)));
            }
            catch (PlcTagException ex) { results.Add(PlcBatchReadResult.FromFailure(r, ex.Message, PlcReadFailureScope.Tag)); }
        }
        return results;
    }
}
