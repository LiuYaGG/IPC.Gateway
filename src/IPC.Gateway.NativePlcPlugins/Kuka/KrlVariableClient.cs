using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Kuka;

internal sealed class KrlVariableClient(PlcConnectionOptions options, bool unicode)
    : NativeTcpClient(options), IAsyncPlcBatchReadClient, IPlcBatchReadClient
{
    private int nextId;
    private readonly Encoding encoding = unicode ? new UnicodeEncoding(false, false, true) : Encoding.Latin1;

    private byte[] Field(string text)
    {
        if (text.Length > 16000 || (!unicode && text.Any(c => c > 255)))
            throw new PlcTagException("变量值过长或包含该接口不能编码的字符。");
        var result = new byte[2 + encoding.GetByteCount(text)];
        BinaryPrimitives.WriteUInt16BigEndian(result,(ushort)text.Length);
        encoding.GetBytes(text, result.AsSpan(2));
        return result;
    }
    private async ValueTask<byte[]> Exchange(byte operation, byte[] fields, bool write, CancellationToken token)
    {
        ushort id = unchecked((ushort)Interlocked.Increment(ref nextId));
        var request = new byte[5 + fields.Length];
        BinaryPrimitives.WriteUInt16BigEndian(request, id);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2), checked((ushort)(1 + fields.Length)));
        request[4] = operation;
        fields.CopyTo(request,5);
        var frame = await ExchangeCustomAsync(request, write, async (stream, ct) =>
        {
            byte[] header = new byte[4];
            await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            int bytes = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
            if (BinaryPrimitives.ReadUInt16BigEndian(header) != id || bytes < 4)
                throw new InvalidDataException("KRL 响应 ID 或长度无效。");
            var full = new byte[4 + bytes];
            header.CopyTo(full,0);
            await stream.ReadExactlyAsync(full.AsMemory(4), ct).ConfigureAwait(false);
            if (full[4] != operation) throw new InvalidDataException("KRL 响应类型不匹配。");
            return full;
        }, token).ConfigureAwait(false);
        ushort error = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(frame.Length-3));
        if (error != 1 || frame[^1] == 0)
            throw new PlcProtocolException(operation == 6 ? PlcReadFailureScope.Batch : PlcReadFailureScope.Tag, $"KRL 接口返回错误 {error}。", error.ToString());
        return frame[5..^3];
    }
    private string ParseField(byte[] data, ref int offset)
    {
        if (offset + 2 > data.Length) throw new InvalidDataException("KRL 响应缺少长度。");
        int length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset)) * (unicode ? 2 : 1);
        offset += 2;
        if (length > data.Length - offset) throw new InvalidDataException("KRL 响应长度不足。");
        string value = encoding.GetString(data, offset, length);
        offset += length;
        return value;
    }
    private static object ParseValue(PlcDataType type, string text) => type switch
    {
        PlcDataType.Bool => bool.Parse(text), PlcDataType.Int32 => int.Parse(text, CultureInfo.InvariantCulture),
        PlcDataType.Float => float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture), _ => text
    };
    public override async ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType type, int count, int offset, CancellationToken token)
    {
        if (!KrlVariableDriver.Valid(address,type,count,offset)) throw new PlcTagException("KRL 变量定义无效。");
        byte[] payload = await Exchange(unicode ? (byte)4 : (byte)0, Field(address), false, token).ConfigureAwait(false);
        int i = 0;
        var text = ParseField(payload, ref i);
        if (i != payload.Length) throw new InvalidDataException("KRL 响应有多余字段。");
        return new(0,type.ToString(),ParseValue(type,text));
    }
    public override async ValueTask WriteAsync(string address, PlcDataType type, string value, int offset, CancellationToken token)
    {
        if (!KrlVariableDriver.Valid(address,type,1,offset) || value.Any(char.IsControl))
            throw new PlcTagException("KRL 变量写入格式无效。");
        object parsed = ParseValue(type,value);
        string normalized = type switch
        {
            PlcDataType.Bool => (bool)parsed ? "TRUE" : "FALSE",
            PlcDataType.Float when !float.IsFinite((float)parsed) => throw new PlcTagException("KRL REAL 需要有限值。"),
            PlcDataType.String => value, _ => Convert.ToString(parsed,CultureInfo.InvariantCulture)!
        };
        byte[] payload = await Exchange(unicode ? (byte)5 : (byte)1, [..Field(address), ..Field(normalized)],true,token).ConfigureAwait(false);
        int i = 0;
        ParseField(payload,ref i);
        if (i != payload.Length) throw new InvalidDataException("KRL 写入确认长度不匹配。");
    }
    public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests) => ReadManyAsync(requests,default).AsTask().GetAwaiter().GetResult();
    public async ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(IList<PlcBatchReadRequest> requests, CancellationToken token)
    {
        var results = new PlcBatchReadResult[requests.Count];
        var valid = new List<int>();
        for (int i = 0; i < requests.Count; i++)
        {
            var r = requests[i];
            if (KrlVariableDriver.Valid(r.Address,r.DataType,r.ElementCount,r.ElementOffset)) valid.Add(i);
            else results[i] = PlcBatchReadResult.FromFailure(r,"KRL 变量定义无效。",PlcReadFailureScope.Tag);
        }
        try
        {
            foreach (var chunk in valid.Chunk(unicode ? 32 : 1))
            {
                if (chunk.Length == 1)
                {
                    int index = chunk[0];
                    var r = requests[index];
                    try { results[index] = PlcBatchReadResult.FromSuccess(r, await ReadAsync(r.Address,r.DataType,r.ElementCount,r.ElementOffset,token).ConfigureAwait(false)); }
                    catch (Exception e) when (PlcFailureClassifier.Classify(e,PlcReadFailureScope.Tag) == PlcReadFailureScope.Tag)
                    { results[index] = PlcBatchReadResult.FromFailure(r,e.Message,PlcReadFailureScope.Tag); }
                    continue;
                }
                byte[] answer = await Exchange(6, [(byte)chunk.Length, ..chunk.SelectMany(i => Field(requests[i].Address))], false, token).ConfigureAwait(false);
                if (answer.Length == 0 || answer[0] != chunk.Length) throw new InvalidDataException("C3 批读条数不匹配。");
                // Validate the complete reply before exposing any item as a successful read.
                var fields = new (byte Status, string Value)[chunk.Length];
                int position = 1;
                for (int i = 0; i < chunk.Length; i++)
                {
                    if (position >= answer.Length) throw new InvalidDataException("C3 批读条目缺失。");
                    fields[i] = (answer[position++], ParseField(answer, ref position));
                }
                if (position != answer.Length) throw new InvalidDataException("C3 批读有多余条目。");
                for (int i = 0; i < chunk.Length; i++)
                {
                    int index = chunk[i];
                    var (status, value) = fields[i];
                    var r = requests[index];
                    try { results[index] = status == 1 ? PlcBatchReadResult.FromSuccess(r, new(0,r.DataType.ToString(),ParseValue(r.DataType,value)))
                        : PlcBatchReadResult.FromFailure(r,$"KRL 变量读取错误 {status}。", PlcReadFailureScope.Tag); }
                    catch (Exception e) when (e is FormatException or OverflowException)
                    { results[index] = PlcBatchReadResult.FromFailure(r,e.Message,PlcReadFailureScope.Tag); }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception e) { PlcBatchReadResult.FailPending(requests,results,e); }
        return results;
    }
}
