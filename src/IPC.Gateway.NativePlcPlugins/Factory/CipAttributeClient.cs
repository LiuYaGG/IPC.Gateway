using System.Buffers.Binary;
using System.Net.Sockets;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Factory;

internal abstract class CipAttributeClient(PlcConnectionOptions options) : NativeTcpClient(options)
{
    private uint session;
    private long packetId;
    protected override async ValueTask InitializeSessionAsync(NetworkStream stream, CancellationToken token)
    {
        var register = Encapsulate(0x65, 0, [1,0,0,0]);
        await stream.WriteAsync(register, token).ConfigureAwait(false);
        PlcDiagnosticTrace.Record("TX", register);
        var reply = await Receive(stream, token).ConfigureAwait(false);
        PlcDiagnosticTrace.Record("RX", reply);
        ValidateHeader(reply, register);
        session = BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(4));
        if (session == 0 || reply.Length != 28 || !reply.AsSpan(24).SequenceEqual(register.AsSpan(24)))
            throw new InvalidDataException("无效的 EtherNet/IP 注册会话响应。");
    }
    private byte[] Encapsulate(ushort command, uint handle, byte[] payload)
    {
        var packet = new byte[24 + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, command);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), checked((ushort)payload.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), handle);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(12), Interlocked.Increment(ref packetId));
        payload.CopyTo(packet, 24);
        return packet;
    }
    private static async ValueTask<byte[]> Receive(NetworkStream stream, CancellationToken token)
    {
        byte[] header = new byte[24];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2));
        if (size > 8192) throw new InvalidDataException("EtherNet/IP 响应过长。");
        var frame = new byte[24 + size];
        header.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(24), token).ConfigureAwait(false);
        return frame;
    }
    private static void ValidateHeader(byte[] response, byte[] request)
    {
        uint status = BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(8));
        if (status != 0 || !response.AsSpan(0, 2).SequenceEqual(request.AsSpan(0, 2)) ||
            !response.AsSpan(12, 8).SequenceEqual(request.AsSpan(12, 8)))
            throw new InvalidDataException($"EtherNet/IP 响应标识或状态错误 (0x{status:X8})。");
    }
    protected async ValueTask<byte[]> ExchangeAttribute(ushort classId, ushort instance, ushort attribute, byte[]? value, CancellationToken token)
    {
        byte[] response = await ExchangeService(AttributeRequest(classId, instance, attribute, value), value != null, token).ConfigureAwait(false);
        return Data(response, $"0x{classId:X}/{instance}/{attribute}");
    }
    protected static byte[] AttributeRequest(ushort classId, ushort instance, ushort attribute, byte[]? value)
    {
        byte[] instancePath = instance <= 255 ? [0x24,(byte)instance] : [0x25,0,(byte)instance,(byte)(instance >> 8)];
        byte[] path = [0x21,0,(byte)classId,(byte)(classId >> 8),..instancePath,0x31,0,(byte)attribute,(byte)(attribute >> 8)];
        return [value == null ? (byte)0x0e : (byte)0x10, (byte)(path.Length / 2), ..path, ..value ?? Array.Empty<byte>()];
    }
    protected static byte[] Data(byte[] reply, string address)
    {
        if (reply.Length < 4 || 4 + 2 * reply[3] > reply.Length) throw new InvalidDataException("CIP 响应状态字段不完整。");
        if (reply[2] != 0)
            throw new PlcProtocolException(PlcReadFailureScope.Tag, $"CIP 对象 {address} CIP 0x{reply[2]:X2} {Convert.ToHexString(reply, 4, reply[3] * 2)}。", reply[2].ToString("X2"));
        return reply[(4 + 2 * reply[3])..];
    }
    protected async ValueTask<byte[]> ExchangeService(byte[] message, bool isWrite, CancellationToken token)
    {
        byte[] cpf = new byte[16 + message.Length];
        cpf[6] = 2; cpf[12] = 0xb2;
        BinaryPrimitives.WriteUInt16LittleEndian(cpf.AsSpan(14), (ushort)(cpf.Length - 16));
        message.CopyTo(cpf, 16);
        var request = Encapsulate(0x6f, session, cpf);
        var frameWithHeader = await ExchangeCustomAsync(request, isWrite, async (stream, ct) =>
        {
            var frame = await Receive(stream, ct).ConfigureAwait(false);
            ValidateHeader(frame, request);
            if (BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4)) != session || frame.Length < 44 ||
                BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(30)) != 2 ||
                BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(32)) != 0 ||
                BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(36)) != 0xB2 ||
                BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(38)) != frame.Length - 40 ||
                frame[40] != (message[0] | 0x80) || 44 + 2 * frame[43] > frame.Length)
                throw new InvalidDataException("CIP 响应的会话、CPF 或服务不匹配。");
            return frame;
        }, token).ConfigureAwait(false);
        return frameWithHeader[40..];
    }
}
