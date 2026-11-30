using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace IPC.Gateway.NativePlcPlugins.Profinet;

internal sealed class CifxChannel : IDisposable
{
    private nint device, channel;
    private readonly CifxSettings settings;
    internal CifxChannel(CifxSettings settings)
    {
        this.settings = settings;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("此驱动需要 Windows 上已运行的 Hilscher cifX IO Controller 和 NXDRV-WIN。");
        try
        {
            Check(CifxApi.xDriverOpen(out device), "xDriverOpen");
            Check(CifxApi.xSysdeviceOpen(device, settings.Board, out var system), "xSysdeviceOpen");
            try
            {
                byte[] descriptors = new byte[128]; // 8 packed 16-byte channel descriptors.
                Check(CifxApi.xSysdeviceInfo(system, 3, (uint)descriptors.Length, descriptors), "xSysdeviceInfo");
                CheckProtocol(descriptors, settings.Channel);
            }
            finally { CifxApi.xSysdeviceClose(system); }
            Check(CifxApi.xChannelOpen(device, settings.Board, settings.Channel, out channel), "xChannelOpen");
            byte[] info = new byte[164]; // CHANNEL_INFORMATION in cifXUser.h, pack(1), no pointers.
            Check(CifxApi.xChannelInfo(channel, (uint)info.Length, info), "xChannelInfo");
            if (settings.Area >= BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(136))) throw new ArgumentException("配置的 cifX 输入区编号不存在。");
            byte[] area = new byte[12]; // CHANNEL_IO_INFORMATION.
            Check(CifxApi.xChannelIOInfo(channel, 1, settings.Area, (uint)area.Length, area), "xChannelIOInfo");
            if ((long)settings.Start + settings.Length > BinaryPrimitives.ReadUInt32LittleEndian(area)) throw new ArgumentException("配置的读取区间超出 cifX 板卡输入区。");
            EnsureCommunicating();
        }
        catch (DllNotFoundException e) { Dispose(); throw new IOException("未找到 Windows 系统 cifX 驱动库，请安装匹配进程位数的 NXDRV-WIN。", e); }
        catch { Dispose(); throw; }
    }
    internal static void CheckProtocol(ReadOnlySpan<byte> descriptors, uint channelIndex)
    {
        int index = 0;
        for (int i = 0; i + 16 <= descriptors.Length; i += 16)
        {
            var block = descriptors.Slice(i, 16);
            if (block[0] is not (5 or 6)) continue; // cifX numbers communication and application channels consecutively.
            if (index++ != channelIndex) continue;
            ushort role = BinaryPrimitives.ReadUInt16LittleEndian(block[8..]), protocol = BinaryPrimitives.ReadUInt16LittleEndian(block[10..]);
            if (block[0] == 5 && protocol == 0x0015 && role is 0x0009 or 0x0019) return;
            throw new IOException($"所选 cifX 通道不是 PROFINET IO Controller（协议 0x{protocol:X4}，角色 0x{role:X4}）。");
        }
        throw new IOException("找不到配置的 cifX 通道。");
    }
    private void EnsureCommunicating()
    {
        byte[] status = new byte[12];
        Check(CifxApi.xChannelCommonStatusBlock(channel, 1, 0, (uint)status.Length, status), "xChannelCommonStatusBlock");
        uint cos = BinaryPrimitives.ReadUInt32LittleEndian(status);
        uint state = BinaryPrimitives.ReadUInt32LittleEndian(status.AsSpan(4));
        if ((cos & 7) != 7 || state != 4)
        {
            uint error = BinaryPrimitives.ReadUInt32LittleEndian(status.AsSpan(8));
            throw new IOException($"cifX 通道未处于数据交换状态（COS 0x{cos:X8}、State {state}、Error 0x{error:X8}）。");
        }
    }
    internal byte[] Read()
    {
        EnsureCommunicating();
        byte[] image = new byte[settings.Length];
        Check(CifxApi.xChannelIORead(channel, settings.Area, (uint)settings.Start, (uint)image.Length, image, settings.Timeout), "xChannelIORead");
        return image;
    }
    private static void Check(int status, string operation)
    { if (status != 0) throw new IOException($"{operation} 返回 cifX 错误 0x{unchecked((uint)status):X8}。"); }
    public void Dispose()
    {
        if (channel != 0) { CifxApi.xChannelClose(channel); channel = 0; }
        if (device != 0) { CifxApi.xDriverClose(device); device = 0; }
    }
}

internal static class CifxApi
{
    private const string Dll = "cifX32DLL.dll";
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)] internal static extern int xDriverOpen(out nint driver);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)] internal static extern int xDriverClose(nint driver);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true, CharSet = CharSet.Ansi)] internal static extern int xSysdeviceOpen(nint driver, string board, out nint system);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)] internal static extern int xSysdeviceClose(nint system);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)] internal static extern int xSysdeviceInfo(nint system, uint command, uint size, [Out] byte[] descriptors);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true, CharSet = CharSet.Ansi)] internal static extern int xChannelOpen(nint driver, string board, uint index, out nint channel);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)] internal static extern int xChannelClose(nint channel);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)] internal static extern int xChannelInfo(nint channel, uint size, [Out] byte[] info);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)] internal static extern int xChannelIOInfo(nint channel, uint command, uint area, uint size, [Out] byte[] info);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)] internal static extern int xChannelCommonStatusBlock(nint channel, uint command, uint offset, uint size, [Out] byte[] status);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)] internal static extern int xChannelIORead(nint channel, uint area, uint offset, uint size, [Out] byte[] image, uint timeout);
}
