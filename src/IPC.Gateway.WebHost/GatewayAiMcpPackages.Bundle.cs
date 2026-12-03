using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiMcpPackages
{
    private const int MaxWheels = 64;
    private const int MaxWheelEntries = 16000;
    private const long MaxInstalledBytes = 400L * 1024 * 1024;
    private static class PackagePins
    {
        internal static readonly string Constraints = ReadLock();
        internal static readonly IReadOnlyDictionary<string, string> Versions = Constraints
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith('#'))
            .Select(line => line.Split("==", 2))
            .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);

        private static string ReadLock()
        {
            using var stream = typeof(GatewayAiMcpPackages).Assembly.GetManifestResourceStream("GatewayAiMcpPackages.requirements.txt")
                ?? throw new InvalidOperationException("找不到 MCP 插件的依赖锁文件。");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }

    private static async Task ExtractBundleAsync(Stream source, byte[] expected, string wheels, CancellationToken ct)
    {
        string zipPath = Path.Combine(Path.GetDirectoryName(wheels)!, "wheelhouse.zip");
        await using (var staging = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            await CopyBoundedAsync(source, staging, MaxBundleBytes, ct);

        await using var input = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        if (!CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(input, ct), expected))
            throw Fault("MCP 离线包的 SHA-256 与填写的校验值不一致。");
        CheckArchiveCount(input, MaxWheels + 1);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        long declaredBytes = 0;
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!entries.TryAdd(entry.FullName, entry) || !IsRegularEntry(entry) || entry.Length <= 0 ||
                entry.FullName != "bundle.json" && !IsWheelFileName(entry.FullName))
                throw Fault("MCP 离线包只能包含 bundle.json 与名称唯一的 wheel 文件。");
            declaredBytes += entry.Length;
            if (declaredBytes > MaxBundleBytes) throw Fault("MCP 离线包解压后超过大小限制。", 413);
        }
        if (!entries.Remove("bundle.json", out var metadata) || metadata.Length > 16 * 1024)
            throw Fault("MCP 离线包缺少有效的 bundle.json。");
        await using var manifestFile = metadata.Open();
        var manifest = await JsonSerializer.DeserializeAsync<WheelBundle>(manifestFile, Json, ct);
        if (manifest?.Id != ExcelId || manifest.Version != ExcelVersion || manifest.Wheels == null ||
            manifest.Wheels.Count is < 1 or > MaxWheels || manifest.Wheels.Count != entries.Count)
            throw Fault("MCP 离线包清单或版本不匹配。");

        foreach (var (name, sha) in manifest.Wheels)
        {
            ct.ThrowIfCancellationRequested();
            if (!entries.TryGetValue(name, out var entry) || entry.FullName != name || !IsWheelFileName(name))
                throw Fault("MCP 离线包的 wheel 文件与清单不匹配。");
            byte[] wheelDigest = ParseDigest(sha);
            string path = Path.Combine(wheels, name);
            await using (var sourceWheel = entry.Open())
            await using (var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                if (await CopyBoundedAsync(sourceWheel, destination, entry.Length, ct) != entry.Length)
                    throw Fault("MCP 离线包包含长度无效的 wheel 文件。");
            await using var wheelFile = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            if (!CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(wheelFile, ct), wheelDigest))
                throw Fault("MCP 离线包的 wheel 文件校验未通过。");
        }
    }

    private static async Task ValidateWheelhouseAsync(string directory, CancellationToken ct)
    {
        var packages = new HashSet<string>(StringComparer.Ordinal);
        long unpacked = 0;
        foreach (string wheel in Directory.EnumerateFiles(directory))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(wheel);
            if (!IsWheelFileName(name) || IsLink(wheel)) throw Fault("MCP 插件仅支持预编译 wheel 文件。");
            string[] parts = name.Split('-');
            string package = parts[0].Replace('_', '-').ToLowerInvariant();
            if (parts.Length < 5 || !PackagePins.Versions.TryGetValue(package, out string? version) || version != parts[1] ||
                !packages.Add(package))
                throw Fault("MCP 插件依赖版本与网关支持的清单不匹配。");

            await using var input = new FileStream(wheel, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            if (input.Length > MaxBundleBytes) throw Fault("MCP wheel 文件超过大小限制。", 413);
            if (package == ExcelId &&
                (name != ExcelWheel || !CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(input, ct), ParseDigest(ExcelWheelSha256))))
                throw Fault("Excel MCP Server 的发行文件校验未通过。");

            CheckArchiveCount(input, MaxWheelEntries);
            using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                bool directoryEntry = entry.FullName.EndsWith('/');
                if (!SafeWheelPath(entry.FullName) || !IsExpectedEntryType(entry, directoryEntry) ||
                    directoryEntry && entry.Length != 0 || !names.Add(entry.FullName.TrimEnd('/')))
                    throw Fault("MCP wheel 文件包含无效路径、链接或重复文件。");
                unpacked += entry.Length;
                if (unpacked > MaxInstalledBytes) throw Fault("MCP 插件展开后的大小超过限制。", 413);
            }

            string metadataName = parts[0] + "-" + version + ".dist-info/METADATA";
            var metadata = archive.GetEntry(metadataName) ?? throw Fault("MCP wheel 缺少软件包元数据。");
            if (metadata.Length > 512 * 1024) throw Fault("MCP wheel 元数据过大。", 413);
            using var metadataReader = new StreamReader(metadata.Open());
            string? line;
            bool dependency = false;
            while ((line = await metadataReader.ReadLineAsync(ct)) != null && line.Length != 0)
            {
                if (!char.IsWhiteSpace(line[0])) dependency = line.StartsWith("Requires-Dist:", StringComparison.OrdinalIgnoreCase);
                if (dependency && line.Contains('@')) throw Fault("MCP wheel 依赖不能包含外部链接。");
            }
        }
        if (!packages.Contains(ExcelId)) throw Fault("MCP wheel 集合缺少 Excel MCP Server。");
    }

    private static bool IsRegularEntry(ZipArchiveEntry entry) => IsExpectedEntryType(entry, false);

    private static bool IsExpectedEntryType(ZipArchiveEntry entry, bool directory)
    {
        int mode = (entry.ExternalAttributes >> 16) & 0xf000;
        return (mode == 0 || mode == (directory ? 0x4000 : 0x8000)) &&
            (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) == 0;
    }

    private static bool IsWheelFileName(string name) => name is { Length: > 4 and <= 200 } &&
        name.EndsWith(".whl", StringComparison.Ordinal) &&
        name.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.');

    private static bool SafeWheelPath(string path)
    {
        if (path.Length is 0 or > 260 || path.Contains('\\') || path.Contains(':')) return false;
        return path.TrimEnd('/').Split('/').All(part => part.Length > 0 && part is not ("." or "..") &&
            !part.EndsWith(' ') && !part.EndsWith('.') && !part.Any(character => char.IsControl(character) || "<>\"|?*".Contains(character)) &&
            !Regex.IsMatch(part.Split('.', 2)[0], "^(?:CON|PRN|AUX|NUL|CONIN\\$|CONOUT\\$|(?:COM|LPT)[1-9¹²³])$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }

    private static void CheckArchiveCount(Stream stream, int maxEntries)
    {
        const int fixedLength = 22;
        int count = (int)Math.Min(stream.Length, fixedLength + ushort.MaxValue);
        byte[] tail = new byte[count];
        stream.Seek(-count, SeekOrigin.End);
        stream.ReadExactly(tail);
        for (int offset = count - fixedLength; offset >= 0; offset--)
        {
            ReadOnlySpan<byte> header = tail.AsSpan(offset);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x06054b50 ||
                BinaryPrimitives.ReadUInt16LittleEndian(header[20..]) != header.Length - fixedLength)
                continue;
            int entries = BinaryPrimitives.ReadUInt16LittleEndian(header[10..]);
            if (entries is < 1 || entries > maxEntries || BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != 0 ||
                BinaryPrimitives.ReadUInt16LittleEndian(header[8..]) != entries ||
                (long)BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) + BinaryPrimitives.ReadUInt32LittleEndian(header[16..]) !=
                    stream.Length - count + offset)
                break;
            stream.Position = 0;
            return;
        }
        throw Fault("MCP ZIP 文件无效或条目数超过限制。");
    }

    private static byte[] ParseDigest(string? sha256)
    {
        string? value = sha256?.Trim();
        if (value is not { Length: 64 } || !value.All(char.IsAsciiHexDigit))
            throw Fault("请填写 MCP 离线包的 64 位 SHA-256 校验值。");
        return Convert.FromHexString(value);
    }

    private static async Task<long> CopyBoundedAsync(Stream input, Stream output, long limit, CancellationToken token)
    {
        byte[] buffer = new byte[65536];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token)) != 0)
        {
            total += read;
            if (total > limit) throw Fault("MCP 离线包或其 ZIP 条目超过大小限制。", 413);
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        return total;
    }

    private sealed record WheelBundle(string Id, string Version, Dictionary<string, string> Wheels);
}
