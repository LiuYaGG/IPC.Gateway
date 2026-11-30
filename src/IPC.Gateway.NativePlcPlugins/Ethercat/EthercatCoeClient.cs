using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Ethercat;

internal sealed class EthercatCoeClient(EthercatCoeDriver driver, PlcConnectionOptions options, CoeSettings settings, ICoeSdoTransport transport)
    : IPlcClient, IPlcBatchReadClient, IPlcClientCapabilityProvider, IHaGuardedWriteClient
{
    private readonly object gate = new();
    public PlcProtocol Protocol => PlcProtocol.Plugin;
    public bool IsConnected { get { lock (gate) return transport.IsOpen; } }
    public PlcClientCapabilities GetCapabilities() => driver.GetCapabilities();
    public void Connect()
    {
        lock (gate)
        {
            if (transport.IsOpen) return;
            try
            {
                transport.Open(settings.Master);
                // Standard CoE device type is a read-only, four-byte entry. Opening the local master
                // alone says nothing about whether this physical slave responds to mailbox requests.
                var deviceType = transport.Upload(settings.Position, new(0x1000, 0), 4);
                if (deviceType.Length != 4) throw new IOException("对象 1000:00 的从站类型长度无效。");
                VerifyIdentity();
            }
            catch
            {
                transport.Dispose();
                throw;
            }
        }
    }
    private void VerifyIdentity()
    {
        void Check(byte subindex, uint? expected)
        {
            if (!expected.HasValue) return;
            var bytes = transport.Upload(settings.Position, new(0x1018, subindex), 4);
            if (bytes.Length != 4 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != expected)
                throw new PlcProtocolException(PlcReadFailureScope.Device, $"从站 {settings.Position} 的 1018:{subindex:X2} 与配置的身份不一致。");
        }
        Check(1, settings.Vendor);
        Check(2, settings.Product);
    }
    public void Disconnect() { lock (gate) transport.Dispose(); }
    public void Dispose() => Disconnect();
    public PlcReadResult Read(string address, PlcDataType type, int count, int offset)
    {
        var first = ReadMany([new(address, type, count, offset)])[0];
        return first.Result ?? throw new PlcProtocolException(first.FailureScope, first.ErrorMessage);
    }
    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests)
    {
        lock (gate)
        {
            EnsureConnected();
            var results = new PlcBatchReadResult[requests.Count];
            var groups = new Dictionary<CoeEntry, List<int>>();
            for (int i = 0; i < requests.Count; i++)
            {
                var req = requests[i];
                var validation = driver.ValidateTag(options, req.Address, req.DataType, req.ElementCount, req.ElementOffset);
                if (!validation.IsValid)
                {
                    results[i] = PlcBatchReadResult.FromFailure(req, validation.ErrorMessage, PlcReadFailureScope.Tag);
                    continue;
                }
                CoeEntry.TryParse(validation.NormalizedAddress, out var entry);
                if (!groups.TryGetValue(entry, out var indices)) groups[entry] = indices = [];
                indices.Add(i);
            }
            foreach (var (entry, indices) in groups)
            {
                byte[] value;
                int capacity = indices.Max(i =>
                {
                    PlcDataType type = requests[i].DataType;
                    return type == PlcDataType.String || PlcDataTypeHelper.IsArray(type) ? IghSdoTransport.MaxEntryBytes : PlcDataTypeHelper.GetElementSize(type);
                });
                try { value = transport.Upload(settings.Position, entry, capacity); }
                catch (PlcTagException e)
                {
                    foreach (var i in indices) results[i] = PlcBatchReadResult.FromFailure(requests[i], e.Message, PlcReadFailureScope.Tag);
                    continue;
                }
                catch (PlcProtocolException) { transport.Dispose(); throw; }
                foreach (var i in indices)
                {
                    var req = requests[i];
                    try { results[i] = PlcBatchReadResult.FromSuccess(req, Decode(req, value)); }
                    catch (PlcTagException e) { results[i] = PlcBatchReadResult.FromFailure(req, e.Message, PlcReadFailureScope.Tag); }
                }
            }
            return results;
        }
    }
    private static PlcReadResult Decode(PlcBatchReadRequest req, byte[] bytes)
    {
        if (req.DataType == PlcDataType.String)
        {
            int end = Array.IndexOf(bytes, (byte)0);
            var text = bytes.AsSpan(0, end < 0 ? bytes.Length : end);
            if (text.ContainsAnyInRange((byte)128, byte.MaxValue)) throw new PlcTagException("此对象不是 ASCII Visible String，请按设备字典使用字节数组。");
            return new(0, req.DataType.ToString(), Encoding.ASCII.GetString(text));
        }
        int width = PlcDataTypeHelper.GetElementSize(req.DataType);
        int start = req.ElementOffset * width;
        int length = req.ElementCount * width;
        if (!PlcDataTypeHelper.IsArray(req.DataType) && bytes.Length != width)
            throw new PlcTagException($"对象长度 {bytes.Length} 字节，与 {req.DataType} 的 {width} 字节不符。");
        if (start + length > bytes.Length || (bytes.Length % width) != 0)
            throw new PlcTagException($"SDO 对象的实际字节数 {bytes.Length} 与数组范围不匹配。");
        return LittleEndianPlcValue.Decode(req.DataType, req.ElementCount, bytes.AsSpan(start, length));
    }
    public void Write(string address, PlcDataType type, string valueText, int offset)
    {
        lock (gate)
        {
            EnsureConnected();
            if (!CoeEntry.TryParse(address, out var entry) || !settings.Writable.TryGetValue(entry, out var allowed) || allowed != type)
                throw new PlcTagException("此对象和数据类型未在设备的可写对象中开放。");
            if (offset != 0) throw new PlcTagException("SDO 下载写整个子项，请使用偏移 0。");
            if (valueText.Length > 4 * IghSdoTransport.MaxEntryBytes) throw new PlcTagException("SDO 写入文本超过支持的长度。");
            try
            {
                VerifyIdentity();
                var original = transport.Upload(settings.Position, entry);
                var bytes = Encode(type, valueText, original.Length);
                PlcHaWrite.BeforeSegment();
                transport.Download(settings.Position, entry, bytes);
            }
            catch (PlcProtocolException) { transport.Dispose(); throw; }
        }
    }
    private static byte[] Encode(PlcDataType type, string value, int length)
    {
        if (type == PlcDataType.String)
        {
            if (value.Length > length || value.Any(c => c is '\0' or > '\x7f')) throw new PlcTagException("Visible String 应为不超过现有对象字节长度的 ASCII 文本。");
            byte[] text = new byte[length];
            Encoding.ASCII.GetBytes(value, text);
            return text;
        }
        string[] parts;
        if (PlcDataTypeHelper.IsArray(type))
        {
            try
            {
                using var doc = JsonDocument.Parse(value);
                if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() * (long)PlcDataTypeHelper.GetElementSize(type) != length)
                    throw new PlcTagException("请以 JSON 数组写入整个 SDO 子项，元素总字节数需等于对象大小。");
                parts = doc.RootElement.EnumerateArray().Select(v => v.ToString()).ToArray();
            }
            catch (JsonException) { throw new PlcTagException("数组值应为 JSON 数组。"); }
        }
        else parts = [value];
        if (parts.Length * PlcDataTypeHelper.GetElementSize(type) != length) throw new PlcTagException("写入数据的类型长度与 SDO 对象长度不符。");
        try { return LittleEndianPlcValue.Encode(type, parts); }
        catch (Exception e) when (e is FormatException or OverflowException) { throw new PlcTagException("写入值超出 SDO 数据类型范围。"); }
    }
    private void EnsureConnected()
    {
        if (!transport.IsOpen) throw new PlcProtocolException(PlcReadFailureScope.Session, "IgH EtherCAT 主站未连接。");
    }
}
