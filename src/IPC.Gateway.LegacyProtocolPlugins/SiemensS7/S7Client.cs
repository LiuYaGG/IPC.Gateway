/*----------------------------------------------------------------
* 项目名称 ：IPC.Plc.Communication.SiemensS7
* 项目描述 ：
* 类 名 称 ：S7Client
* 类 描 述 ：
* 所在的域 ：
* 命名空间 ：IPC.Plc.Communication.SiemensS7
* 机器名称 ：UNKNOWN 
* CLR 版本 ：10.0.0
* 作    者 ：ipc
* 创建时间 ：2026-06-23 17:52:06
* 更新时间 ：2026-06-23 17:52:06
* 版 本 号 ：v1.0.0.0
*******************************************************************
* Copyright @ ipc 2026. All rights reserved.
*******************************************************************
//----------------------------------------------------------------*/
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using IPC.Plc.Communication.Core;

namespace IPC.Plc.Communication.SiemensS7
{
    
    
    
    
    
    
    
    
    
    public sealed class S7Client : IHaGuardedWriteClient, IPlcClient, IPlcBatchReadClient, IAsyncPlcClient, IAsyncPlcBatchReadClient, IPlcStringWriter
    {
        private const int DefaultPduSize = 240;
        private TcpClient _tcpClient;
        private NetworkStream _stream;
        private ushort _sequence;
        private readonly PlcConnectionOptions _options;
        private readonly int _maxItemsPerRequest;
        private int _pduSize;
        private bool _negotiated;

        public S7Client(PlcConnectionOptions options)
        {
            if (options == null)
                throw new ArgumentNullException("options");

            _options = options;
            if (_options.Port <= 0)
                _options.Port = 102;
            S7DriverOptions driverOptions = S7DriverOptions.Parse(options);
            ControllerProfile = driverOptions.ControllerProfile;
            LocalTsap = driverOptions.LocalTsap;
            RemoteTsap = driverOptions.ResolveRemoteTsap(options.Rack, options.Slot);
            _maxItemsPerRequest = driverOptions.MaxItemsPerRequest;
            _pduSize = DefaultPduSize;
        }

        public string ControllerProfile { get; private set; }
        public ushort LocalTsap { get; private set; }
        public ushort RemoteTsap { get; private set; }
        public bool IsConnected { get { return _negotiated && _tcpClient != null && _tcpClient.Connected && _stream != null; } }
        public PlcProtocol Protocol { get { return PlcProtocol.SiemensS7; } }

        public void Connect()
        {
            if (IsConnected)
                return;

            Disconnect();
            try
            {
                _tcpClient = new TcpClient();
                IAsyncResult async = _tcpClient.BeginConnect(_options.Host, _options.Port, null, null);
                if (!async.AsyncWaitHandle.WaitOne(_options.TimeoutMilliseconds))
                    throw new TimeoutException("连接 Siemens S7 PLC 超时。");

                _tcpClient.EndConnect(async);
                _tcpClient.ReceiveTimeout = _options.TimeoutMilliseconds;
                _tcpClient.SendTimeout = _options.TimeoutMilliseconds;
                _stream = _tcpClient.GetStream();

                SendIsoConnectionRequest();
                SendSetupCommunication();
                _negotiated = true;
            }
            catch
            {
                Disconnect();
                throw;
            }
        }

        public async ValueTask ConnectAsync(CancellationToken cancellationToken)
        {
            if (IsConnected)
                return;

            Disconnect();
            try
            {
                _tcpClient = new TcpClient();
                await _tcpClient.ConnectAsync(_options.Host, _options.Port, cancellationToken).ConfigureAwait(false);
                _tcpClient.ReceiveTimeout = _options.TimeoutMilliseconds;
                _tcpClient.SendTimeout = _options.TimeoutMilliseconds;
                _stream = _tcpClient.GetStream();

                await SendIsoConnectionRequestAsync(cancellationToken).ConfigureAwait(false);
                await SendSetupCommunicationAsync(cancellationToken).ConfigureAwait(false);
                _negotiated = true;
            }
            catch
            {
                Disconnect();
                throw;
            }
        }

        public void Disconnect()
        {
            _negotiated = false;
            _pduSize = DefaultPduSize;
            if (_stream != null)
                _stream.Dispose();
            if (_tcpClient != null)
                _tcpClient.Close();
            _stream = null;
            _tcpClient = null;
        }

        public ValueTask DisconnectAsync(CancellationToken cancellationToken)
        {
            Disconnect();
            return ValueTask.CompletedTask;
        }

        public PlcReadResult Read(string address, PlcDataType dataType, int elementCount, int elementOffset)
        {
            if (elementCount <= 0)
                throw new ArgumentOutOfRangeException("elementCount");
            if (elementOffset < 0)
                throw new ArgumentOutOfRangeException("elementOffset");

            S7Address s7Address = BuildAddress(address, dataType, elementOffset);
            if (dataType == PlcDataType.String)
            {
                int stringByteCount = S7DataCodec.GetReadByteCount(dataType, s7Address.BitOffset, elementCount);
                byte[] stringData = ReadBytes(s7Address, stringByteCount);
                object stringValue = S7DataCodec.Decode(dataType, stringData, 0, elementCount);
                return new PlcReadResult(0, GetTypeName(dataType), stringValue);
            }

            int byteCount = S7DataCodec.GetReadByteCount(dataType, s7Address.BitOffset, elementCount);
            byte[] data = ReadBytes(s7Address, byteCount);
            object value = S7DataCodec.Decode(dataType, data, s7Address.BitOffset, elementCount);
            return new PlcReadResult(0, GetTypeName(dataType), value);
        }

        public async ValueTask<PlcReadResult> ReadAsync(
            string address,
            PlcDataType dataType,
            int elementCount,
            int elementOffset,
            CancellationToken cancellationToken)
        {
            if (elementCount <= 0)
                throw new ArgumentOutOfRangeException("elementCount");
            if (elementOffset < 0)
                throw new ArgumentOutOfRangeException("elementOffset");

            S7Address s7Address = BuildAddress(address, dataType, elementOffset);
            if (dataType == PlcDataType.String)
            {
                int stringByteCount = S7DataCodec.GetReadByteCount(dataType, s7Address.BitOffset, elementCount);
                byte[] stringData = await ReadBytesAsync(s7Address, stringByteCount, cancellationToken).ConfigureAwait(false);
                object stringValue = S7DataCodec.Decode(dataType, stringData, 0, elementCount);
                return new PlcReadResult(0, GetTypeName(dataType), stringValue);
            }

            int byteCount = S7DataCodec.GetReadByteCount(dataType, s7Address.BitOffset, elementCount);
            byte[] data = await ReadBytesAsync(s7Address, byteCount, cancellationToken).ConfigureAwait(false);
            object value = S7DataCodec.Decode(dataType, data, s7Address.BitOffset, elementCount);
            return new PlcReadResult(0, GetTypeName(dataType), value);
        }

        public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests)
        {
            if (!IsConnected)
                Connect();

            if (CanUseContiguousReadPlan(requests))
            {
                return S7BatchReadExecutor.ReadMany(requests, new S7BatchReadContext
                {
                    BuildAddress = BuildAddress,
                    ReadBytes = ReadBytes,
                    GetTypeName = GetTypeName,
                    MaxReadBytes = GetMaxDataBytesPerPacket()
                });
            }
            return S7MultiReadExecutor.ReadMany(requests, this);
        }

        public async ValueTask<IList<PlcBatchReadResult>> ReadManyAsync(
            IList<PlcBatchReadRequest> requests,
            CancellationToken cancellationToken)
        {
            if (!IsConnected)
                await ConnectAsync(cancellationToken).ConfigureAwait(false);

            if (CanUseContiguousReadPlan(requests))
            {
                return await S7BatchReadExecutor.ReadManyAsync(requests, new S7AsyncBatchReadContext
                {
                    BuildAddress = BuildAddress,
                    ReadBytesAsync = ReadBytesAsync,
                    GetTypeName = GetTypeName,
                    MaxReadBytes = GetMaxDataBytesPerPacket()
                }, cancellationToken).ConfigureAwait(false);
            }
            return await S7MultiReadExecutor.ReadManyAsync(requests, this, cancellationToken).ConfigureAwait(false);
        }

        public void Write(string address, PlcDataType dataType, string valueText, int elementOffset)
        {
            if (dataType == PlcDataType.String)
                throw new ArgumentException("S7 STRING writes require the configured string capacity.");
            Write(address, dataType, valueText, 1, elementOffset);
        }

        public void Write(string address, PlcDataType dataType, string valueText, int elementCount, int elementOffset)
        {
            if (elementOffset < 0)
                throw new ArgumentOutOfRangeException("elementOffset");

            int writeCount = S7DataCodec.GetElementCount(dataType, valueText, 1);
            S7Address s7Address = BuildAddress(address, dataType, elementOffset);
            byte[] data = dataType == PlcDataType.String
                ? S7DataCodec.EncodeString(valueText, elementCount)
                : S7DataCodec.Encode(dataType, valueText);

            if (S7DataCodec.IsBoolType(dataType))
            {
                WriteBits(s7Address, data, writeCount);
                return;
            }

            WriteBytes(s7Address, data);
        }

        public async ValueTask WriteAsync(
            string address,
            PlcDataType dataType,
            string valueText,
            int elementOffset,
            CancellationToken cancellationToken)
        {
            if (dataType == PlcDataType.String)
                throw new ArgumentException("S7 STRING writes require the configured string capacity.");
            await WriteAsync(address, dataType, valueText, 1, elementOffset, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask WriteStringAsync(string address, string value, int capacity, int elementOffset, CancellationToken cancellationToken)
            => WriteAsync(address, PlcDataType.String, value, capacity, elementOffset, cancellationToken);

        public async ValueTask WriteAsync(string address, PlcDataType dataType, string valueText,
            int elementCount, int elementOffset, CancellationToken cancellationToken)
        {
            if (elementOffset < 0)
                throw new ArgumentOutOfRangeException("elementOffset");

            int writeCount = S7DataCodec.GetElementCount(dataType, valueText, 1);
            S7Address s7Address = BuildAddress(address, dataType, elementOffset);
            byte[] data = dataType == PlcDataType.String
                ? S7DataCodec.EncodeString(valueText, elementCount)
                : S7DataCodec.Encode(dataType, valueText);

            if (S7DataCodec.IsBoolType(dataType))
            {
                await WriteBitsAsync(s7Address, data, writeCount, cancellationToken).ConfigureAwait(false);
                return;
            }

            await WriteBytesAsync(s7Address, data, cancellationToken).ConfigureAwait(false);
        }

        public void Dispose()
        {
            Disconnect();
        }

        internal int MaxItemsPerRequest { get { return _maxItemsPerRequest; } }
        internal int NegotiatedPduSize { get { return Math.Max(64, _pduSize); } }

        internal S7Address BuildBatchAddress(PlcBatchReadRequest request)
        {
            return BuildAddress(request.Address, request.DataType, request.ElementOffset);
        }

        internal string GetBatchTypeName(PlcDataType dataType)
        {
            return GetTypeName(dataType);
        }

        private bool CanUseContiguousReadPlan(IList<PlcBatchReadRequest> requests)
        {
            if (requests == null || requests.Count < 2)
                return false;

            try
            {
                S7BatchReadContext context = new S7BatchReadContext { BuildAddress = BuildAddress };
                List<S7BatchReadItem> items = new List<S7BatchReadItem>(requests.Count);
                for (int i = 0; i < requests.Count; i++)
                {
                    if (requests[i] == null)
                        return false;
                    items.Add(S7BatchReadItem.Create(i, requests[i], context));
                }

                string groupKey = items[0].GroupKey;
                if (items.Exists(item => !string.Equals(item.GroupKey, groupKey, StringComparison.Ordinal)))
                    return false;
                items.Sort((left, right) => left.StartByte.CompareTo(right.StartByte));
                int coveredEnd = items[0].EndByte;
                for (int i = 1; i < items.Count; i++)
                {
                    if (items[i].StartByte > coveredEnd + 1)
                        return false;
                    coveredEnd = Math.Max(coveredEnd, items[i].EndByte);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private S7Address BuildAddress(string address, PlcDataType dataType, int elementOffset)
        {
            return S7Address.Parse(address, dataType, elementOffset);
        }

        private byte[] ReadBytes(S7Address address, int byteCount)
        {
            if (!IsConnected)
                Connect();

            if (byteCount <= 0)
                throw new ArgumentOutOfRangeException("byteCount");

            address.AddByteOffset(byteCount - 1);
            MemoryStream result = new MemoryStream();
            int offset = 0;
            while (offset < byteCount)
            {
                int chunk = Math.Min(GetMaxDataBytesPerPacket(), byteCount - offset);
                S7Address chunkAddress = address.AddByteOffset(offset);
                byte[] response = SendS7(BuildReadRequest(chunkAddress, chunk));
                byte[] data = ParseReadResponse(response);
                result.Write(data, 0, data.Length);
                offset += chunk;
            }

            return result.ToArray();
        }

        private async ValueTask<byte[]> ReadBytesAsync(
            S7Address address,
            int byteCount,
            CancellationToken cancellationToken)
        {
            if (!IsConnected)
                await ConnectAsync(cancellationToken).ConfigureAwait(false);

            if (byteCount <= 0)
                throw new ArgumentOutOfRangeException("byteCount");

            address.AddByteOffset(byteCount - 1);
            MemoryStream result = new MemoryStream();
            int offset = 0;
            while (offset < byteCount)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int chunk = Math.Min(GetMaxDataBytesPerPacket(), byteCount - offset);
                S7Address chunkAddress = address.AddByteOffset(offset);
                byte[] response = await SendS7Async(BuildReadRequest(chunkAddress, chunk), cancellationToken).ConfigureAwait(false);
                byte[] data = ParseReadResponse(response);
                result.Write(data, 0, data.Length);
                offset += chunk;
            }

            return result.ToArray();
        }

        private void WriteBytes(S7Address address, byte[] data)
        {
            if (!IsConnected)
                Connect();

            if (data == null || data.Length == 0)
                throw new ArgumentException("写入数据不能为空。", "data");

            address.AddByteOffset(data.Length - 1);
            int offset = 0;
            while (offset < data.Length)
            {
                int chunk = Math.Min(GetMaxWriteDataBytesPerPacket(), data.Length - offset);
                byte[] chunkData = Slice(data, offset, chunk);
                S7Address chunkAddress = address.AddByteOffset(offset);
                byte[] response = SendS7(BuildWriteRequest(chunkAddress, chunkData));
                ParseWriteResponse(response);
                offset += chunk;
            }
        }

        private async ValueTask WriteBytesAsync(
            S7Address address,
            byte[] data,
            CancellationToken cancellationToken)
        {
            if (!IsConnected)
                await ConnectAsync(cancellationToken).ConfigureAwait(false);

            if (data == null || data.Length == 0)
                throw new ArgumentException("Write data cannot be empty.", "data");

            address.AddByteOffset(data.Length - 1);
            int offset = 0;
            while (offset < data.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int chunk = Math.Min(GetMaxWriteDataBytesPerPacket(), data.Length - offset);
                byte[] chunkData = Slice(data, offset, chunk);
                S7Address chunkAddress = address.AddByteOffset(offset);
                byte[] response = await SendS7Async(BuildWriteRequest(chunkAddress, chunkData), cancellationToken).ConfigureAwait(false);
                ParseWriteResponse(response);
                offset += chunk;
            }
        }

        private void WriteBits(S7Address address, byte[] values, int bitCount)
        {
            if (!IsConnected)
                Connect();
            foreach (byte[] request in BuildBitWriteRequests(address, values, bitCount))
                ParseWriteResponse(SendS7(request));
        }

        private async ValueTask WriteBitsAsync(
            S7Address address, byte[] values, int bitCount, CancellationToken cancellationToken)
        {
            if (!IsConnected)
                await ConnectAsync(cancellationToken).ConfigureAwait(false);
            foreach (byte[] request in BuildBitWriteRequests(address, values, bitCount))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ParseWriteResponse(await SendS7Async(request, cancellationToken).ConfigureAwait(false));
            }
        }

        private IEnumerable<byte[]> BuildBitWriteRequests(S7Address address, byte[] values, int bitCount)
        {
            address.AddBitOffset(bitCount - 1);
            for (int offset = 0; offset < bitCount;)
            {
                S7Address current = address.AddBitOffset(offset);
                int wholeBytes = Math.Min((bitCount - offset) / 8, GetMaxWriteDataBytesPerPacket());
                if (current.BitOffset != 0 || wholeBytes == 0)
                {
                    yield return BuildBitWriteRequest(current, values[offset] != 0);
                    offset++;
                    continue;
                }

                byte[] packed = new byte[wholeBytes];
                for (int bit = 0; bit < wholeBytes * 8; bit++)
                    if (values[offset + bit] != 0)
                        packed[bit / 8] |= (byte)(1 << (bit % 8));
                yield return BuildWriteRequest(current, packed);
                offset += wholeBytes * 8;
            }
        }

        private int GetMaxDataBytesPerPacket()
        {
            return Math.Max(1, _pduSize - 18);
        }

        private int GetMaxWriteDataBytesPerPacket()
        {
            return Math.Max(1, (_pduSize - 28) & ~1);
        }

        private void SendIsoConnectionRequest()
        {
            byte[] packet = new byte[]
            {
                0x03, 0x00, 0x00, 0x16,
                0x11, 0xE0, 0x00, 0x00, 0x00, 0x01, 0x00,
                0xC0, 0x01, 0x0A,
                0xC1, 0x02, (byte)(LocalTsap >> 8), (byte)LocalTsap,
                0xC2, 0x02, (byte)(RemoteTsap >> 8), (byte)RemoteTsap
            };

            _stream.Write(packet, 0, packet.Length);
            PlcDiagnosticTrace.Record("TX", packet);
            byte[] response = ReadTpkt();
            if (response.Length < 7 || response[5] != 0xD0)
                throw new InvalidOperationException("ISO-on-TCP 连接确认失败。");
        }

        private async ValueTask SendIsoConnectionRequestAsync(CancellationToken cancellationToken)
        {
            byte[] packet = new byte[]
            {
                0x03, 0x00, 0x00, 0x16,
                0x11, 0xE0, 0x00, 0x00, 0x00, 0x01, 0x00,
                0xC0, 0x01, 0x0A,
                0xC1, 0x02, (byte)(LocalTsap >> 8), (byte)LocalTsap,
                0xC2, 0x02, (byte)(RemoteTsap >> 8), (byte)RemoteTsap
            };

            await _stream.WriteAsync(packet, 0, packet.Length, cancellationToken).ConfigureAwait(false);
            PlcDiagnosticTrace.Record("TX", packet);
            byte[] response = await ReadTpktAsync(cancellationToken).ConfigureAwait(false);
            if (response.Length < 7 || response[5] != 0xD0)
                throw new InvalidOperationException("ISO-on-TCP connection confirm failed.");
        }

        private void SendSetupCommunication()
        {
            byte[] request = new byte[]
            {
                0x32, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x08, 0x00, 0x00,
                0xF0, 0x00, 0x00, 0x01, 0x00, 0x01, 0x03, 0xC0
            };

            byte[] response = SendS7(request);
            _pduSize = ParseSetupResponse(response, request);
        }

        private async ValueTask SendSetupCommunicationAsync(CancellationToken cancellationToken)
        {
            byte[] request = new byte[]
            {
                0x32, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x08, 0x00, 0x00,
                0xF0, 0x00, 0x00, 0x01, 0x00, 0x01, 0x03, 0xC0
            };

            byte[] response = await SendS7Async(request, cancellationToken).ConfigureAwait(false);
            _pduSize = ParseSetupResponse(response, request);
        }

        private int ParseSetupResponse(byte[] response, byte[] request)
        {
            int s7 = GetS7Offset(response);
            EnsureAckData(response, s7);
            if (response.Length != s7 + 20 || response[4] != 2 || response[5] != 0xF0 || response[6] != 0x80 ||
                response[s7 + 4] != request[4] || response[s7 + 5] != request[5] ||
                response[s7 + 6] != 0 || response[s7 + 7] != 8 || response[s7 + 8] != 0 || response[s7 + 9] != 0 ||
                response[s7 + 12] != 0xF0 || (response[s7 + 14] | response[s7 + 15]) == 0 ||
                (response[s7 + 16] | response[s7 + 17]) == 0)
                throw new InvalidOperationException("S7 Setup Communication 响应与请求不匹配或参数无效。");

            int negotiated = (response[s7 + 18] << 8) | response[s7 + 19];
            if (negotiated < 64 || negotiated > ((request[16] << 8) | request[17]))
                throw new InvalidOperationException("S7 Setup Communication 协商的 PDU 长度无效。");
            return negotiated;
        }

        private byte[] BuildReadRequest(S7Address address, int byteCount)
        {
            MemoryStream stream = new MemoryStream();
            WriteS7JobHeader(stream, 14, 0);
            stream.WriteByte(0x04);
            stream.WriteByte(0x01);
            WriteAddressItem(stream, address, byteCount);
            return stream.ToArray();
        }

        internal void ReadItemBatch(IList<S7MultiReadItem> items)
        {
            byte[] response = SendS7(BuildMultiReadRequest(items));
            ParseMultiReadResponse(response, items);
        }

        internal async ValueTask ReadItemBatchAsync(
            IList<S7MultiReadItem> items,
            CancellationToken cancellationToken)
        {
            byte[] request = BuildMultiReadRequest(items);
            byte[] response = await SendS7Async(request, cancellationToken).ConfigureAwait(false);
            ParseMultiReadResponse(response, items);
        }

        internal byte[] BuildMultiReadRequest(IList<S7MultiReadItem> items)
        {
            if (items == null || items.Count == 0 || items.Count > 255)
                throw new ArgumentOutOfRangeException(nameof(items));

            MemoryStream stream = new MemoryStream();
            WriteS7JobHeader(stream, 2 + (12 * items.Count), 0);
            stream.WriteByte(0x04);
            stream.WriteByte((byte)items.Count);
            for (int i = 0; i < items.Count; i++)
                WriteAddressItem(stream, items[i].Address, items[i].ByteCount);
            return stream.ToArray();
        }

        private byte[] BuildWriteRequest(S7Address address, byte[] data)
        {
            int dataLength = 4 + data.Length + (data.Length % 2);
            MemoryStream stream = new MemoryStream();
            WriteS7JobHeader(stream, 14, dataLength);
            stream.WriteByte(0x05);
            stream.WriteByte(0x01);
            WriteAddressItem(stream, address, data.Length);
            stream.WriteByte(0x00);
            stream.WriteByte(0x04);
            WriteUInt16(stream, (ushort)(data.Length * 8));
            stream.Write(data, 0, data.Length);
            if ((data.Length % 2) != 0)
                stream.WriteByte(0x00);
            return stream.ToArray();
        }

        private byte[] BuildBitWriteRequest(S7Address address, bool value)
        {
            using MemoryStream stream = new MemoryStream();
            WriteS7JobHeader(stream, 14, 6);
            stream.WriteByte(0x05);
            stream.WriteByte(0x01);
            WriteAddressItem(stream, address, 1, true);
            stream.WriteByte(0x00);
            stream.WriteByte(0x03);
            WriteUInt16(stream, 1);
            stream.WriteByte(value ? (byte)1 : (byte)0);
            stream.WriteByte(0);
            return stream.ToArray();
        }

        private void WriteS7JobHeader(Stream stream, int parameterLength, int dataLength)
        {
            ushort seq = NextSequence();
            stream.WriteByte(0x32);
            stream.WriteByte(0x01);
            stream.WriteByte(0x00);
            stream.WriteByte(0x00);
            WriteUInt16(stream, seq);
            WriteUInt16(stream, (ushort)parameterLength);
            WriteUInt16(stream, (ushort)dataLength);
        }

        private void WriteAddressItem(Stream stream, S7Address address, int byteCount)
        {
            WriteAddressItem(stream, address, byteCount, false);
        }

        private void WriteAddressItem(Stream stream, S7Address address, int amount, bool bitTransport)
        {
            int bitAddress = address.ByteOffset * 8 + (bitTransport ? address.BitOffset : 0);
            stream.WriteByte(0x12);
            stream.WriteByte(0x0A);
            stream.WriteByte(0x10);
            stream.WriteByte(bitTransport ? (byte)0x01 : (byte)0x02);
            WriteUInt16(stream, (ushort)amount);
            WriteUInt16(stream, address.DbNumber);
            stream.WriteByte(address.Area);
            stream.WriteByte((byte)((bitAddress >> 16) & 0xFF));
            stream.WriteByte((byte)((bitAddress >> 8) & 0xFF));
            stream.WriteByte((byte)(bitAddress & 0xFF));
        }

        private byte[] SendS7(byte[] s7Payload)
        {
            if (_stream == null)
                throw new InvalidOperationException("PLC 尚未连接。");

            byte[] packet = WrapS7(s7Payload);
            if (s7Payload.Length > 10 && s7Payload[10] == 5) PlcHaWrite.BeforeSegment();
            _stream.Write(packet, 0, packet.Length);
            PlcDiagnosticTrace.Record("TX", packet);
            return ReadTpkt();
        }

        private async ValueTask<byte[]> SendS7Async(
            byte[] s7Payload,
            CancellationToken cancellationToken)
        {
            if (_stream == null)
                throw new InvalidOperationException("PLC is not connected.");

            byte[] packet = WrapS7(s7Payload);
            if (s7Payload.Length > 10 && s7Payload[10] == 5) await PlcHaWrite.BeforeSegmentAsync().ConfigureAwait(false);
            await _stream.WriteAsync(packet, 0, packet.Length, cancellationToken).ConfigureAwait(false);
            PlcDiagnosticTrace.Record("TX", packet);
            return await ReadTpktAsync(cancellationToken).ConfigureAwait(false);
        }

        private byte[] WrapS7(byte[] s7Payload)
        {
            int length = s7Payload.Length + 7;
            byte[] packet = new byte[length];
            packet[0] = 0x03;
            packet[1] = 0x00;
            packet[2] = (byte)(length >> 8);
            packet[3] = (byte)(length & 0xFF);
            packet[4] = 0x02;
            packet[5] = 0xF0;
            packet[6] = 0x80;
            Buffer.BlockCopy(s7Payload, 0, packet, 7, s7Payload.Length);
            return packet;
        }

        private byte[] ParseReadResponse(byte[] response)
        {
            int s7 = GetS7Offset(response);
            EnsureAckData(response, s7);
            int parameterLength = ReadUInt16(response, s7 + 6);
            int dataOffset = s7 + 12 + parameterLength;
            if (response.Length < dataOffset + 4)
                throw new InvalidOperationException("S7 读取响应过短。");

            byte returnCode = response[dataOffset];
            if (returnCode != 0xFF)
                throw S7ProtocolErrors.Item(returnCode, "read");
            if (false && returnCode != 0xFF)
                throw new InvalidOperationException("S7 读取失败，返回码: 0x" + returnCode.ToString("X2"));

            int bitLength = ReadUInt16(response, dataOffset + 2);
            int byteLength = (bitLength + 7) / 8;
            if (response.Length < dataOffset + 4 + byteLength)
                throw new InvalidOperationException("S7 读取数据长度不足。");

            return Slice(response, dataOffset + 4, byteLength);
        }

        internal void ParseMultiReadResponse(byte[] response, IList<S7MultiReadItem> items)
        {
            int s7 = GetS7Offset(response);
            EnsureAckData(response, s7);
            int parameterLength = ReadUInt16(response, s7 + 6);
            int dataOffset = s7 + 12 + parameterLength;
            int dataEnd = dataOffset + ReadUInt16(response, s7 + 8);
            if (parameterLength < 2 || dataOffset > response.Length || dataEnd != response.Length ||
                response[s7 + 12] != 0x04 || response[s7 + 13] != items.Count)
                throw new InvalidOperationException("S7 multi-read response header is invalid.");

            // Snap7 can leave nonzero bytes in alignment slots. Determine the
            // complete layout from item lengths and the declared data boundary,
            // never from a fill byte's value. Hsl responses may omit alignment.
            int[] itemOffsets;
            if (!TryGetMultiReadItemOffsets(response, items, dataOffset, dataEnd, true, out itemOffsets) &&
                !TryGetMultiReadItemOffsets(response, items, dataOffset, dataEnd, false, out itemOffsets))
                throw new InvalidOperationException("S7 multi-read item length is invalid.");

            for (int i = 0; i < items.Count; i++)
            {
                dataOffset = itemOffsets[i];
                byte returnCode = response[dataOffset];
                S7MultiReadItem item = items[i];
                if (returnCode == 0xFF)
                {
                    item.Data = Slice(response, dataOffset + 4, item.ByteCount);
                    item.ErrorMessage = string.Empty;
                }
                else
                {
                    item.Data = new byte[0];
                    item.ErrorMessage = GetS7ItemError(returnCode);
                    item.FailureScope = returnCode == 0x01
                        ? PlcReadFailureScope.Device
                        : PlcReadFailureScope.Tag;
                }
            }
        }

        private static bool TryGetMultiReadItemOffsets(
            byte[] response, IList<S7MultiReadItem> items, int offset, int dataEnd,
            bool aligned, out int[] itemOffsets)
        {
            itemOffsets = new int[items.Count];
            int byteLength = 0;
            for (int i = 0; i < items.Count; i++)
            {
                if (offset > dataEnd - 4)
                    return false;
                itemOffsets[i] = offset;
                byte returnCode = response[offset];
                byte transportSize = response[offset + 1];
                int encodedLength = ReadUInt16(response, offset + 2);
                if (returnCode == 0xFF)
                {
                    if (transportSize != 0x03 && transportSize != 0x04 && transportSize != 0x05 &&
                        transportSize != 0x07 && transportSize != 0x09)
                        return false;
                    byteLength = transportSize == 0x07 || transportSize == 0x09
                        ? encodedLength : (encodedLength + 7) / 8;
                    if (byteLength != items[i].ByteCount)
                        return false;
                }
                else
                {
                    // Failed items carry no payload. Snap7 sets the length to
                    // four (the status header size); other servers use zero.
                    if (transportSize != 0x00 || (encodedLength != 0 && encodedLength != 4))
                        return false;
                    byteLength = 0;
                }
                offset += 4 + byteLength;
                if (offset > dataEnd)
                    return false;
                if (aligned && (byteLength % 2) != 0 && i < items.Count - 1)
                    offset++;
            }
            // Some servers also align the final odd-length item.
            return offset == dataEnd || ((byteLength % 2) != 0 && offset + 1 == dataEnd);
        }

        private static string GetS7ItemError(byte returnCode)
        {
            return "S7 item read failed: " + S7ProtocolErrors.Describe(returnCode);
        }

        private void ParseWriteResponse(byte[] response)
        {
            int s7 = GetS7Offset(response);
            EnsureAckData(response, s7);
            int parameterLength = ReadUInt16(response, s7 + 6);
            int dataOffset = s7 + 12 + parameterLength;
            if (response.Length < dataOffset + 1)
                throw new InvalidOperationException("S7 写入响应过短。");

            byte returnCode = response[dataOffset];
            if (returnCode != 0xFF)
                throw S7ProtocolErrors.Item(returnCode, "write");
            if (false && returnCode != 0xFF)
                throw new InvalidOperationException("S7 写入失败，返回码: 0x" + returnCode.ToString("X2"));
        }

        private void EnsureAckData(byte[] response, int s7)
        {
            if (response.Length < s7 + 12 || response[s7] != 0x32)
                throw new InvalidOperationException("S7 响应格式无效。");
            if (response[s7 + 1] != 0x03)
                throw new InvalidOperationException("S7 响应类型无效: 0x" + response[s7 + 1].ToString("X2"));

            byte errorClass = response[s7 + 10];
            byte errorCode = response[s7 + 11];
            if (errorClass != 0 || errorCode != 0)
                throw S7ProtocolErrors.Ack(errorClass, errorCode);
            if (false && (errorClass != 0 || errorCode != 0))
                throw new InvalidOperationException("S7 响应错误: class 0x" + errorClass.ToString("X2") + ", code 0x" + errorCode.ToString("X2"));
        }

        private int GetS7Offset(byte[] packet)
        {
            if (packet.Length < 7 || packet[0] != 0x03)
                throw new InvalidOperationException("TPKT 响应格式无效。");
            return 7;
        }

        private byte[] ReadTpkt()
        {
            byte[] header = ReadExact(4);
            if (header[0] != 0x03)
                throw new InvalidOperationException("TPKT 版本无效。");
            int length = (header[2] << 8) | header[3];
            if (length < 4)
                throw new InvalidOperationException("TPKT 长度无效。");

            byte[] packet = new byte[length];
            Buffer.BlockCopy(header, 0, packet, 0, 4);
            byte[] rest = ReadExact(length - 4);
            Buffer.BlockCopy(rest, 0, packet, 4, rest.Length);
            PlcDiagnosticTrace.Record("RX", packet);
            return packet;
        }

        private async ValueTask<byte[]> ReadTpktAsync(CancellationToken cancellationToken)
        {
            byte[] header = await ReadExactAsync(4, cancellationToken).ConfigureAwait(false);
            if (header[0] != 0x03)
                throw new InvalidOperationException("TPKT version is invalid.");
            int length = (header[2] << 8) | header[3];
            if (length < 4)
                throw new InvalidOperationException("TPKT length is invalid.");

            byte[] packet = new byte[length];
            Buffer.BlockCopy(header, 0, packet, 0, 4);
            byte[] rest = await ReadExactAsync(length - 4, cancellationToken).ConfigureAwait(false);
            Buffer.BlockCopy(rest, 0, packet, 4, rest.Length);
            PlcDiagnosticTrace.Record("RX", packet);
            return packet;
        }

        private byte[] ReadExact(int count)
        {
            byte[] buffer = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int read = _stream.Read(buffer, offset, count - offset);
                if (read <= 0)
                    throw new IOException("连接已关闭。");
                offset += read;
            }
            return buffer;
        }

        private async ValueTask<byte[]> ReadExactAsync(
            int count,
            CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int read = await _stream.ReadAsync(buffer, offset, count - offset, cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                    throw new IOException("Connection was closed.");
                offset += read;
            }
            return buffer;
        }

        private ushort NextSequence()
        {
            _sequence++;
            if (_sequence == 0)
                _sequence = 1;
            return _sequence;
        }

        private static ushort ReadUInt16(byte[] data, int offset)
        {
            if (data.Length < offset + 2)
                throw new InvalidOperationException("数据长度不足。");
            return (ushort)((data[offset] << 8) | data[offset + 1]);
        }

        private static void WriteUInt16(Stream stream, ushort value)
        {
            stream.WriteByte((byte)(value >> 8));
            stream.WriteByte((byte)(value & 0xFF));
        }

        private static byte[] Slice(byte[] data, int offset, int length)
        {
            byte[] result = new byte[length];
            Buffer.BlockCopy(data, offset, result, 0, length);
            return result;
        }

        private static string GetTypeName(PlcDataType dataType)
        {
            switch (dataType)
            {
                case PlcDataType.Bool:
                case PlcDataType.BoolArray:
                    return "BOOL";
                case PlcDataType.Byte:
                case PlcDataType.UInt8:
                case PlcDataType.ByteArray:
                case PlcDataType.UInt8Array:
                    return "BYTE";
                case PlcDataType.Int16:
                case PlcDataType.Int16Array:
                    return "INT";
                case PlcDataType.UInt16:
                case PlcDataType.UInt16Array:
                    return "UINT";
                case PlcDataType.Int32:
                case PlcDataType.Int32Array:
                    return "DINT";
                case PlcDataType.UInt32:
                case PlcDataType.UInt32Array:
                    return "UDINT";
                case PlcDataType.Int64:
                case PlcDataType.Int64Array:
                    return "LINT";
                case PlcDataType.UInt64:
                case PlcDataType.UInt64Array:
                    return "ULINT";
                case PlcDataType.String:
                    return "STRING";
                case PlcDataType.Float:
                case PlcDataType.FloatArray:
                    return "REAL";
                case PlcDataType.Double:
                case PlcDataType.DoubleArray:
                    return "LREAL";
                default:
                    return dataType.ToString();
            }
        }
    }
}
