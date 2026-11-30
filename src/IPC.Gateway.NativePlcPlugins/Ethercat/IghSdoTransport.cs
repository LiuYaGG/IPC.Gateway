using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Ethercat;

internal interface ICoeSdoTransport : IDisposable
{
    bool IsOpen { get; }
    void Open(ushort masterIndex);
    byte[] Upload(ushort position, CoeEntry entry, int capacity = IghSdoTransport.MaxEntryBytes);
    void Download(ushort position, CoeEntry entry, byte[] payload);
}

internal sealed class IghSdoTransport : ICoeSdoTransport
{
    internal const int MaxEntryBytes = 65536;
    private MasterHandle? master;
    private readonly byte[] input = new byte[MaxEntryBytes];
    public bool IsOpen => master is { IsClosed: false, IsInvalid: false };

    public void Open(ushort masterIndex)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("EtherCAT CoE 需要 Linux 网关及本机 IgH EtherLab 主站。");
        try
        {
            uint abi = Api.Version();
            if ((abi >> 8) != 1 || (abi & 255) is not (5 or 6)) throw new IOException($"不支持的 IgH EtherCAT 应用接口 0x{abi:X}，需要 1.5 或 1.6。");
            master = Api.Open(masterIndex);
            if (!IsOpen)
            {
                Dispose();
                throw new IOException($"无法打开 /dev/EtherCAT{masterIndex}，请核对主站编号、内核模块版本及服务账号的读写权限。");
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new IOException("无法加载与网关架构匹配的 IgH 用户库 libethercat.so.1 或所需的 ecrt 接口。", e);
        }
    }
    public byte[] Upload(ushort position, CoeEntry entry, int capacity)
    {
        uint abort = 0;
        int rc = Api.Upload(master!, position, entry.Index, entry.Subindex, input, (nuint)capacity, out var size, ref abort);
        Check(rc, abort, entry);
        if (size > (nuint)capacity) throw new InvalidDataException("IgH 返回的 SDO 数据长度超界。");
        return input.AsSpan(0, (int)size).ToArray();
    }
    public void Download(ushort position, CoeEntry entry, byte[] payload)
    {
        uint abort = 0;
        int rc = Api.Download(master!, position, entry.Index, entry.Subindex, payload, (nuint)payload.Length, ref abort);
        Check(rc, abort, entry);
    }
    private static void Check(int rc, uint abort, CoeEntry entry)
    {
        if (rc == 0) return;
        if (abort != 0 && abort != 0x05040000) throw new PlcTagException($"SDO {entry} 从站拒绝，Abort 0x{abort:X8}。");
        if (rc == -75) throw new PlcTagException($"SDO {entry} 超出本次对象长度或缓冲区上限。");
        throw new PlcProtocolException(PlcReadFailureScope.Session, $"IgH SDO {entry} 通信失败，返回 {rc}，Abort 0x{abort:X8}。");
    }

    public void Dispose()
    {
        master?.Dispose();
        master = null;
    }
    private sealed class MasterHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public MasterHandle() : base(true) { }
        protected override bool ReleaseHandle() { Api.Release(handle); return true; }
    }
    private static class Api
    {
        private const string Library = "libethercat.so.1";
        [DllImport(Library, EntryPoint = "ecrt_version_magic", CallingConvention = CallingConvention.Cdecl)]
        internal static extern uint Version();
        [DllImport(Library, EntryPoint = "ecrt_open_master", CallingConvention = CallingConvention.Cdecl)]
        internal static extern MasterHandle Open(uint index);
        [DllImport(Library, EntryPoint = "ecrt_release_master", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Release(nint master);
        [DllImport(Library, EntryPoint = "ecrt_master_sdo_upload", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Upload(MasterHandle master, ushort position, ushort index, byte subindex, [Out] byte[] data, nuint capacity, out nuint size, ref uint abort);
        [DllImport(Library, EntryPoint = "ecrt_master_sdo_download", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Download(MasterHandle master, ushort position, ushort index, byte subindex, [In] byte[] data, nuint size, ref uint abort);
    }
}
