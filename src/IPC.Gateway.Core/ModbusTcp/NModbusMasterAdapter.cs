using IPC.Plc.Communication.Core;
using NModbus;

namespace IPC.Plc.Communication.ModbusTcp;

/// <summary>
/// Keeps the gateway's Modbus limits and byte representation independent from
/// the NModbus transport used by TCP, RTU and ASCII drivers.
/// </summary>
public sealed class NModbusMasterAdapter : IModbusMasterAdapter
{
    public const int MaxReadBits = 2000;
    public const int MaxWriteBits = 1968;
    public const int MaxReadRegisters = 125;
    public const int MaxWriteRegisters = 123;

    private readonly IModbusMaster _master;
    private readonly int _timeoutMilliseconds;
    private readonly byte _unitId;
    private readonly ModbusDriverOptions _options;
    private readonly SemaphoreSlim _operationLock;
    private readonly bool _ownsMaster;
    private readonly bool _ownsOperationLock;
    private bool _disposed;

    public NModbusMasterAdapter(IModbusMaster master, byte unitId, int timeoutMilliseconds)
        : this(master, unitId, timeoutMilliseconds, new ModbusDriverOptions())
    {
    }

    internal NModbusMasterAdapter(IModbusMaster master, byte unitId, int timeoutMilliseconds, ModbusDriverOptions options)
        : this(master, unitId, timeoutMilliseconds, new SemaphoreSlim(1, 1), true, true, options)
    {
    }

    private NModbusMasterAdapter(
        IModbusMaster master,
        byte unitId,
        int timeoutMilliseconds,
        SemaphoreSlim operationLock,
        bool ownsMaster,
        bool ownsOperationLock,
        ModbusDriverOptions options)
    {
        _master = master ?? throw new ArgumentNullException(nameof(master));
        _unitId = unitId;
        _options = options;
        _operationLock = operationLock ?? throw new ArgumentNullException(nameof(operationLock));
        _ownsMaster = ownsMaster;
        _ownsOperationLock = ownsOperationLock;

        _timeoutMilliseconds = timeoutMilliseconds > 0 ? timeoutMilliseconds : 3000;
        // A new shared adapter can be created in the middle of another station's request.
        if (ownsMaster) ConfigureTransport();
    }

    private void ConfigureTransport()
    {
        var transport = _master.Transport;
        if (transport.ReadTimeout != _timeoutMilliseconds) transport.ReadTimeout = _timeoutMilliseconds;
        if (transport.WriteTimeout != _timeoutMilliseconds) transport.WriteTimeout = _timeoutMilliseconds;
        transport.Retries = 0;
    }

    public static NModbusMasterAdapter CreateShared(
        IModbusMaster master,
        byte unitId,
        int timeoutMilliseconds,
        SemaphoreSlim operationLock)
    {
        return new NModbusMasterAdapter(
            master,
            unitId,
            timeoutMilliseconds,
            operationLock,
            false,
            false,
            new ModbusDriverOptions());
    }

    public bool[] ReadBits(bool discreteInputs, int startAddress, int count)
    {
        ValidateRange(startAddress, count);
        ThrowIfDisposed();
        _operationLock.Wait();
        try
        {
            if (!_ownsMaster) ConfigureTransport();
            bool[] result = new bool[count];
            int copied = 0;
            while (copied < count)
            {
                ushort segmentCount = ToUInt16(Math.Min(_options.MaxReadBits, count - copied));
                ushort address = ToUInt16(startAddress + copied);
                bool[] segment = discreteInputs
                    ? _master.ReadInputs(_unitId, address, segmentCount)
                    : _master.ReadCoils(_unitId, address, segmentCount);
                Array.Copy(segment, 0, result, copied, segmentCount);
                copied += segmentCount;
            }
            return result;
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public byte[] ReadRegisters(bool inputRegisters, int startAddress, int count)
    {
        ValidateRange(startAddress, count);
        ThrowIfDisposed();
        _operationLock.Wait();
        try
        {
            if (!_ownsMaster) ConfigureTransport();
            ushort[] result = new ushort[count];
            int copied = 0;
            while (copied < count)
            {
                ushort segmentCount = ToUInt16(Math.Min(_options.MaxReadRegisters, count - copied));
                ushort address = ToUInt16(startAddress + copied);
                ushort[] segment = inputRegisters
                    ? _master.ReadInputRegisters(_unitId, address, segmentCount)
                    : _master.ReadHoldingRegisters(_unitId, address, segmentCount);
                Array.Copy(segment, 0, result, copied, segmentCount);
                copied += segmentCount;
            }
            return ToBigEndianBytes(result);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public void WriteBits(int startAddress, bool[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        ValidateRange(startAddress, values.Length);
        ThrowIfDisposed();
        _operationLock.Wait();
        try
        {
            if (!_ownsMaster) ConfigureTransport();
            int written = 0;
            while (written < values.Length)
            {
                int segmentCount = Math.Min(_options.MaxWriteBits, values.Length - written);
                ushort address = ToUInt16(startAddress + written);
                if (segmentCount == 1)
                {
                    PlcHaWrite.BeforeSegment();
                    _master.WriteSingleCoil(_unitId, address, values[written]);
                }
                else
                {
                    bool[] segment = new bool[segmentCount];
                    Array.Copy(values, written, segment, 0, segmentCount);
                    PlcHaWrite.BeforeSegment();
                    _master.WriteMultipleCoils(_unitId, address, segment);
                }
                written += segmentCount;
            }
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public void WriteRegisters(int startAddress, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        ushort[] values = FromBigEndianBytes(data);
        ValidateRange(startAddress, values.Length);
        ThrowIfDisposed();
        _operationLock.Wait();
        try
        {
            if (!_ownsMaster) ConfigureTransport();
            WriteRegisterSegments(startAddress, values);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public async ValueTask<bool[]> ReadBitsAsync(
        bool discreteInputs,
        int startAddress,
        int count,
        CancellationToken cancellationToken)
    {
        ValidateRange(startAddress, count);
        ThrowIfDisposed();
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_ownsMaster) ConfigureTransport();
            bool[] result = new bool[count];
            int copied = 0;
            while (copied < count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ushort segmentCount = ToUInt16(Math.Min(_options.MaxReadBits, count - copied));
                ushort address = ToUInt16(startAddress + copied);
                bool[] segment = discreteInputs
                    ? await _master.ReadInputsAsync(_unitId, address, segmentCount).ConfigureAwait(false)
                    : await _master.ReadCoilsAsync(_unitId, address, segmentCount).ConfigureAwait(false);
                Array.Copy(segment, 0, result, copied, segmentCount);
                copied += segmentCount;
            }
            return result;
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public async ValueTask<byte[]> ReadRegistersAsync(
        bool inputRegisters,
        int startAddress,
        int count,
        CancellationToken cancellationToken)
    {
        ValidateRange(startAddress, count);
        ThrowIfDisposed();
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_ownsMaster) ConfigureTransport();
            ushort[] result = new ushort[count];
            int copied = 0;
            while (copied < count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ushort segmentCount = ToUInt16(Math.Min(_options.MaxReadRegisters, count - copied));
                ushort address = ToUInt16(startAddress + copied);
                ushort[] segment = inputRegisters
                    ? await _master.ReadInputRegistersAsync(_unitId, address, segmentCount).ConfigureAwait(false)
                    : await _master.ReadHoldingRegistersAsync(_unitId, address, segmentCount).ConfigureAwait(false);
                Array.Copy(segment, 0, result, copied, segmentCount);
                copied += segmentCount;
            }
            return ToBigEndianBytes(result);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public async ValueTask WriteBitsAsync(
        int startAddress,
        bool[] values,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        ValidateRange(startAddress, values.Length);
        ThrowIfDisposed();
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_ownsMaster) ConfigureTransport();
            int written = 0;
            while (written < values.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int segmentCount = Math.Min(_options.MaxWriteBits, values.Length - written);
                ushort address = ToUInt16(startAddress + written);
                if (segmentCount == 1)
                {
                    await PlcHaWrite.BeforeSegmentAsync().ConfigureAwait(false);
                    await _master.WriteSingleCoilAsync(_unitId, address, values[written]).ConfigureAwait(false);
                }
                else
                {
                    bool[] segment = new bool[segmentCount];
                    Array.Copy(values, written, segment, 0, segmentCount);
                    await PlcHaWrite.BeforeSegmentAsync().ConfigureAwait(false);
                    await _master.WriteMultipleCoilsAsync(_unitId, address, segment).ConfigureAwait(false);
                }
                written += segmentCount;
            }
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public async ValueTask WriteRegistersAsync(
        int startAddress,
        byte[] data,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);
        ushort[] values = FromBigEndianBytes(data);
        ValidateRange(startAddress, values.Length);
        ThrowIfDisposed();
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_ownsMaster) ConfigureTransport();
            int written = 0;
            while (written < values.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int segmentCount = Math.Min(_options.MaxWriteRegisters, values.Length - written);
                ushort address = ToUInt16(startAddress + written);
                if (segmentCount == 1 && !_options.UseMultipleRegisterWrite)
                {
                    await PlcHaWrite.BeforeSegmentAsync().ConfigureAwait(false);
                    await _master.WriteSingleRegisterAsync(_unitId, address, values[written]).ConfigureAwait(false);
                }
                else
                {
                    ushort[] segment = new ushort[segmentCount];
                    Array.Copy(values, written, segment, 0, segmentCount);
                    await PlcHaWrite.BeforeSegmentAsync().ConfigureAwait(false);
                    await _master.WriteMultipleRegistersAsync(_unitId, address, segment).ConfigureAwait(false);
                }
                written += segmentCount;
            }
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_ownsMaster)
            _master.Dispose();
        if (_ownsOperationLock)
            _operationLock.Dispose();
    }

    private void WriteRegisterSegments(int startAddress, ushort[] values)
    {
        int written = 0;
        while (written < values.Length)
        {
            int segmentCount = Math.Min(_options.MaxWriteRegisters, values.Length - written);
            ushort address = ToUInt16(startAddress + written);
            if (segmentCount == 1 && !_options.UseMultipleRegisterWrite)
            {
                PlcHaWrite.BeforeSegment();
                _master.WriteSingleRegister(_unitId, address, values[written]);
            }
            else
            {
                ushort[] segment = new ushort[segmentCount];
                Array.Copy(values, written, segment, 0, segmentCount);
                PlcHaWrite.BeforeSegment();
                _master.WriteMultipleRegisters(_unitId, address, segment);
            }
            written += segmentCount;
        }
    }

    private static ushort[] FromBigEndianBytes(byte[] data)
    {
        int byteCount = data.Length % 2 == 0 ? data.Length : data.Length + 1;
        ushort[] registers = new ushort[byteCount / 2];
        for (int i = 0; i < registers.Length; i++)
        {
            int offset = i * 2;
            byte low = offset + 1 < data.Length ? data[offset + 1] : (byte)0;
            registers[i] = (ushort)((data[offset] << 8) | low);
        }
        return registers;
    }

    private static byte[] ToBigEndianBytes(ushort[] registers)
    {
        byte[] data = new byte[registers.Length * 2];
        for (int i = 0; i < registers.Length; i++)
        {
            data[i * 2] = (byte)(registers[i] >> 8);
            data[i * 2 + 1] = (byte)registers[i];
        }
        return data;
    }

    private static void ValidateRange(int address, int count)
    {
        if (address < 0 || count <= 0 || (long)address + count > 65536)
            throw new ArgumentOutOfRangeException(nameof(address), "Modbus request extends outside the 16-bit address space.");
    }

    private static ushort ToUInt16(int value)
    {
        if (value < 0 || value > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(value), "Modbus address or count is outside the UInt16 range.");
        return (ushort)value;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
