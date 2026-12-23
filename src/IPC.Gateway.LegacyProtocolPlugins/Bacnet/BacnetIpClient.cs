using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IPC.Plc.Communication.Core;
using System.IO.BACnet;

namespace IPC.Plc.Communication.Bacnet
{
    public sealed class BacnetIpClient : IPlcClient, IPlcBatchReadClient, IAsyncPlcSubscriptionClient
    {
        private readonly PlcConnectionOptions _options;
        private readonly BacnetDriverOptions _driverOptions;
        private SharedBacnetIpChannelLease _channelLease;
        private BacnetClient _client;
        private BacnetAddress _address;

        public BacnetIpClient(PlcConnectionOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _driverOptions = BacnetDriverOptions.Parse(_options.DriverOptionsJson);
        }

        public bool IsConnected
        {
            get { return _channelLease != null && _channelLease.IsOpen; }
        }

        public PlcProtocol Protocol
        {
            get { return PlcProtocol.BacnetIp; }
        }

        public void Connect()
        {
            if (_client != null)
                return;

            string host = (_options.Host ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(host))
                throw new InvalidOperationException("BACnet/IP host cannot be empty.");

            int remotePort = _options.Port > 0 ? _options.Port : 47808;
            string endpoint = host.IndexOf(':') >= 0 ? host : host + ":" + remotePort.ToString(CultureInfo.InvariantCulture);
            try
            {
                _channelLease = SharedBacnetIpChannelRegistry.Acquire(
                    _options,
                    _driverOptions.LocalPort,
                    _driverOptions.UseExclusivePort,
                    _driverOptions.DontFragment,
                    _driverOptions.MaxPayload,
                    SelectLocalAddress(_driverOptions.LocalEndpointIp, host, remotePort),
                    _driverOptions.Retries,
                    _driverOptions.BbmdAddress,
                    _driverOptions.BbmdPort,
                    _driverOptions.BbmdTtlSeconds);
                _client = _channelLease.Client;
                BacnetAddress configuredAddress = new BacnetAddress(BacnetAddressTypes.IP, endpoint, 0);
                _address = ResolveRemoteAddress(configuredAddress);
            }
            catch
            {
                _channelLease?.Dispose();
                _channelLease = null;
                _client = null;
                throw;
            }
        }

        // BACnet 4 requires an explicit local address on hosts with multiple NICs.
        // Ask the OS for the route to this peer without sending a datagram.
        private static string SelectLocalAddress(string configured, string host, int port)
        {
            if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
            string ip = host.Split(':')[0];
            if (!System.Net.IPAddress.TryParse(ip, out var target) ||
                target.AddressFamily != AddressFamily.InterNetwork ||
                target.Equals(System.Net.IPAddress.Any) || target.Equals(System.Net.IPAddress.Broadcast))
                return string.Empty;
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Connect(target, port);
                return (socket.LocalEndPoint as System.Net.IPEndPoint)?.Address.ToString() ?? string.Empty;
            }
            catch (SocketException)
            {
                // Leave selection to the transport if no route is available yet.
                return string.Empty;
            }
        }

        public void Disconnect()
        {
            SharedBacnetIpChannelLease channelLease = _channelLease;
            _channelLease = null;
            _client = null;
            _address = null;
            if (channelLease != null)
                channelLease.Dispose();
        }

        private BacnetAddress ResolveRemoteAddress(BacnetAddress configuredAddress)
        {
            if (_driverOptions.DeviceInstance < 0)
                return configuredAddress;

            BacnetAddress discovered = null;
            using ManualResetEventSlim received = new ManualResetEventSlim(false);
            BacnetClient.IamHandler handler = (sender, address, deviceId, maxApdu, segmentation, vendorId) =>
            {
                if (deviceId != (uint)_driverOptions.DeviceInstance)
                    return;
                discovered = address;
                try { received.Set(); }
                catch (ObjectDisposedException) { /* Late reply after discovery timed out. */ }
            };

            _client.OnIam += handler;
            try
            {
                lock (_channelLease.SyncRoot)
                {
                    int instance = _driverOptions.DeviceInstance;
                    if (string.IsNullOrWhiteSpace(_driverOptions.BbmdAddress))
                        _client.WhoIs(instance, instance, configuredAddress, null);
                    else
                        _client.RemoteWhoIs(_driverOptions.BbmdAddress.Trim(), _driverOptions.BbmdPort, instance, instance, null);
                }
                int timeout = _options.TimeoutMilliseconds > 0 ? _options.TimeoutMilliseconds : 3000;
                if (!received.Wait(timeout) || discovered == null)
                    throw new TimeoutException($"BACnet device instance {_driverOptions.DeviceInstance} did not answer Who-Is.");
                return discovered;
            }
            finally
            {
                _client.OnIam -= handler;
            }
        }

        // A socket can be shared by devices with different request policies.
        // Apply the current device's settings only inside the channel lock.
        private void SetRequestPolicy(bool write = false)
        {
            _client.Timeout = _options.TimeoutMilliseconds > 0 ? _options.TimeoutMilliseconds : 3000;
            _client.Retries = write ? 1 : Math.Max(1, _driverOptions.Retries);
        }

        public PlcReadResult Read(string address, PlcDataType dataType, int elementCount, int elementOffset)
        {
            EnsureConnected();
            BacnetTagAddress tagAddress = BacnetTagAddress.Parse(address);
            IList<BacnetValue> values;
            uint arrayIndex = tagAddress.HasArrayIndex ? tagAddress.ArrayIndex : uint.MaxValue;
            bool success;
            lock (_channelLease.SyncRoot)
            {
                SetRequestPolicy();
                success = _client.ReadPropertyRequest(_address, tagAddress.ObjectId, tagAddress.PropertyId, out values, 0, arrayIndex);
            }
            if (!success)
                throw new TimeoutException("BACnet read property request timed out.");

            object value = ConvertReadValues(values, dataType, elementCount, elementOffset);
            return new PlcReadResult(0, dataType.ToString(), value);
        }

        public IList<PlcBatchReadResult> ReadMany(IList<PlcBatchReadRequest> requests)
        {
            List<PlcBatchReadResult> output = new List<PlcBatchReadResult>();
            if (requests == null || requests.Count == 0)
                return output;

            if (!IsConnected)
                Connect();

            PlcBatchReadResult[] results = new PlcBatchReadResult[requests.Count];
            List<BacnetBatchItem> items = BuildBatchItems(requests, results);
            List<List<BacnetBatchItem>> chunks = BuildBatchChunks(
                items,
                _driverOptions.MaxBatchObjects,
                _driverOptions.MaxPayload);

            var recovery = PlcBatchReadRecovery.Start(this, "BACnet-RPM");
            try
            {
                foreach (var chunk in chunks)
                    recovery.ReadRange(chunk, 0, chunk.Count, item => item.Request, item => item.Index,
                        (start, end) => ExecuteBatchChunk(chunk.GetRange(start, end - start), results), results, "RPM");
            }
            catch (Exception ex) when (PlcFailureClassifier.IsConnectionFailure(ex))
            {
                PlcBatchReadResult.DeferPending(requests, results, ex.Message);
            }

            for (int i = 0; i < requests.Count; i++)
            {
                PlcBatchReadRequest request = EnsureRequest(requests[i]);
                output.Add(results[i] ?? PlcBatchReadResult.FromFailure(request, "BACnet batch read did not produce a result.", PlcReadFailureScope.Batch));
            }

            return output;
        }

        public void Write(string address, PlcDataType dataType, string valueText, int elementOffset)
        {
            EnsureConnected();
            BacnetTagAddress tagAddress = BacnetTagAddress.Parse(address);
            if (elementOffset != 0 || PlcDataTypeHelper.IsArray(dataType))
                throw new PlcTagException("BACnet 数组写入需在地址中显式指定单个属性索引，并使用标量类型。");
            BacnetValue value = CreateWriteValue(tagAddress, dataType, valueText);
            bool success;
            lock (_channelLease.SyncRoot)
            {
                SetRequestPolicy(write: true);
                if (tagAddress.HasArrayIndex)
                {
                    // This library exposes indexed writes through WritePropertyMultiple.
                    var property = new BacnetPropertyValue
                    {
                        property = new BacnetPropertyReference((uint)tagAddress.PropertyId, tagAddress.ArrayIndex),
                        value = new[] { value },
                        priority = (byte)_driverOptions.WritePriority
                    };
                    success = _client.WritePropertyMultipleRequest(_address, tagAddress.ObjectId, new[] { property });
                }
                else
                {
                    success = _client.WritePropertyRequest(_address, tagAddress.ObjectId, tagAddress.PropertyId,
                        new[] { value }, 0, (byte)_driverOptions.WritePriority);
                }
            }
            if (!success)
                throw new PlcProtocolException(PlcReadFailureScope.Transport, "BACnet write property request timed out.", "WRITE_NO_REPLY");
        }

        public void Dispose()
        {
            Disconnect();
        }

        public ValueTask<IPlcSubscription> SubscribeAsync(
            IList<PlcSubscriptionRequest> requests,
            PlcSubscriptionOptions options,
            Func<PlcSubscriptionUpdate, ValueTask> onUpdate,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureConnected();
            return new ValueTask<IPlcSubscription>(new BacnetCovSubscription(this, requests, onUpdate));
        }

        private List<BacnetBatchItem> BuildBatchItems(IList<PlcBatchReadRequest> requests, PlcBatchReadResult[] results)
        {
            List<BacnetBatchItem> items = new List<BacnetBatchItem>();
            for (int i = 0; i < requests.Count; i++)
            {
                PlcBatchReadRequest request = EnsureRequest(requests[i]);
                try
                {
                    if (request.ElementCount <= 0)
                        throw new ArgumentOutOfRangeException("ElementCount");
                    if (request.ElementOffset < 0)
                        throw new ArgumentOutOfRangeException("ElementOffset");

                    BacnetTagAddress tagAddress = BacnetTagAddress.Parse(request.Address);
                    items.Add(new BacnetBatchItem(i, request, tagAddress));
                }
                catch (Exception ex)
                {
                    results[i] = PlcBatchReadResult.FromFailure(request, ex.Message, PlcReadFailureScope.Tag);
                }
            }

            return items;
        }

        private static List<List<BacnetBatchItem>> BuildBatchChunks(
            List<BacnetBatchItem> items,
            int maxObjects,
            int maxPayload)
        {
            List<List<BacnetBatchItem>> chunks = new List<List<BacnetBatchItem>>();
            if (items == null || items.Count == 0)
                return chunks;

            int limit = Math.Max(1, maxObjects);
            List<BacnetBatchItem> current = new List<BacnetBatchItem>();
            HashSet<string> objectKeys = new HashSet<string>(StringComparer.Ordinal);
            int estimatedBytes = 24;

            for (int i = 0; i < items.Count; i++)
            {
                BacnetBatchItem item = items[i];
                bool newObject = !objectKeys.Contains(item.ObjectKey);
                int itemBytes = newObject ? 18 : 10;
                if (current.Count > 0 &&
                    ((newObject && objectKeys.Count >= limit) ||
                     estimatedBytes + itemBytes > Math.Max(128, maxPayload - 64)))
                {
                    chunks.Add(current);
                    current = new List<BacnetBatchItem>();
                    objectKeys.Clear();
                    estimatedBytes = 24;
                }

                current.Add(item);
                objectKeys.Add(item.ObjectKey);
                estimatedBytes += itemBytes;
            }

            if (current.Count > 0)
                chunks.Add(current);

            return chunks;
        }

        private void ExecuteBatchChunk(List<BacnetBatchItem> items, PlcBatchReadResult[] results)
        {
            if (items.Count == 1)
            {
                var item = items[0];
                var request = item.Request;
                try
                {
                    results[item.Index] = PlcBatchReadResult.FromSuccess(request,
                        Read(request.Address, request.DataType, request.ElementCount, request.ElementOffset));
                }
                catch (Exception ex) when (!PlcFailureClassifier.IsConnectionFailure(ex))
                {
                    throw new PlcProtocolException(PlcReadFailureScope.Tag, ex.Message, null, ex);
                }
                return;
            }

            var specifications = BuildReadAccessSpecifications(items);
            IList<BacnetReadAccessResult> response;
            lock (_channelLease.SyncRoot)
            {
                SetRequestPolicy();
                if (!_client.ReadPropertyMultipleRequest(_address, specifications, out response))
                    throw new TimeoutException("BACnet read property multiple request timed out.");
            }
            ApplyBatchResponse(items, response, results);
        }

        private static IList<BacnetReadAccessSpecification> BuildReadAccessSpecifications(List<BacnetBatchItem> items)
        {
            Dictionary<string, List<BacnetBatchItem>> grouped = new Dictionary<string, List<BacnetBatchItem>>(StringComparer.Ordinal);
            for (int i = 0; i < items.Count; i++)
            {
                BacnetBatchItem item = items[i];
                List<BacnetBatchItem> group;
                if (!grouped.TryGetValue(item.ObjectKey, out group))
                {
                    group = new List<BacnetBatchItem>();
                    grouped[item.ObjectKey] = group;
                }
                group.Add(item);
            }

            List<BacnetReadAccessSpecification> specifications = new List<BacnetReadAccessSpecification>();
            foreach (List<BacnetBatchItem> group in grouped.Values)
            {
                BacnetBatchItem first = group[0];
                List<BacnetPropertyReference> properties = new List<BacnetPropertyReference>();
                HashSet<string> propertyKeys = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < group.Count; i++)
                {
                    BacnetBatchItem item = group[i];
                    string key = item.PropertyKey;
                    if (!propertyKeys.Add(key))
                        continue;

                    properties.Add(new BacnetPropertyReference(
                        (uint)item.Address.PropertyId,
                        item.Address.HasArrayIndex ? item.Address.ArrayIndex : uint.MaxValue));
                }

                specifications.Add(new BacnetReadAccessSpecification(first.Address.ObjectId, properties));
            }

            return specifications;
        }

        private static void ApplyBatchResponse(
            List<BacnetBatchItem> items,
            IList<BacnetReadAccessResult> response,
            PlcBatchReadResult[] results)
        {
            Dictionary<string, BacnetReadAccessResult> responseByObject = new Dictionary<string, BacnetReadAccessResult>(StringComparer.Ordinal);
            if (response != null)
            {
                for (int i = 0; i < response.Count; i++)
                {
                    BacnetReadAccessResult item = response[i];
                    responseByObject[GetObjectKey(item.objectIdentifier)] = item;
                }
            }

            for (int i = 0; i < items.Count; i++)
            {
                BacnetBatchItem item = items[i];
                try
                {
                    BacnetReadAccessResult objectResult;
                    if (!responseByObject.TryGetValue(item.ObjectKey, out objectResult) || objectResult.values == null)
                        throw new InvalidOperationException("BACnet batch response did not include object " + item.ObjectKey + ".");

                    BacnetPropertyValue propertyValue;
                    if (!TryFindPropertyValue(objectResult.values, item.Address, out propertyValue))
                        throw new InvalidOperationException("BACnet batch response did not include property " + item.Address.PropertyId + ".");

                    object value = ConvertReadValues(propertyValue.value, item.Request.DataType, item.Request.ElementCount, item.Request.ElementOffset);
                    PlcReadResult result = new PlcReadResult(0, item.Request.DataType.ToString(), value);
                    results[item.Index] = PlcBatchReadResult.FromSuccess(item.Request, result);
                }
                catch (Exception ex)
                {
                    results[item.Index] = PlcBatchReadResult.FromFailure(item.Request, ex.Message, PlcReadFailureScope.Tag);
                }
            }
        }

        private static bool TryFindPropertyValue(IList<BacnetPropertyValue> values, BacnetTagAddress address, out BacnetPropertyValue propertyValue)
        {
            propertyValue = default(BacnetPropertyValue);
            if (values == null)
                return false;

            // A response for one array index cannot stand in for the whole property.
            uint index = address.HasArrayIndex ? address.ArrayIndex : uint.MaxValue;
            foreach (var value in values)
            {
                if (value.property.propertyIdentifier == (uint)address.PropertyId &&
                    value.property.propertyArrayIndex == index)
                {
                    propertyValue = value;
                    return true;
                }
            }
            return false;
        }

        private void EnsureConnected()
        {
            if (_client == null)
                throw new InvalidOperationException("BACnet/IP client is not connected.");
        }

        private static object ConvertReadValues(IList<BacnetValue> values, PlcDataType dataType, int elementCount, int elementOffset)
        {
            if (values == null || values.Count == 0)
                throw new PlcTagException("BACnet 属性未返回有效值。");
            if (elementCount < 1 || elementOffset < 0)
                throw new PlcTagException("BACnet 读取长度或偏移无效。");

            if (!PlcDataTypeHelper.IsArray(dataType))
            {
                // A String length is not the number of property values.
                if (elementOffset != 0 || values.Count != 1 || (elementCount != 1 && dataType != PlcDataType.String))
                    throw new PlcTagException("BACnet 标量标签需要单个属性值，元素偏移必须为零。");
                return ConvertScalar(RequireValue(values[0]), dataType);
            }

            if (values.Count == 1 && RequireValue(values[0]) is byte[] bytes &&
                (dataType == PlcDataType.ByteArray || dataType == PlcDataType.UInt8Array))
            {
                CheckArrayRange(bytes.Length, elementOffset, elementCount);
                byte[] slice = new byte[elementCount];
                Array.Copy(bytes, elementOffset, slice, 0, elementCount);
                return slice;
            }

            CheckArrayRange(values.Count, elementOffset, elementCount);
            object[] rawValues = new object[elementCount];
            for (int i = 0; i < elementCount; i++)
                rawValues[i] = RequireValue(values[elementOffset + i]);
            return ConvertArray(rawValues, dataType);
        }

        private static void CheckArrayRange(int available, int offset, int count)
        {
            if (offset > available - count)
                throw new PlcTagException("BACnet 数组响应长度不足，无法读取指定范围。");
        }

        private static object RequireValue(BacnetValue value)
        {
            if (value.Value == null || value.Tag == BacnetApplicationTags.BACNET_APPLICATION_TAG_ERROR ||
                value.Tag == BacnetApplicationTags.BACNET_APPLICATION_TAG_EMPTYLIST)
                throw new PlcTagException("BACnet 属性为空或返回错误。");
            return value.Value;
        }

        private static object ConvertArray(object[] values, PlcDataType dataType)
        {
            switch (dataType)
            {
                case PlcDataType.BoolArray:
                case PlcDataType.CoilArray:
                case PlcDataType.DiscreteInputArray:
                    return values.Select(ToBoolean).ToArray();
                case PlcDataType.ByteArray:
                case PlcDataType.UInt8Array:
                    return values.Select(item => Convert.ToByte(item, CultureInfo.InvariantCulture)).ToArray();
                case PlcDataType.Int8Array:
                    return values.Select(item => Convert.ToSByte(item, CultureInfo.InvariantCulture)).ToArray();
                case PlcDataType.Int16Array:
                    return values.Select(item => Convert.ToInt16(item, CultureInfo.InvariantCulture)).ToArray();
                case PlcDataType.UInt16Array:
                    return values.Select(item => Convert.ToUInt16(item, CultureInfo.InvariantCulture)).ToArray();
                case PlcDataType.Int32Array:
                    return values.Select(item => Convert.ToInt32(item, CultureInfo.InvariantCulture)).ToArray();
                case PlcDataType.UInt32Array:
                    return values.Select(item => Convert.ToUInt32(item, CultureInfo.InvariantCulture)).ToArray();
                case PlcDataType.Int64Array:
                    return values.Select(item => Convert.ToInt64(item, CultureInfo.InvariantCulture)).ToArray();
                case PlcDataType.UInt64Array:
                    return values.Select(item => Convert.ToUInt64(item, CultureInfo.InvariantCulture)).ToArray();
                case PlcDataType.FloatArray:
                    return values.Select(item => Convert.ToSingle(item, CultureInfo.InvariantCulture)).ToArray();
                case PlcDataType.DoubleArray:
                    return values.Select(item => Convert.ToDouble(item, CultureInfo.InvariantCulture)).ToArray();
                default:
                    throw new PlcTagException("BACnet 不支持该数组类型。");
            }
        }

        private static object ConvertScalar(object value, PlcDataType dataType)
        {
            switch (dataType)
            {
                case PlcDataType.Bool:
                case PlcDataType.Coil:
                case PlcDataType.DiscreteInput:
                    return ToBoolean(value);
                case PlcDataType.Byte:
                case PlcDataType.UInt8:
                    return Convert.ToByte(value, CultureInfo.InvariantCulture);
                case PlcDataType.Int8:
                    return Convert.ToSByte(value, CultureInfo.InvariantCulture);
                case PlcDataType.Int16:
                    return Convert.ToInt16(value, CultureInfo.InvariantCulture);
                case PlcDataType.UInt16:
                    return Convert.ToUInt16(value, CultureInfo.InvariantCulture);
                case PlcDataType.Int32:
                    return Convert.ToInt32(value, CultureInfo.InvariantCulture);
                case PlcDataType.UInt32:
                    return Convert.ToUInt32(value, CultureInfo.InvariantCulture);
                case PlcDataType.Int64:
                    return Convert.ToInt64(value, CultureInfo.InvariantCulture);
                case PlcDataType.UInt64:
                    return Convert.ToUInt64(value, CultureInfo.InvariantCulture);
                case PlcDataType.Float:
                    return Convert.ToSingle(value, CultureInfo.InvariantCulture);
                case PlcDataType.Double:
                    return Convert.ToDouble(value, CultureInfo.InvariantCulture);
                case PlcDataType.String:
                    return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                default:
                    return value;
            }
        }

        private static BacnetValue CreateWriteValue(BacnetTagAddress address, PlcDataType dataType, string valueText)
        {
            string text = valueText ?? string.Empty;
            if (IsBinaryPresentValue(address))
            {
                uint active = ToBoolean(text) ? 1u : 0u;
                return new BacnetValue(BacnetApplicationTags.BACNET_APPLICATION_TAG_ENUMERATED, active);
            }

            switch (dataType)
            {
                case PlcDataType.Bool:
                case PlcDataType.Coil:
                case PlcDataType.DiscreteInput:
                    return new BacnetValue(BacnetApplicationTags.BACNET_APPLICATION_TAG_BOOLEAN, ToBoolean(text));
                case PlcDataType.Int8:
                    return new BacnetValue(BacnetApplicationTags.BACNET_APPLICATION_TAG_SIGNED_INT, (int)sbyte.Parse(text, CultureInfo.InvariantCulture));
                case PlcDataType.Byte:
                case PlcDataType.UInt8:
                    return new BacnetValue(BacnetApplicationTags.BACNET_APPLICATION_TAG_UNSIGNED_INT, (uint)byte.Parse(text, CultureInfo.InvariantCulture));
                case PlcDataType.Int16:
                case PlcDataType.Int32:
                    return new BacnetValue(BacnetApplicationTags.BACNET_APPLICATION_TAG_SIGNED_INT, int.Parse(text, CultureInfo.InvariantCulture));
                case PlcDataType.Int64:
                    return new BacnetValue(BacnetApplicationTags.BACNET_APPLICATION_TAG_SIGNED_INT, long.Parse(text, CultureInfo.InvariantCulture));
                case PlcDataType.UInt16:
                case PlcDataType.UInt32:
                    return new BacnetValue(BacnetApplicationTags.BACNET_APPLICATION_TAG_UNSIGNED_INT, uint.Parse(text, CultureInfo.InvariantCulture));
                case PlcDataType.UInt64:
                    return new BacnetValue(BacnetApplicationTags.BACNET_APPLICATION_TAG_UNSIGNED_INT, ulong.Parse(text, CultureInfo.InvariantCulture));
                case PlcDataType.Float:
                    return new BacnetValue(BacnetApplicationTags.BACNET_APPLICATION_TAG_REAL, float.Parse(text, CultureInfo.InvariantCulture));
                case PlcDataType.Double:
                    return new BacnetValue(BacnetApplicationTags.BACNET_APPLICATION_TAG_DOUBLE, double.Parse(text, CultureInfo.InvariantCulture));
                case PlcDataType.String:
                    return new BacnetValue(BacnetApplicationTags.BACNET_APPLICATION_TAG_CHARACTER_STRING, text);
                default:
                    return new BacnetValue(text);
            }
        }

        private static bool IsBinaryPresentValue(BacnetTagAddress address)
        {
            return address.PropertyId == BacnetPropertyIds.PROP_PRESENT_VALUE &&
                (address.ObjectId.Type == BacnetObjectTypes.OBJECT_BINARY_INPUT ||
                 address.ObjectId.Type == BacnetObjectTypes.OBJECT_BINARY_OUTPUT ||
                 address.ObjectId.Type == BacnetObjectTypes.OBJECT_BINARY_VALUE);
        }

        private static bool ToBoolean(object value)
        {
            if (value == null)
                return false;

            if (value is bool boolValue)
                return boolValue;

            string text = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (string.Equals(text, "active", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(text, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(text, "yes", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(text, "on", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(text, "inactive", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(text, "false", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(text, "no", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(text, "off", StringComparison.OrdinalIgnoreCase))
                return false;

            double numeric;
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out numeric) &&
                !double.IsNaN(numeric) && !double.IsInfinity(numeric))
                return numeric != 0;
            throw new PlcTagException("BACnet 布尔值无效。");
        }

        private static bool IsCommunicationException(Exception exception)
        {
            Exception current = exception;
            while (current != null)
            {
                if (current is TimeoutException ||
                    current is IOException ||
                    current is SocketException ||
                    current is ObjectDisposedException ||
                    current is OperationCanceledException)
                    return true;

                string text = (current.Message ?? string.Empty).ToLowerInvariant();
                if (text.IndexOf("timeout", StringComparison.Ordinal) >= 0 ||
                    text.IndexOf("timed out", StringComparison.Ordinal) >= 0 ||
                    text.IndexOf("socket", StringComparison.Ordinal) >= 0 ||
                    text.IndexOf("closed", StringComparison.Ordinal) >= 0 ||
                    text.IndexOf("not connected", StringComparison.Ordinal) >= 0 ||
                    text.IndexOf("unreachable", StringComparison.Ordinal) >= 0)
                    return true;

                current = current.InnerException;
            }

            return false;
        }

        private static PlcBatchReadRequest EnsureRequest(PlcBatchReadRequest request)
        {
            return request ?? new PlcBatchReadRequest(string.Empty, PlcDataType.Int16, 1, 0);
        }

        private static string GetObjectKey(BacnetObjectId objectId)
        {
            return ((uint)objectId.Type).ToString(CultureInfo.InvariantCulture) + ":" +
                objectId.Instance.ToString(CultureInfo.InvariantCulture);
        }

        private sealed class BacnetBatchItem
        {
            public BacnetBatchItem(int index, PlcBatchReadRequest request, BacnetTagAddress address)
            {
                Index = index;
                Request = request;
                Address = address;
                ObjectKey = GetObjectKey(address.ObjectId);
                PropertyKey = ((uint)address.PropertyId).ToString(CultureInfo.InvariantCulture) + ":" +
                    (address.HasArrayIndex ? address.ArrayIndex.ToString(CultureInfo.InvariantCulture) : "*");
            }

            public int Index { get; private set; }
            public PlcBatchReadRequest Request { get; private set; }
            public BacnetTagAddress Address { get; private set; }
            public string ObjectKey { get; private set; }
            public string PropertyKey { get; private set; }
        }

        private sealed class BacnetTagAddress
        {
            public BacnetObjectId ObjectId { get; private set; }
            public BacnetPropertyIds PropertyId { get; private set; }
            public uint ArrayIndex { get; private set; }
            public bool HasArrayIndex { get; private set; }

            public static BacnetTagAddress Parse(string address)
            {
                if (string.IsNullOrWhiteSpace(address))
                    throw new FormatException("BACnet tag address cannot be empty.");

                string[] parts = address.Split(new[] { ':', '.', '/' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2)
                    throw new FormatException("BACnet tag address must be objectType:instance[:property[:arrayIndex]].");

                BacnetObjectTypes objectType = ParseObjectType(parts[0]);
                uint instance = uint.Parse(parts[1], CultureInfo.InvariantCulture);
                BacnetPropertyIds propertyId = parts.Length >= 3
                    ? ParsePropertyId(parts[2])
                    : BacnetPropertyIds.PROP_PRESENT_VALUE;

                BacnetTagAddress result = new BacnetTagAddress
                {
                    ObjectId = new BacnetObjectId(objectType, instance),
                    PropertyId = propertyId
                };

                if (parts.Length >= 4)
                {
                    result.ArrayIndex = uint.Parse(parts[3], CultureInfo.InvariantCulture);
                    result.HasArrayIndex = true;
                }

                return result;
            }

            private static BacnetObjectTypes ParseObjectType(string value)
            {
                string normalized = NormalizeToken(value);
                switch (normalized)
                {
                    case "ai":
                    case "analoginput":
                        return BacnetObjectTypes.OBJECT_ANALOG_INPUT;
                    case "ao":
                    case "analogoutput":
                        return BacnetObjectTypes.OBJECT_ANALOG_OUTPUT;
                    case "av":
                    case "analogvalue":
                        return BacnetObjectTypes.OBJECT_ANALOG_VALUE;
                    case "bi":
                    case "binaryinput":
                        return BacnetObjectTypes.OBJECT_BINARY_INPUT;
                    case "bo":
                    case "binaryoutput":
                        return BacnetObjectTypes.OBJECT_BINARY_OUTPUT;
                    case "bv":
                    case "binaryvalue":
                        return BacnetObjectTypes.OBJECT_BINARY_VALUE;
                    case "msi":
                    case "multistateinput":
                        return BacnetObjectTypes.OBJECT_MULTI_STATE_INPUT;
                    case "mso":
                    case "multistateoutput":
                        return BacnetObjectTypes.OBJECT_MULTI_STATE_OUTPUT;
                    case "msv":
                    case "multistatevalue":
                        return BacnetObjectTypes.OBJECT_MULTI_STATE_VALUE;
                    case "device":
                        return BacnetObjectTypes.OBJECT_DEVICE;
                }

                BacnetObjectTypes objectType;
                if (Enum.TryParse(value, true, out objectType) || Enum.TryParse("OBJECT_" + value, true, out objectType))
                    return objectType;

                uint numeric;
                if (uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out numeric))
                    return (BacnetObjectTypes)numeric;

                throw new FormatException("Unsupported BACnet object type: " + value);
            }

            private static BacnetPropertyIds ParsePropertyId(string value)
            {
                string normalized = NormalizeToken(value);
                switch (normalized)
                {
                    case "pv":
                    case "presentvalue":
                        return BacnetPropertyIds.PROP_PRESENT_VALUE;
                    case "objectname":
                    case "name":
                        return BacnetPropertyIds.PROP_OBJECT_NAME;
                    case "description":
                        return BacnetPropertyIds.PROP_DESCRIPTION;
                    case "statusflags":
                        return BacnetPropertyIds.PROP_STATUS_FLAGS;
                    case "reliability":
                        return BacnetPropertyIds.PROP_RELIABILITY;
                    case "outofservice":
                        return BacnetPropertyIds.PROP_OUT_OF_SERVICE;
                    case "units":
                        return BacnetPropertyIds.PROP_UNITS;
                    case "priorityarray":
                        return BacnetPropertyIds.PROP_PRIORITY_ARRAY;
                }

                BacnetPropertyIds propertyId;
                if (Enum.TryParse(value, true, out propertyId) || Enum.TryParse("PROP_" + value, true, out propertyId))
                    return propertyId;

                uint numeric;
                if (uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out numeric))
                    return (BacnetPropertyIds)numeric;

                throw new FormatException("Unsupported BACnet property: " + value);
            }

            private static string NormalizeToken(string value)
            {
                return new string((value ?? string.Empty)
                    .Where(char.IsLetterOrDigit)
                    .Select(char.ToLowerInvariant)
                    .ToArray());
            }
        }

        private sealed class BacnetCovSubscription : IPlcSubscription
        {
            private const uint LifetimeSeconds = 300;
            private static int _nextProcessIdentifier;

            private readonly BacnetIpClient _owner;
            private readonly Func<PlcSubscriptionUpdate, ValueTask> _onUpdate;
            private readonly object _syncRoot = new object();
            private readonly uint _processIdentifier;
            private readonly Timer _renewTimer;
            private Dictionary<string, PlcSubscriptionRequest> _requests =
                new Dictionary<string, PlcSubscriptionRequest>(StringComparer.OrdinalIgnoreCase);
            private Dictionary<string, BacnetObjectId> _objects =
                new Dictionary<string, BacnetObjectId>(StringComparer.Ordinal);
            private volatile bool _disposed;
            private volatile bool _renewFailed;
            private readonly BacnetClient _client;

            public BacnetCovSubscription(
                BacnetIpClient owner,
                IList<PlcSubscriptionRequest> requests,
                Func<PlcSubscriptionUpdate, ValueTask> onUpdate)
            {
                _owner = owner;
                _onUpdate = onUpdate ?? throw new ArgumentNullException(nameof(onUpdate));
                _processIdentifier = unchecked((uint)Interlocked.Increment(ref _nextProcessIdentifier));
                ReplaceRequests(requests);
                _client = owner._client ?? throw new InvalidOperationException("BACnet/IP is disconnected.");
                _client.OnCOVNotification += OnCovNotification;
                try
                {
                    SubscribeObjects(false);
                    _renewTimer = new Timer(_ => Renew(), null, TimeSpan.FromSeconds(240), TimeSpan.FromSeconds(240));
                }
                catch
                {
                    _disposed = true;
                    _client.OnCOVNotification -= OnCovNotification;
                    throw;
                }
            }

            public bool IsActive => !_disposed && !_renewFailed && _owner.IsConnected && ReferenceEquals(_client, _owner._client);

            public IReadOnlyCollection<string> MonitoredKeys
            {
                get
                {
                    lock (_syncRoot)
                        return _requests.Keys.ToArray();
                }
            }

            public ValueTask UpdateAsync(
                IList<PlcSubscriptionRequest> requests,
                PlcSubscriptionOptions options,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (_syncRoot)
                {
                    ThrowIfDisposed();
                    SubscribeObjects(true);
                    ReplaceRequests(requests);
                    SubscribeObjects(false);
                }
                return ValueTask.CompletedTask;
            }

            public void Dispose()
            {
                lock (_syncRoot)
                {
                    if (_disposed)
                        return;
                    _disposed = true;
                    _renewTimer?.Dispose();
                    _client.OnCOVNotification -= OnCovNotification;
                    try { SubscribeObjects(true); }
                    catch (Exception) { /* Offline peers expire subscriptions on their own. */ }
                    _requests.Clear();
                    _objects.Clear();
                }
            }

            private void ReplaceRequests(IList<PlcSubscriptionRequest> requests)
            {
                Dictionary<string, PlcSubscriptionRequest> next =
                    new Dictionary<string, PlcSubscriptionRequest>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, BacnetObjectId> objects =
                    new Dictionary<string, BacnetObjectId>(StringComparer.Ordinal);
                if (requests != null)
                {
                    for (int index = 0; index < requests.Count; index++)
                    {
                        PlcSubscriptionRequest request = requests[index];
                        if (request == null)
                            continue;
                        BacnetTagAddress address = BacnetTagAddress.Parse(request.Address);
                        next[request.Key] = request;
                        objects[GetObjectKey(address.ObjectId)] = address.ObjectId;
                    }
                }
                _requests = next;
                _objects = objects;
            }

            private void SubscribeObjects(bool cancellation)
            {
                if (!ReferenceEquals(_client, _owner._client) || _owner._address == null)
                    return;
                foreach (BacnetObjectId objectId in _objects.Values)
                {
                    bool success;
                    lock (_owner._channelLease.SyncRoot)
                    {
                        _owner.SetRequestPolicy();
                        success = _client.SubscribeCOVRequest(
                            _owner._address,
                            objectId,
                            _processIdentifier,
                            cancellation,
                            false,
                            cancellation ? 0u : LifetimeSeconds,
                            0);
                    }
                    if (!success && !cancellation)
                        PublishObjectFailure(objectId, "BACnet设备不支持该对象的COV订阅，已转入轮询恢复。");
                }
            }

            private void Renew()
            {
                lock (_syncRoot)
                {
                    if (!IsActive) return;
                    try { SubscribeObjects(false); }
                    catch (Exception)
                    {
                        // Timer callbacks must not terminate the process. The engine
                        // sees IsActive=false and switches back to polling.
                        _renewFailed = true;
                    }
                }
            }

            private void OnCovNotification(
                BacnetClient sender,
                BacnetAddress address,
                byte invokeId,
                uint subscriberProcessIdentifier,
                BacnetObjectId initiatingDeviceIdentifier,
                BacnetObjectId monitoredObjectIdentifier,
                uint timeRemaining,
                bool needConfirm,
                ICollection<BacnetPropertyValue> values,
                BacnetMaxSegments maxSegments)
            {
                if (!IsActive || subscriberProcessIdentifier != _processIdentifier)
                    return;
                if (!string.Equals(address?.ToString(), _owner._address?.ToString(), StringComparison.OrdinalIgnoreCase))
                    return;

                string objectKey = GetObjectKey(monitoredObjectIdentifier);
                List<BacnetPropertyValue> properties = values?.ToList() ?? new List<BacnetPropertyValue>();
                PlcSubscriptionRequest[] requests;
                lock (_syncRoot)
                {
                    requests = _requests.Values
                        .Where(request => GetObjectKey(BacnetTagAddress.Parse(request.Address).ObjectId) == objectKey)
                        .ToArray();
                }

                for (int index = 0; index < requests.Length; index++)
                {
                    PlcSubscriptionRequest request = requests[index];
                    try
                    {
                        BacnetTagAddress tagAddress = BacnetTagAddress.Parse(request.Address);
                        if (!TryFindPropertyValue(properties, tagAddress, out BacnetPropertyValue propertyValue))
                            continue;
                        object value = ConvertReadValues(propertyValue.value, request.DataType, request.ElementCount, request.ElementOffset);
                        Publish(PlcSubscriptionUpdate.FromSuccess(
                            request,
                            new PlcReadResult(0, request.DataType.ToString(), value)));
                    }
                    catch (Exception ex)
                    {
                        Publish(PlcSubscriptionUpdate.FromFailure(request, ex.Message, PlcReadFailureScope.Tag));
                    }
                }
            }

            private void PublishObjectFailure(BacnetObjectId objectId, string message)
            {
                string objectKey = GetObjectKey(objectId);
                foreach (PlcSubscriptionRequest request in _requests.Values)
                {
                    if (GetObjectKey(BacnetTagAddress.Parse(request.Address).ObjectId) == objectKey)
                        Publish(PlcSubscriptionUpdate.FromFailure(request, message, PlcReadFailureScope.Tag));
                }
            }

            private void Publish(PlcSubscriptionUpdate update)
            {
                try
                {
                    ValueTask task = _onUpdate(update);
                    if (!task.IsCompletedSuccessfully)
                        _ = task.AsTask().ContinueWith(completed => _ = completed.Exception,
                            CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted,
                            TaskScheduler.Default);
                }
                catch
                {
                }
            }

            private void ThrowIfDisposed()
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(BacnetCovSubscription));
            }
        }

        private sealed class BacnetDriverOptions
        {
            public int LocalPort { get; private set; } = 0;
            public bool UseExclusivePort { get; private set; } = false;
            public bool DontFragment { get; private set; } = false;
            public int MaxPayload { get; private set; } = 1472;
            public string LocalEndpointIp { get; private set; } = string.Empty;
            public int Retries { get; private set; } = 1;
            public int WritePriority { get; private set; } = 16;
            public int MaxBatchObjects { get; private set; } = 16;
            public int DeviceInstance { get; private set; } = -1;
            public string BbmdAddress { get; private set; } = string.Empty;
            public int BbmdPort { get; private set; } = 47808;
            public int BbmdTtlSeconds { get; private set; } = 600;

            public static BacnetDriverOptions Parse(string json)
            {
                BacnetDriverOptions options = new BacnetDriverOptions();
                if (string.IsNullOrWhiteSpace(json))
                    return options;

                try
                {
                    JsonDocument document = JsonDocument.Parse(json);
                    JsonElement root = document.RootElement;
                    options.LocalPort = ReadInt(root, "localPort", options.LocalPort, 0, 65535);
                    options.UseExclusivePort = ReadBool(root, "useExclusivePort", options.UseExclusivePort);
                    options.DontFragment = ReadBool(root, "dontFragment", options.DontFragment);
                    options.MaxPayload = ReadInt(root, "maxPayload", options.MaxPayload, 50, 1476);
                    options.LocalEndpointIp = ReadString(root, "localEndpointIp", options.LocalEndpointIp);
                    options.Retries = ReadInt(root, "retries", options.Retries, 0, 10);
                    options.WritePriority = ReadInt(root, "writePriority", options.WritePriority, 1, 16);
                    options.MaxBatchObjects = ReadInt(root, "maxBatchObjects", options.MaxBatchObjects, 1, 128);
                    options.DeviceInstance = ReadInt(root, "deviceInstance", options.DeviceInstance, -1, 4194303);
                    options.BbmdAddress = ReadString(root, "bbmdAddress", options.BbmdAddress);
                    options.BbmdPort = ReadInt(root, "bbmdPort", options.BbmdPort, 1, 65535);
                    options.BbmdTtlSeconds = ReadInt(root, "bbmdTtlSeconds", options.BbmdTtlSeconds, 30, 65535);
                }
                catch (JsonException)
                {
                }

                return options;
            }

            private static int ReadInt(JsonElement root, string name, int fallback, int min, int max)
            {
                JsonElement value;
                if (!root.TryGetProperty(name, out value))
                    return fallback;

                int number;
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number))
                    return Math.Min(max, Math.Max(min, number));
                if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
                    return Math.Min(max, Math.Max(min, number));

                return fallback;
            }

            private static bool ReadBool(JsonElement root, string name, bool fallback)
            {
                JsonElement value;
                if (!root.TryGetProperty(name, out value))
                    return fallback;

                if (value.ValueKind == JsonValueKind.True)
                    return true;
                if (value.ValueKind == JsonValueKind.False)
                    return false;
                if (value.ValueKind == JsonValueKind.String)
                {
                    bool result;
                    if (bool.TryParse(value.GetString(), out result))
                        return result;
                }

                return fallback;
            }

            private static string ReadString(JsonElement root, string name, string fallback)
            {
                JsonElement value;
                if (!root.TryGetProperty(name, out value) || value.ValueKind != JsonValueKind.String)
                    return fallback;
                return value.GetString() ?? fallback;
            }
        }
    }
}
