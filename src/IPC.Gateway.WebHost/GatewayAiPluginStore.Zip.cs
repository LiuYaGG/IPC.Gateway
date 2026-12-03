using System.Buffers.Binary;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiPluginStore
{
    private static void ValidateZipDirectory(FileStream file, CancellationToken token)
    {
        // Reject multi-disk/ZIP64 archives and bound the counts before ZipArchive allocates per-entry state.
        const int endLength = 22;
        int tailSize = (int)Math.Min(file.Length, endLength + ushort.MaxValue);
        var tail = new byte[tailSize];
        file.Position = file.Length - tailSize;
        file.ReadExactly(tail);
        int end = tailSize - endLength;
        for (; end >= 0; end--)
        {
            var candidate = tail.AsSpan(end);
            if (U32(candidate) == 0x06054b50 && U16(candidate[20..]) == candidate.Length - endLength) break;
        }
        if (end < 0) throw BadZip();
        var footer = tail.AsSpan(end);
        int count = U16(footer[10..]);
        long firstCentral = U32(footer[16..]);
        long offset = firstCentral;
        long directoryEnd = file.Length - tailSize + end;
        if (count is < 1 or > MaxEntries || U32(footer[4..]) != 0 || U16(footer[8..]) != count ||
            offset + U32(footer[12..]) != directoryEnd)
            throw BadZip();

        Span<byte> central = stackalloc byte[46];
        Span<byte> local = stackalloc byte[30];
        var ranges = new (long Start, long End)[count];
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (offset + central.Length > directoryEnd) throw BadZip();
            file.Position = offset;
            file.ReadExactly(central);
            int flags = U16(central[8..]);
            int compression = U16(central[10..]);
            long compressed = U32(central[20..]);
            long start = U32(central[42..]);
            int nameLength = U16(central[28..]);
            offset += central.Length + nameLength + U16(central[30..]) + U16(central[32..]);
            if (U32(central) != 0x02014b50 || U16(central[34..]) != 0 || (flags & 0x1) != 0 ||
                compression is not (0 or 8) || offset > directoryEnd || nameLength is < 1 or > 800 ||
                start + local.Length > firstCentral || compressed > file.Length || U32(central[24..]) > MaxExpandedBytes)
                throw BadZip();
            file.Position = start;
            file.ReadExactly(local);
            long endOfData = start + local.Length + U16(local[26..]) + U16(local[28..]) + compressed;
            if (U32(local) != 0x04034b50 || U16(local[6..]) != flags || U16(local[8..]) != compression ||
                U16(local[26..]) != nameLength || endOfData > firstCentral)
                throw BadZip();
            ranges[i] = (start, endOfData);
        }
        if (offset != directoryEnd) throw BadZip();
        Array.Sort(ranges, static (left, right) => left.Start.CompareTo(right.Start));
        for (int i = 1; i < ranges.Length; i++)
            if (ranges[i].Start < ranges[i - 1].End)
                throw BadZip();

        static ushort U16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        static GatewayAiException BadZip() => Invalid("插件包不是有效的标准 ZIP，或包含过多条目、重叠条目及不支持的压缩格式。");
    }
}
