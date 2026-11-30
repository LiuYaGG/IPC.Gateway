using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.LsElectric;

public sealed class XgtDriver() : NativeBlockDriver("native.ls-xgt", "LS ELECTRIC XGT FEnet TCP/UDP", 2004, supportsUdp: true)
{
    protected override string[] AddressExamples => ["%MX10", "%MB100", "%DW100", "%DD100", "%DL100"];
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new XgtClient(options);
    private protected override NativeReadRange Parse(string address, PlcDataType type, int count, int offset) =>
        XgtClient.Address(address, type, count, offset);

    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var parameters = base.GetConnectionParameters();
        parameters.Single(p => p.Key == "port").UdpDefaultPort = 2005;
        parameters.Add(new() { Key = "driverOptions.xgtCpu", Label = "CPU 系列", ParameterType = "select",
            DefaultValue = "XGK", Options = ["XGK", "XGI", "XGR", "XGB-MK", "XGB-IEC", "Legacy"] });
        return parameters;
    }
}

internal sealed class XgtClient(PlcConnectionOptions options) : NativeBlockClient(options, "XGT", true)
{
    private int sequence;
    private readonly byte cpu = CpuCode(options.DriverOptionsJson);

    private static byte CpuCode(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return 0xA0;
        using var options = JsonDocument.Parse(json);
        if (!options.RootElement.TryGetProperty("xgtCpu", out var cpu)) return 0xA0;
        return cpu.GetString() switch
        {
            "XGK" => 0xA0, "XGI" => 0xA4, "XGR" => 0xA8, "XGB-MK" => 0xB0, "XGB-IEC" => 0xB4, "Legacy" => 0,
            _ => throw new ArgumentException("未知的 XGT CPU 系列。")
        };
    }
    protected override NativeReadRange Parse(string address, PlcDataType type, int count, int offset) => Address(address, type, count, offset);

    internal static NativeReadRange Address(string address, PlcDataType type, int count, int offset)
    {
        string text = (address ?? "").Trim().ToUpperInvariant();
        if (text.Length < 4 || text[0] != '%' || !"PMKFLTCDN".Contains(text[1]) ||
            !int.TryParse(text.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out int number))
            throw new PlcTagException("XGT 地址示例：%MX10、%MB20、%DW100、%DD50、%DL25。");
        int width = text[2] switch { 'X' or 'B' => 1, 'W' => 2, 'D' => 4, 'L' => 8, _ => 0 };
        bool bit = text[2] == 'X';
        if (type is PlcDataType.String or PlcDataType.Coil or PlcDataType.CoilArray or PlcDataType.DiscreteInput or PlcDataType.DiscreteInputArray ||
            bit != (type is PlcDataType.Bool or PlcDataType.BoolArray) || width != PlcDataTypeHelper.GetElementSize(type))
            throw new PlcTagException("XGT 地址中的 X/B/W/D/L 必须与配置的数据宽度一致。");
        long start = (long)number * width;
        if (start >= int.MaxValue) throw new PlcTagException("XGT 地址超出范围。");
        return ValidateRange($"%{text[1]}{(bit ? 'X' : 'B')}", (int)start, type, count, offset, width, 1, bit ? 16 : 256, int.MaxValue);
    }

    protected override ValueTask<byte[]> ReadBlockAsync(NativeReadRange range, CancellationToken token) =>
        TransferAsync(range, default, token);
    protected override async ValueTask WriteBlockAsync(NativeReadRange range, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        _ = await TransferAsync(range, data, token).ConfigureAwait(false);
    }

    private async ValueTask<byte[]> TransferAsync(NativeReadRange range, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        bool write = !data.IsEmpty, bits = range.Area.EndsWith('X');
        int blocks = bits ? range.Units : 1;
        ushort id = unchecked((ushort)Interlocked.Increment(ref sequence));
        var command = (ushort)(write ? 0x58 : 0x54);
        ushort datatype = (ushort)(bits ? 0 : 0x14);
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body, Encoding.ASCII, true);
        writer.Write(command);
        writer.Write(datatype);
        writer.Write((ushort)0);
        writer.Write((ushort)blocks);
        for (int i = 0; i < blocks; i++)
        {
            byte[] variable = Encoding.ASCII.GetBytes(range.Area + (range.Start + i).ToString(CultureInfo.InvariantCulture));
            writer.Write((ushort)variable.Length);
            writer.Write(variable);
        }
        if (bits && write)
        {
            foreach (byte value in data.Span)
            {
                writer.Write((ushort)1);
                writer.Write(value);
            }
        }
        if (!bits)
        {
            writer.Write((ushort)range.Units);
            if (write) writer.Write(data.Span);
        }

        var frame = new byte[20 + body.Length];
        "LSIS-XGT"u8.CopyTo(frame);
        frame[12] = cpu;
        frame[13] = 0x33;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(14), id);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(16), checked((ushort)body.Length));
        frame[19] = HeaderSum(frame);
        body.GetBuffer().AsSpan(0, (int)body.Length).CopyTo(frame.AsSpan(20));

        byte[] response = await ExchangeFrameAsync(frame, write, ReadResponseAsync, token).ConfigureAwait(false);
        if (U16(response, 20) != command + 1 || U16(response, 22) != datatype)
            throw new PlcProtocolException(PlcReadFailureScope.Session, "XGT response command mismatch.");
        if (U16(response, 26) != 0)
        {
            string code = $"0x{response[28]:X2}";
            throw new PlcProtocolException(PlcReadFailureScope.Tag, $"XGT request failed: {code}.", code);
        }
        if (response.Length < 30 || U16(response, 28) != blocks)
            throw new PlcProtocolException(PlcReadFailureScope.Session, "XGT response block count mismatch.");
        if (write)
        {
            if (response.Length != 30) throw new PlcProtocolException(PlcReadFailureScope.Session, "Invalid XGT write ACK.");
            return [];
        }
        byte[] result = new byte[range.Units];
        int position = 30, copied = 0;
        for (int i = 0; i < blocks; i++)
        {
            int length = bits ? 1 : range.Units;
            if (position + 2 + length > response.Length || U16(response, position) != length)
                throw new PlcProtocolException(PlcReadFailureScope.Session, "Invalid XGT read block length.");
            response.AsSpan(position + 2, length).CopyTo(result.AsSpan(copied));
            copied += length;
            position += length + 2;
        }
        if (position != response.Length) throw new PlcProtocolException(PlcReadFailureScope.Session, "Unexpected XGT response trailer.");
        return result;

        static int U16(byte[] bytes, int position) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(position));

        async ValueTask<byte[]> ReadResponseAsync(Stream stream, CancellationToken ct)
        {
            byte[] header = new byte[20];
            await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            int size = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(16));
            if (size is < 9 or > 1500 || !header.AsSpan(0, 10).SequenceEqual(frame.AsSpan(0, 10)) ||
                header[13] != 0x11 || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(14)) != id ||
                (header[19] != 0 && HeaderSum(header) != header[19]))
                throw new InvalidDataException("Invalid XGT response header, checksum or invoke ID.");
            Array.Resize(ref header, 20 + size);
            await stream.ReadExactlyAsync(header.AsMemory(20), ct).ConfigureAwait(false);
            return header;
        }
    }

    private static byte HeaderSum(byte[] header)
    {
        byte sum = 0;
        foreach (byte value in header.AsSpan(0, 19)) sum = unchecked((byte)(sum + value));
        return sum;
    }
}
