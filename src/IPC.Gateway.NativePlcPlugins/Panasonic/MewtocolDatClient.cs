using System.Buffers.Binary;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Panasonic;

internal sealed class MewtocolDatClient(PlcConnectionOptions options) : NativeBlockClient(options, "MEWTOCOL-DAT", true)
{
    private readonly DatSettings settings = DatSettings.Parse(options);
    protected override int LocalPort => settings.LocalPort;
    protected override NativeReadRange Parse(string address, PlcDataType type, int count, int offset) =>
        DatArea.Parse(address, type, count, offset, settings.MaxWords);

    protected override async ValueTask<byte[]> ReadBlockAsync(NativeReadRange range, CancellationToken token)
    {
        byte area = DatArea.Code(range.Area);
        if (range.UnitBytes == 2)
            return await ExchangeDat(0x51, area, range.Start, range.Units, default, range.Units * 2, token).ConfigureAwait(false);

        int firstWord = range.Start / 16, bit = range.Start % 16;
        if (range.Units == 1)
        {
            byte[] contact = await ExchangeDat(0x53, area, firstWord, bit, default, 2, token).ConfigureAwait(false);
            return [contact[0]];
        }
        int words = (bit + range.Units + 15) / 16;
        byte[] packed = await ExchangeDat(0x51, area, firstWord, words, default, words * 2, token).ConfigureAwait(false);
        var values = new byte[range.Units];
        for (int i = 0; i < values.Length; i++) values[i] = (byte)((packed[(bit + i) / 8] >> ((bit + i) % 8)) & 1);
        return values;
    }

    protected override async ValueTask WriteBlockAsync(NativeReadRange range, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        byte area = DatArea.Code(range.Area);
        if (range.UnitBytes == 2)
        {
            await ExchangeDat(0x50, area, range.Start, range.Units, data, 0, token).ConfigureAwait(false);
            return;
        }

        // Only overwrite entire words contained in the requested interval; use native single-bit writes at both ends.
        int index = 0;
        while (index < range.Units)
        {
            int address = range.Start + index, remaining = range.Units - index;
            if (address % 16 == 0 && remaining >= 16)
            {
                int words = remaining / 16;
                var packed = new byte[words * 2];
                for (int i = 0; i < words * 16; i++) packed[i / 8] |= (byte)(data.Span[index + i] << (i % 8));
                await ExchangeDat(0x50, area, address / 16, words, packed, 0, token).ConfigureAwait(false);
                index += words * 16;
            }
            else
            {
                int bitAndValue = address % 16 | data.Span[index] << 8;
                await ExchangeDat(0x52, area, address / 16, bitAndValue, default, 0, token).ConfigureAwait(false);
                index++;
            }
        }
    }

    private async ValueTask<byte[]> ExchangeDat(byte command, byte area, int startWord, int argument,
        ReadOnlyMemory<byte> data, int expectedBytes, CancellationToken token)
    {
        var request = new byte[19 + data.Length];
        request[0] = 0x10;
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(2), checked((ushort)(request.Length - 12)));
        request[4] = 2;
        request[6] = 2;
        request[10] = settings.Destination;
        request[11] = settings.Source;
        request[12] = 0x80;
        request[13] = command;
        request[14] = area;
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(15), checked((ushort)startWord));
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(17), checked((ushort)argument));
        data.Span.CopyTo(request.AsSpan(19));

        byte[] frame = await ExchangeFrameAsync(request, command is 0x50 or 0x52, async (stream, ct) =>
        {
            byte[] header = new byte[12];
            await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2));
            if (!header.AsSpan(0, 2).SequenceEqual(request.AsSpan(0, 2)) ||
                !header.AsSpan(4, 6).SequenceEqual(request.AsSpan(4, 6)) ||
                header[10] != settings.Source || header[11] != settings.Destination ||
                (length != 3 && length != 3 + expectedBytes))
                throw new InvalidDataException("MEWTOCOL-DAT 回包站号、LAN 头或数据长度不符。");

            var response = new byte[12 + length];
            header.CopyTo(response, 0);
            await stream.ReadExactlyAsync(response.AsMemory(12), ct).ConfigureAwait(false);
            if (response[12] != 0x80 || response[13] != (command | 0x80) ||
                length != (response[14] == 0xFF ? 3 + expectedBytes : 3) ||
                (command == 0x53 && response[14] == 0xFF && (response[15] > 1 || response[16] != 0)))
                throw new InvalidDataException("MEWTOCOL-DAT 回包命令、状态或数据不符。");
            return response;
        }, token).ConfigureAwait(false);
        if (frame[14] != 0xFF)
            throw new PlcProtocolException(PlcReadFailureScope.Tag, $"MEWTOCOL-DAT 命令 0x{command:X2} 执行失败，PLC 返回 0x{frame[14]:X2}。", frame[14].ToString("X2"));
        return frame[15..];
    }
}
