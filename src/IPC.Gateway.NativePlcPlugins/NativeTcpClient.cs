using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins;

public abstract class NativeTcpClient : IPlcClient, IAsyncPlcClient, IHaGuardedWriteClient, IPlcClientCapabilityProvider
{
    private readonly string host;
    private readonly int port;
    private readonly int timeoutMs;
    private readonly SemaphoreSlim gate = new(1);
    private TcpClient? socket;
    private UdpClient? datagramSocket;
    private readonly bool useDatagrams;
    private bool disposed;
    internal PlcClientCapabilities DriverCapabilities { private get; set; } = new();
    public PlcClientCapabilities GetCapabilities() => DriverCapabilities.Clone();
    public bool AllowsDiagnosticFrameCapture => true;
    protected virtual int LocalPort => 0;

    protected NativeTcpClient(PlcConnectionOptions options, bool supportsUdp = false)
    {
        useDatagrams = supportsUdp && options.Transport == NetworkTransport.Udp;
        if ((!useDatagrams && options.Transport != NetworkTransport.Tcp) || string.IsNullOrWhiteSpace(options.Host) || options.Port is < 1 or > 65535)
            throw new ArgumentException("A supported network transport, host and port between 1 and 65535 are required.");
        host = options.Host.Trim();
        port = options.Port;
        timeoutMs = Math.Clamp(options.TimeoutMilliseconds, 100, 60000);
    }

    public PlcProtocol Protocol => PlcProtocol.Plugin;
    public bool IsConnected => Volatile.Read(ref socket)?.Connected == true || Volatile.Read(ref datagramSocket) != null;
    public void Connect() => ConnectAsync(default).AsTask().GetAwaiter().GetResult();
    public void Disconnect() => DisconnectAsync(default).AsTask().GetAwaiter().GetResult();
    public PlcReadResult Read(string address, PlcDataType dataType, int elementCount, int elementOffset) =>
        ReadAsync(address, dataType, elementCount, elementOffset, default).AsTask().GetAwaiter().GetResult();
    public void Write(string address, PlcDataType dataType, string valueText, int elementOffset) =>
        WriteAsync(address, dataType, valueText, elementOffset, default).AsTask().GetAwaiter().GetResult();
    public abstract ValueTask<PlcReadResult> ReadAsync(string address, PlcDataType dataType, int elementCount, int elementOffset, CancellationToken cancellationToken);
    public abstract ValueTask WriteAsync(string address, PlcDataType dataType, string valueText, int elementOffset, CancellationToken cancellationToken);

    public async ValueTask ConnectAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (IsConnected) return;
            Close();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeoutMs);
            if (useDatagrams)
            {
                var candidateUdp = LocalPort == 0 ? new UdpClient() : new UdpClient(LocalPort);
                try
                {
                    await candidateUdp.Client.ConnectAsync(host, port, deadline.Token).ConfigureAwait(false);
                    datagramSocket = candidateUdp;
                    return;
                }
                catch { candidateUdp.Dispose(); throw; }
            }
            var candidate = LocalPort == 0 ? new TcpClient() : new TcpClient(new IPEndPoint(IPAddress.Any, LocalPort));
            candidate.NoDelay = true;
            try
            {
                await candidate.ConnectAsync(host, port, deadline.Token).ConfigureAwait(false);
                await InitializeSessionAsync(candidate.GetStream(), deadline.Token).ConfigureAwait(false);
                socket = candidate;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                candidate.Dispose();
                throw new TimeoutException("PLC connection timed out.");
            }
            catch (InvalidDataException error)
            {
                candidate.Dispose();
                throw new PlcProtocolException(PlcReadFailureScope.Session, error.Message, innerException: error);
            }
            catch { candidate.Dispose(); throw; }
        }
        finally { gate.Release(); }
    }

    public async ValueTask DisconnectAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { Close(); }
        finally { gate.Release(); }
    }

    protected virtual ValueTask InitializeSessionAsync(NetworkStream stream, CancellationToken token) => ValueTask.CompletedTask;

    protected ValueTask<byte[]> ExchangeAsync(byte[] request, byte terminator, bool writing, CancellationToken cancellationToken) =>
        ExchangeFrameAsync(request, writing, (stream, token) => ReadDelimitedAsync(stream, terminator, token), cancellationToken);

    // FA-M3 binary frames have a four-byte header and a big-endian payload length.
    protected ValueTask<byte[]> ExchangeLengthPrefixedAsync(byte[] request, bool writing, CancellationToken cancellationToken) =>
        ExchangeFrameAsync(request, writing, ReadLengthPrefixedAsync, cancellationToken);

    protected ValueTask<byte[]> ExchangeCustomAsync(byte[] request, bool writing,
        Func<NetworkStream, CancellationToken, ValueTask<byte[]>> readFrame, CancellationToken token) =>
        ExchangeFrameAsync(request, writing, (stream, ct) => readFrame((NetworkStream)stream, ct), token);

    protected async ValueTask<byte[]> ExchangeFrameAsync(byte[] request, bool writing,
        Func<Stream, CancellationToken, ValueTask<byte[]>> readFrame, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var stream = socket?.GetStream();
            if (stream == null && datagramSocket == null) throw new IOException("PLC is not connected.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeoutMs);
            if (writing) await PlcHaWrite.BeforeSegmentAsync().ConfigureAwait(false);
            try
            {
                if (datagramSocket != null)
                {
                    await datagramSocket.SendAsync(request, deadline.Token).ConfigureAwait(false);
                    PlcDiagnosticTrace.Record("TX", request);
                    var packet = await datagramSocket.ReceiveAsync(deadline.Token).ConfigureAwait(false);
                    PlcDiagnosticTrace.Record("RX", packet.Buffer);
                    using var data = new MemoryStream(packet.Buffer, false);
                    var decoded = await readFrame(data, deadline.Token).ConfigureAwait(false);
                    if (data.Position != data.Length) throw new InvalidDataException("Unexpected trailing bytes after UDP reply.");
                    return decoded;
                }
                await stream!.WriteAsync(request, deadline.Token).ConfigureAwait(false);
                PlcDiagnosticTrace.Record("TX", request);
                byte[] reply = await readFrame(stream, deadline.Token).ConfigureAwait(false);
                PlcDiagnosticTrace.Record("RX", reply);
                return reply;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                Close();
                throw new TimeoutException("PLC response timed out.");
            }
            catch (InvalidDataException error)
            {
                Close();
                throw new PlcProtocolException(PlcReadFailureScope.Session, error.Message, innerException: error);
            }
            catch { Close(); throw; } // An incomplete exchange can leave an old reply on the stream.
        }
        finally { gate.Release(); }
    }

    private static async ValueTask<byte[]> ReadDelimitedAsync(Stream stream, byte terminator, CancellationToken token)
    {
        using var frame = new MemoryStream();
        byte[] buffer = new byte[512];
        while (frame.Length < 65536)
        {
            int count = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException("PLC closed the connection during a frame.");
            if (frame.Length + count > 65536) throw new InvalidDataException("PLC response exceeds the frame limit.");
            int end = Array.IndexOf(buffer, terminator, 0, count);
            if (end >= 0 && end != count - 1) throw new InvalidDataException("Unexpected bytes after the PLC response.");
            frame.Write(buffer, 0, count);
            if (end >= 0) return frame.ToArray();
        }
        throw new InvalidDataException("PLC response exceeds the frame limit.");
    }

    private static async ValueTask<byte[]> ReadLengthPrefixedAsync(Stream stream, CancellationToken token)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
        if (size > 512) throw new InvalidDataException("FA-M3 response exceeds maximum payload length.");
        byte[] frame = new byte[4 + size];
        header.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(4), token).ConfigureAwait(false);
        return frame;
    }

    private void Close()
    {
        datagramSocket?.Dispose();
        datagramSocket = null;
        socket?.Dispose();
        socket = null;
    }

    public void Dispose()
    {
        gate.Wait();
        try { disposed = true; Close(); }
        finally { gate.Release(); }
        GC.SuppressFinalize(this);
    }
}
