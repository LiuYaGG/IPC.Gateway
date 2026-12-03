using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiPluginStore
{
    private const int MaxExpandedBytes = 384 * 1024 * 1024;
    private const int MaxEntries = 4096;
    private const int MaxManifestBytes = 16 * 1024;

    public async Task<AiInstalledPlugin> InstallAsync(Stream input, string sha256, CancellationToken token)
    {
        byte[] expected = VerifySha256(sha256);
        if (!await _installSlot.WaitAsync(0, token))
            throw Invalid("已有一个插件安装任务在运行，请稍后重试。", 409);
        string stageName = $".stage-{Guid.NewGuid():N}";
        string stage = Path.Combine(Root, stageName);
        try
        {
            CreateDirectory(Root);
            if (!HasPlainPath(Root)) throw Invalid("插件安装目录路径无效。");
            CreateDirectory(stage);
            string archivePath = Path.Combine(stage, "package.zip");
            await using (var destination = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await CopyBoundedAsync(input, destination, MaxPackageBytes, token);

            await using var file = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous);
            byte[] actual = await SHA256.HashDataAsync(file, token);
            if (!CryptographicOperations.FixedTimeEquals(actual, expected))
                throw Invalid("插件包的 SHA-256 与填写的校验值不一致。");
            ValidateZipDirectory(file, token);
            file.Position = 0;
            using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
            string payload = Path.Combine(stage, "payload");
            var manifest = await ExtractAsync(archive, payload, token);
            token.ThrowIfCancellationRequested();
            return Publish(manifest, Convert.ToHexString(actual), payload);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException)
        {
            throw Invalid("插件 ZIP 或 plugin.json 清单无效。");
        }
        finally
        {
            try
            {
                if (Path.GetRelativePath(Root, stage) == stageName && Directory.Exists(stage) && HasPlainPath(stage))
                    Directory.Delete(stage, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { log.LogWarning(error, "Could not remove the unfinished AI plugin installation directory."); }
            finally { _installSlot.Release(); }
        }
    }

    private AiInstalledPlugin Publish(AiPluginManifest manifest, string sha256, string payload)
    {
        using var update = LockRegistry();
        var entries = ReadRegistry().ToList();
        int existingIndex = entries.FindIndex(entry => entry.Manifest.Id == manifest.Id);
        if (existingIndex < 0 && entries.Count >= MaxPlugins) throw Invalid("已安装插件数量达到上限。");
        if (existingIndex >= 0 && entries[existingIndex] is { } previous)
        {
            if (previous.Sha256 == sha256 && IsIntact(Resolve(previous))) return Resolve(previous);
            if (previous.Enabled) throw Invalid("更新前请先停用这个插件。", 409);
        }

        var next = new Entry(manifest, false, sha256);
        string directory = PackageDirectory(manifest.Id, sha256);
        CreateDirectory(PackageRoot);
        if (!HasPlainPath(PackageRoot)) throw Invalid("插件安装目录路径无效。");
        string parent = Path.Combine(PackageRoot, manifest.Id);
        CreateDirectory(parent);
        if (!HasPlainPath(parent)) throw Invalid("插件安装目录路径无效。");
        bool isNew = !Directory.Exists(directory);
        if (isNew)
        {
            // Keep old versions immutable while a previously started export may still have them open.
            if (Directory.EnumerateDirectories(parent).Take(MaxGenerations).Count() >= MaxGenerations)
                throw Invalid("这个插件已达到本机保留版本数量上限，请由部署管理员清理旧版本。", 409);
            Directory.Move(payload, directory);
        }
        var result = Resolve(next);
        try
        {
            if (!IsIntact(result)) throw Invalid("插件文件不可用，或与当前网关架构不匹配。");
            if (existingIndex < 0) entries.Add(next);
            else entries[existingIndex] = next;
            WriteRegistry([.. entries]);
            return result;
        }
        catch
        {
            if (isNew) Directory.Move(directory, payload);
            throw;
        }
    }

    private static async Task<AiPluginManifest> ExtractAsync(ZipArchive archive, string payload, CancellationToken token)
    {
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            bool directory = entry.FullName.EndsWith('/');
            int unixType = (entry.ExternalAttributes >> 16) & 0xf000;
            string relative = RelativePath(entry.FullName, directory);
            if (unixType != 0 && unixType != (directory ? 0x4000 : 0x8000) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                directory && entry.Length != 0 || !entries.TryAdd(relative, entry))
                throw Invalid("插件包包含链接、重复路径或无效目录。");
            for (string? parent = Path.GetDirectoryName(relative); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                directories.Add(parent);
            if (directory) directories.Add(relative);
            expanded += entry.Length;
            if (expanded > MaxExpandedBytes) throw Invalid("插件解压后的文件超过容量上限。", 413);
        }
        if (directories.Any(path => entries.TryGetValue(path, out var entry) && !entry.FullName.EndsWith('/')))
            throw Invalid("插件包内的文件名和目录名冲突。");
        if (!entries.TryGetValue("plugin.json", out var file) || file.FullName != "plugin.json" ||
            file.Length is <= 0 or > MaxManifestBytes)
            throw Invalid("插件 ZIP 根目录需要包含 plugin.json 清单。");

        AiPluginManifest manifest;
        await using (var input = file.Open())
        {
            using var buffer = new MemoryStream();
            await CopyBoundedAsync(input, buffer, file.Length, token);
            manifest = JsonSerializer.Deserialize<AiPluginManifest>(buffer.ToArray(), Json)
                ?? throw Invalid("插件清单内容无效。");
        }
        ValidateManifest(manifest);
        string executable = RelativePath(manifest.Executable, false);
        if (!entries.TryGetValue(executable, out var executableEntry) || directories.Contains(executable) ||
            RelativePath(executableEntry.FullName, false) != executable)
            throw Invalid("插件包内缺少清单声明的可执行入口。");

        CreateDirectory(payload);
        foreach (var pair in entries)
        {
            token.ThrowIfCancellationRequested();
            string target = Path.Combine(payload, pair.Key);
            if (directories.Contains(pair.Key))
            {
                CreateDirectory(target);
                continue;
            }
            CreateDirectory(Path.GetDirectoryName(target)!);
            await using (var input = pair.Value.Open())
            await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                if (await CopyBoundedAsync(input, output, pair.Value.Length, token) != pair.Value.Length)
                    throw Invalid("插件包内有文件长度与记录不符。");

            if (OperatingSystem.IsLinux() && (pair.Key == executable || (pair.Value.ExternalAttributes & 0x00400000) != 0))
                File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return manifest;
    }

    private static string RelativePath(string? name, bool directory)
    {
        if (name is not { Length: > 0 and <= 200 } || name.IndexOfAny(['\\', ':', '"', '<', '>', '|', '*', '?']) >= 0)
            throw Invalid("插件包内的相对文件路径无效。");
        string[] parts = (directory ? name[..^1] : name).Split('/');
        if (parts.Length > 12 || parts.Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
            part.Any(char.IsControl) || IsReservedWindowsName(part)))
            throw Invalid("插件包内的相对文件路径无效。");
        return Path.Combine(parts);
    }

    private static bool IsReservedWindowsName(string name)
    {
        string stem = name.Split('.', 2)[0].TrimEnd(' ');
        return Regex.IsMatch(stem, @"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[1-9¹²³])\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static byte[] VerifySha256(string? value)
    {
        if (value?.Trim() is not { Length: 64 } hex || !hex.All(char.IsAsciiHexDigit))
            throw Invalid("请填写发布者提供的 64 位 SHA-256 校验值。");
        return Convert.FromHexString(hex);
    }

    private static async Task<long> CopyBoundedAsync(Stream input, Stream output, long limit, CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, token)) != 0)
            {
                total += read;
                if (total > limit) throw Invalid("插件包超过容量限制，或压缩条目的实际长度无效。", 413);
                await output.WriteAsync(buffer.AsMemory(0, read), token);
            }
            return total;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool HasNativeHeader(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Span<byte> header = stackalloc byte[64];
        if (input.Length < header.Length) return false;
        input.ReadExactly(header);
        if (OperatingSystem.IsWindows())
        {
            int peOffset = BinaryPrimitives.ReadInt32LittleEndian(header[60..]);
            if (header[0] != 'M' || header[1] != 'Z' || peOffset < header.Length || peOffset > input.Length - 24)
                return false;
            input.Position = peOffset;
            input.ReadExactly(header[..24]);
            int machine = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
            int expected = CurrentRuntime switch { "win-x64" => 0x8664, "win-arm64" => 0xaa64, "win-x86" => 0x014c, _ => -1 };
            int characteristics = BinaryPrimitives.ReadUInt16LittleEndian(header[22..]);
            return BinaryPrimitives.ReadUInt32LittleEndian(header) == 0x00004550 && machine == expected &&
                (characteristics & 0x2002) == 0x0002;
        }
        int elfMachine = BinaryPrimitives.ReadUInt16LittleEndian(header[18..]);
        int elfType = BinaryPrimitives.ReadUInt16LittleEndian(header[16..]);
        return BinaryPrimitives.ReadUInt32LittleEndian(header) == 0x464c457f &&
            header[4] == 2 && header[5] == 1 && elfType is 2 or 3 &&
            elfMachine == (CurrentRuntime == "linux-x64" ? 62 : 183);
    }
}
