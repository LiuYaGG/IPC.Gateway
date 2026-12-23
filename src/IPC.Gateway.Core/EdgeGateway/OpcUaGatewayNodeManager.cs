/*----------------------------------------------------------------
* 项目名称 ：IPC.EdgeGateway
* 项目描述 ：
* 类 名 称 ：OpcUaGatewayNodeManager
* 类 描 述 ：
* 所在的域 ：
* 命名空间 ：IPC.EdgeGateway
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
using System.Collections.Generic;
using System.Globalization;
using IPC.Plc.Communication.Core;
using IPC.Runtime.Api;
using IPC.Runtime.Configuration;
using IPC.Runtime.Engine;
using IPC.Runtime.Values;
using Opc.Ua;
using Opc.Ua.Server;

namespace IPC.EdgeGateway
{
    internal sealed class OpcUaGatewayNodeManager : CustomNodeManager2
    {
        private readonly object _syncRoot;
        private readonly IRuntimeService _runtime;
        private readonly Func<ProjectConfig> _projectProvider;
        private readonly OpcUaServerOptions _options;
        private readonly OpcUaServerStatus _status;
        private readonly Dictionary<string, BaseDataVariableState> _tagNodes;
        private readonly Dictionary<string, FolderState> _folders = new();
        private readonly HashSet<string> _visitedTags = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _visitedFolders = new();
        private bool _addressSpaceCreated;

        public OpcUaGatewayNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            IRuntimeService runtime,
            Func<ProjectConfig> projectProvider,
            OpcUaServerOptions options,
            OpcUaServerStatus status)
            : base(server, configuration, new[] { OpcUaServerOptions.Normalize(options).NamespaceUri })
        {
            _syncRoot = new object();
            _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
            _projectProvider = projectProvider ?? throw new ArgumentNullException(nameof(projectProvider));
            _options = OpcUaServerOptions.Normalize(options);
            _status = status ?? throw new ArgumentNullException(nameof(status));
            _tagNodes = new Dictionary<string, BaseDataVariableState>(StringComparer.OrdinalIgnoreCase);
        }

        public override void CreateAddressSpace(IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            lock (Lock)
            lock (_syncRoot)
            {
                _visitedTags.Clear();
                _visitedFolders.Clear();

                ProjectConfig project = _projectProvider() ?? new ProjectConfig();
                var desired = new Dictionary<string, (string Path, NodeId DataType, int Rank)>();
                foreach (var channel in project.Channels)
                foreach (var device in project.Devices.Where(d => string.Equals(d.ChannelId, channel.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (var tag in device.Tags) desired[BuildTagKey(channel, device, null, tag)] =
                        (BuildTagPath(channel, device, null, tag), ResolveDataType(tag.DataType), IsArrayType(tag.DataType) ? ValueRanks.OneDimension : ValueRanks.Scalar);
                    foreach (var group in device.Groups)
                    foreach (var tag in group.Tags) desired[BuildTagKey(channel, device, group, tag)] =
                        (BuildTagPath(channel, device, group, tag), ResolveDataType(tag.DataType), IsArrayType(tag.DataType) ? ValueRanks.OneDimension : ValueRanks.Scalar);
                }
                // Remove renamed/deleted nodes first, including rename swaps, before creating any new NodeId.
                foreach (string key in _tagNodes.Keys.ToArray())
                {
                    var node = _tagNodes[key];
                    if (!desired.TryGetValue(key, out var item) || node.NodeId.Identifier.ToString() != item.Path ||
                        node.DataType != item.DataType || node.ValueRank != item.Rank)
                    {
                        node.StatusCode = StatusCodes.BadNodeIdUnknown;
                        node.ClearChangeMasks(SystemContext, false);
                        node.Parent?.RemoveChild(node);
                        DeleteNode(SystemContext, node.NodeId);
                        _tagNodes.Remove(key);
                    }
                }
                FolderState root = CreateFolder(
                    null,
                    "gateway:" + SafeId(project.ProjectId, "gateway"),
                    string.IsNullOrWhiteSpace(project.Name) ? "IPC Gateway" : project.Name.Trim());
                if (!_addressSpaceCreated) AddObjectsFolderReference(externalReferences, root);

                int channelCount = 0;
                int deviceCount = 0;
                int groupCount = 0;
                int tagCount = 0;

                foreach (ChannelConfig channel in project.Channels ?? new List<ChannelConfig>())
                {
                    if (channel == null)
                        continue;

                    channelCount++;
                    string channelId = SafeId(channel.Id, channel.Name);
                    FolderState channelFolder = CreateFolder(
                        root,
                        "channel:" + channelId,
                        DisplayName(channel.Name, "Channel"));

                    foreach (DeviceConfig device in project.Devices ?? new List<DeviceConfig>())
                    {
                        if (device == null || !string.Equals(device.ChannelId, channel.Id, StringComparison.OrdinalIgnoreCase))
                            continue;

                        deviceCount++;
                        AddDeviceNodes(channelFolder, channel, device, ref groupCount, ref tagCount);
                    }
                }

                foreach (string key in _folders.Keys.Where(k => !_visitedFolders.Contains(k)).OrderByDescending(k => k.Count(c => c == '/')).ToArray())
                {
                    FolderState obsolete = _folders[key];
                    obsolete.Parent?.RemoveChild(obsolete);
                    DeleteNode(SystemContext, obsolete.NodeId);
                    _folders.Remove(key);
                }
                AddPredefinedNode(SystemContext, root);
                root.ClearChangeMasks(SystemContext, true);
                _addressSpaceCreated = true;
                _status.ChannelNodeCount = channelCount;
                _status.DeviceNodeCount = deviceCount;
                _status.GroupNodeCount = groupCount;
                _status.TagNodeCount = tagCount;
                _status.LastReloadTime = DateTime.Now;
            }
        }

        public void SynchronizeAddressSpace() => CreateAddressSpace(new Dictionary<NodeId, IList<IReference>>());

        public void UpdateValue(TagValueSnapshot snapshot)
        {
            if (snapshot == null)
                return;

            string key = BuildSnapshotKey(snapshot);
            lock (_syncRoot)
            {
                BaseDataVariableState? variable;
                if (!_tagNodes.TryGetValue(key, out variable) || variable == null)
                    return;

                ApplySnapshot(variable, snapshot, notify: true);
                _status.ValueUpdateCount++;
                _status.LastValueUpdateTime = DateTime.Now;
                _status.LastError = string.Empty;
            }
        }

        private void AddObjectsFolderReference(IDictionary<NodeId, IList<IReference>> externalReferences, FolderState root)
        {
            if (!externalReferences.TryGetValue(ObjectIds.ObjectsFolder, out IList<IReference>? references))
            {
                references = new List<IReference>();
                externalReferences[ObjectIds.ObjectsFolder] = references;
            }

            root.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
            references.Add(new NodeStateReference(ReferenceTypeIds.Organizes, false, root.NodeId));
        }

        private FolderState CreateFolder(NodeState? parent, string nodeKey, string displayName)
        {
            _visitedFolders.Add(nodeKey);
            string browseName = SanitizeBrowseName(displayName);
            if (_folders.TryGetValue(nodeKey, out var existing))
            {
                existing.BrowseName = new QualifiedName(browseName, NamespaceIndex);
                existing.DisplayName = displayName;
                existing.Description = displayName;
                return existing;
            }
            FolderState folder = new FolderState(parent)
            {
                SymbolicName = browseName,
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                TypeDefinitionId = ObjectTypeIds.FolderType,
                NodeId = new NodeId(nodeKey, NamespaceIndex),
                BrowseName = new QualifiedName(browseName, NamespaceIndex),
                DisplayName = displayName,
                Description = displayName,
                WriteMask = AttributeWriteMask.None,
                UserWriteMask = AttributeWriteMask.None,
                EventNotifier = EventNotifiers.None
            };

            _folders[nodeKey] = folder;
            parent?.AddChild(folder);
            return folder;
        }

        private void AddDeviceNodes(
            FolderState channelFolder,
            ChannelConfig channel,
            DeviceConfig device,
            ref int groupCount,
            ref int tagCount)
        {
            string channelId = SafeId(channel.Id, channel.Name);
            string deviceId = SafeId(device.Id, device.Name);
            FolderState deviceFolder = CreateFolder(
                channelFolder,
                "device:" + channelId + "/" + deviceId,
                DisplayName(device.Name, "Device"));

            foreach (TagConfig tag in device.Tags ?? new List<TagConfig>())
            {
                if (tag == null)
                    continue;

                AddTagVariable(deviceFolder, channel, device, null, tag);
                tagCount++;
            }

            foreach (GroupConfig group in device.Groups ?? new List<GroupConfig>())
            {
                if (group == null)
                    continue;

                groupCount++;
                FolderState groupFolder = CreateFolder(
                    deviceFolder,
                    "group:" + channelId + "/" + deviceId + "/" + SafeId(group.Id, group.Name),
                    DisplayName(group.Name, "Group"));
                foreach (TagConfig tag in group.Tags ?? new List<TagConfig>())
                {
                    if (tag == null)
                        continue;

                    AddTagVariable(groupFolder, channel, device, group, tag);
                    tagCount++;
                }
            }
        }

        private void AddTagVariable(NodeState parent, ChannelConfig channel, DeviceConfig device, GroupConfig? group, TagConfig tag)
        {
            string displayName = BuildTagPath(channel, device, group, tag);
            string key = BuildTagKey(channel, device, group, tag);
            BaseDataVariableState variable = new BaseDataVariableState(parent)
            {
                SymbolicName = displayName,
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                NodeId = new NodeId(displayName, NamespaceIndex),
                BrowseName = new QualifiedName(displayName, NamespaceIndex),
                DisplayName = displayName,
                Description = BuildDescription(channel, device, group, tag),
                WriteMask = AttributeWriteMask.None,
                UserWriteMask = AttributeWriteMask.None,
                DataType = ResolveDataType(tag.DataType),
                ValueRank = IsArrayType(tag.DataType) ? ValueRanks.OneDimension : ValueRanks.Scalar,
                AccessLevel = ResolveAccessLevel(tag),
                UserAccessLevel = ResolveAccessLevel(tag),
                MinimumSamplingInterval = OpcUaServerOptions.ClampSamplingInterval(_options.MinimumSamplingIntervalMs),
                Historizing = false,
                StatusCode = StatusCodes.BadWaitingForInitialData,
                Timestamp = DateTime.UtcNow
            };

            _visitedTags.Add(key);
            bool created = !_tagNodes.TryGetValue(key, out var existing);
            if (!created && existing != null)
            {
                existing.Description = variable.Description;
                existing.AccessLevel = variable.AccessLevel;
                existing.UserAccessLevel = variable.UserAccessLevel;
                variable = existing;
            }
            variable.OnWriteValue = (
                ISystemContext context, NodeState node, NumericRange indexRange, QualifiedName dataEncoding,
                ref object value, ref StatusCode statusCode, ref DateTime timestamp) =>
                WriteTagValue(context, variable, channel, device, group, tag, indexRange,
                    ref value, ref statusCode, ref timestamp);

            if (_runtime.TryGetSnapshotById(
                    channel.Id,
                    device.Id,
                    group == null ? string.Empty : group.Id,
                    tag.Id,
                    out TagValueSnapshot? snapshot) && snapshot != null)
                ApplySnapshot(variable, snapshot, notify: false);

            if (created) parent.AddChild(variable);
            variable.ClearChangeMasks(SystemContext, false);
            _tagNodes[key] = variable;
        }

        private static byte ResolveAccessLevel(TagConfig tag)
        {
            byte access = 0;
            if (tag.AccessMode != TagAccessMode.WriteOnly)
                access |= AccessLevels.CurrentRead;
            if (!tag.IsVirtual && tag.AccessMode != TagAccessMode.ReadOnly)
                access |= AccessLevels.CurrentWrite;
            return access;
        }

        private ServiceResult WriteTagValue(
            ISystemContext context, BaseDataVariableState variable,
            ChannelConfig channel, DeviceConfig device, GroupConfig? group, TagConfig tag,
            NumericRange indexRange, ref object value, ref StatusCode statusCode, ref DateTime timestamp)
        {
            lock (_syncRoot)
                if (!_tagNodes.TryGetValue(BuildTagKey(channel, device, group, tag), out var live) || !ReferenceEquals(live, variable))
                    return StatusCodes.BadNodeIdUnknown;
            if ((ResolveAccessLevel(tag) & AccessLevels.CurrentWrite) == 0)
                return StatusCodes.BadNotWritable;
            if (!channel.Enabled || !device.Enabled || group?.Enabled == false || !tag.Enabled)
                return StatusCodes.BadOutOfService;
            // The runtime writes complete tag values. Never treat a partial UA array write as a full write.
            if (indexRange != NumericRange.Empty)
                return StatusCodes.BadWriteNotSupported;

            // OnWriteValue overrides the SDK's default datatype validation as well as its cache write.
            TypeInfo type = TypeInfo.IsInstanceOfDataType(value, variable.DataType, variable.ValueRank,
                context.NamespaceUris, context.TypeTable);
            if (value == null || type == null || type == TypeInfo.Unknown)
                return StatusCodes.BadTypeMismatch;

            try
            {
                // Do not hold _syncRoot here: the runtime dispatches value updates after writing/reading back.
                WriteTagResponse response = _runtime.WriteTag(new WriteTagRequest
                {
                    Origin = "OpcUa",
                    ChannelId = channel.Id,
                    ChannelName = channel.Name,
                    DeviceId = device.Id,
                    DeviceName = device.Name,
                    GroupId = group?.Id ?? string.Empty,
                    GroupName = group?.Name ?? string.Empty,
                    TagId = tag.Id,
                    TagName = tag.Name,
                    DataType = tag.DataType.ToString(),
                    Value = value,
                    ValueText = PlcValueFormatter.Format(value)
                });
                if (!response.Success)
                    return WriteFailure(response.ErrorMessage);

                if (response.OutcomeUnknown)
                {
                    // Preserve the last actual sample even for write-only nodes.
                    value = variable.Value;
                    statusCode = StatusCodes.Uncertain;
                    timestamp = variable.Timestamp;
                    _status.LastError = response.ErrorMessage;
                    return new ServiceResult(StatusCodes.GoodCompletesAsynchronously);
                }

                // Use the runtime's readback, including scaling and quality, rather than echoing the request.
                if (tag.AccessMode != TagAccessMode.WriteOnly)
                {
                    if (_runtime.TryGetSnapshotById(channel.Id, device.Id, group?.Id ?? string.Empty, tag.Id,
                            out TagValueSnapshot? snapshot) && snapshot != null)
                    {
                        value = ConvertValue(snapshot);
                        statusCode = ResolveStatusCode(snapshot.Quality);
                        timestamp = NormalizeTimestamp(snapshot.Timestamp);
                    }
                    else
                    {
                        value = variable.Value;
                        statusCode = StatusCodes.BadWaitingForInitialData;
                        timestamp = variable.Timestamp;
                    }
                }
                else
                {
                    statusCode = StatusCodes.Good;
                    timestamp = DateTime.UtcNow;
                }

                _status.LastError = response.ErrorMessage;
                return ServiceResult.Good;
            }
            catch (TimeoutException ex)
            {
                return WriteFailure(ex.Message, StatusCodes.BadTimeout);
            }
            catch (Exception ex) when (ex is FormatException || ex is OverflowException || ex is ArgumentException)
            {
                return WriteFailure(ex.Message, StatusCodes.BadOutOfRange);
            }
            catch (Exception ex)
            {
                return WriteFailure(ex.Message);
            }
        }

        private ServiceResult WriteFailure(string message, uint code = StatusCodes.Bad)
        {
            _status.LastError = message;
            if (message.Equals("Tag is read-only.", StringComparison.OrdinalIgnoreCase))
                code = StatusCodes.BadNotWritable;
            else if (message.Equals("Tag was not found.", StringComparison.OrdinalIgnoreCase))
                code = StatusCodes.BadNodeIdUnknown;
            else if (message.EndsWith(" is disabled.", StringComparison.OrdinalIgnoreCase))
                code = StatusCodes.BadOutOfService;
            else if (message.Equals("Device is not connected.", StringComparison.OrdinalIgnoreCase))
                code = StatusCodes.BadNotConnected;
            return ServiceResult.Create(code, "{0}", message);
        }

        private void ApplySnapshot(BaseDataVariableState variable, TagValueSnapshot snapshot, bool notify)
        {
            variable.Value = ConvertValue(snapshot);
            variable.StatusCode = ResolveStatusCode(snapshot.Quality);
            variable.Timestamp = NormalizeTimestamp(snapshot.Timestamp);
            if (notify)
                variable.ClearChangeMasks(SystemContext, true);
        }

        private static object ConvertValue(TagValueSnapshot snapshot)
        {
            if (snapshot.Value != null && !(snapshot.Value is string textValue && string.IsNullOrWhiteSpace(textValue)))
                return snapshot.Value;

            string text = string.IsNullOrWhiteSpace(snapshot.ValueText)
                ? Convert.ToString(snapshot.RawValue, CultureInfo.InvariantCulture) ?? string.Empty
                : snapshot.ValueText;

            string dataType = snapshot.DataType ?? string.Empty;
            if (dataType.EndsWith("Array", StringComparison.OrdinalIgnoreCase))
                return text;

            if (dataType.Equals("Bool", StringComparison.OrdinalIgnoreCase) ||
                dataType.Equals("Coil", StringComparison.OrdinalIgnoreCase) ||
                dataType.Equals("DiscreteInput", StringComparison.OrdinalIgnoreCase))
            {
                if (bool.TryParse(text, out bool boolValue))
                    return boolValue;
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double numericBool))
                    return Math.Abs(numericBool) > double.Epsilon;
            }

            if (dataType.Equals("Int8", StringComparison.OrdinalIgnoreCase) && sbyte.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out sbyte int8Value))
                return int8Value;
            if ((dataType.Equals("Byte", StringComparison.OrdinalIgnoreCase) || dataType.Equals("UInt8", StringComparison.OrdinalIgnoreCase)) && byte.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte uint8Value))
                return uint8Value;
            if (dataType.Equals("Int16", StringComparison.OrdinalIgnoreCase) && short.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out short int16Value))
                return int16Value;
            if (dataType.Equals("UInt16", StringComparison.OrdinalIgnoreCase) && ushort.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort uint16Value))
                return uint16Value;
            if (dataType.Equals("Int32", StringComparison.OrdinalIgnoreCase) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int int32Value))
                return int32Value;
            if (dataType.Equals("UInt32", StringComparison.OrdinalIgnoreCase) && uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint uint32Value))
                return uint32Value;
            if (dataType.Equals("Int64", StringComparison.OrdinalIgnoreCase) && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long int64Value))
                return int64Value;
            if (dataType.Equals("UInt64", StringComparison.OrdinalIgnoreCase) && ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong uint64Value))
                return uint64Value;
            if (dataType.Equals("Float", StringComparison.OrdinalIgnoreCase) && float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float floatValue))
                return floatValue;
            if (dataType.Equals("Double", StringComparison.OrdinalIgnoreCase) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double doubleValue))
                return doubleValue;

            return text;
        }

        private static NodeId ResolveDataType(PlcDataType dataType)
        {
            switch (dataType)
            {
                case PlcDataType.Bool:
                case PlcDataType.BoolArray:
                case PlcDataType.Coil:
                case PlcDataType.CoilArray:
                case PlcDataType.DiscreteInput:
                case PlcDataType.DiscreteInputArray:
                    return DataTypeIds.Boolean;
                case PlcDataType.Int8:
                case PlcDataType.Int8Array:
                    return DataTypeIds.SByte;
                case PlcDataType.Byte:
                case PlcDataType.UInt8:
                case PlcDataType.ByteArray:
                case PlcDataType.UInt8Array:
                    return DataTypeIds.Byte;
                case PlcDataType.Int16:
                case PlcDataType.Int16Array:
                    return DataTypeIds.Int16;
                case PlcDataType.UInt16:
                case PlcDataType.UInt16Array:
                    return DataTypeIds.UInt16;
                case PlcDataType.Int32:
                case PlcDataType.Int32Array:
                    return DataTypeIds.Int32;
                case PlcDataType.UInt32:
                case PlcDataType.UInt32Array:
                    return DataTypeIds.UInt32;
                case PlcDataType.Int64:
                case PlcDataType.Int64Array:
                    return DataTypeIds.Int64;
                case PlcDataType.UInt64:
                case PlcDataType.UInt64Array:
                    return DataTypeIds.UInt64;
                case PlcDataType.Float:
                case PlcDataType.FloatArray:
                    return DataTypeIds.Float;
                case PlcDataType.Double:
                case PlcDataType.DoubleArray:
                    return DataTypeIds.Double;
                default:
                    return DataTypeIds.String;
            }
        }

        private static bool IsArrayType(PlcDataType dataType)
        {
            return dataType == PlcDataType.BoolArray ||
                   dataType == PlcDataType.Int8Array ||
                   dataType == PlcDataType.ByteArray ||
                   dataType == PlcDataType.UInt8Array ||
                   dataType == PlcDataType.Int16Array ||
                   dataType == PlcDataType.UInt16Array ||
                   dataType == PlcDataType.Int32Array ||
                   dataType == PlcDataType.UInt32Array ||
                   dataType == PlcDataType.Int64Array ||
                   dataType == PlcDataType.UInt64Array ||
                   dataType == PlcDataType.FloatArray ||
                   dataType == PlcDataType.DoubleArray ||
                   dataType == PlcDataType.CoilArray ||
                   dataType == PlcDataType.DiscreteInputArray;
        }

        private static StatusCode ResolveStatusCode(TagQuality quality)
        {
            switch (quality)
            {
                case TagQuality.Good:
                    return StatusCodes.Good;
                case TagQuality.Uncertain:
                    return StatusCodes.Uncertain;
                case TagQuality.Unknown:
                    return StatusCodes.BadWaitingForInitialData;
                case TagQuality.Disabled:
                    return StatusCodes.BadOutOfService;
                case TagQuality.AccessDenied:
                    return StatusCodes.BadUserAccessDenied;
                case TagQuality.OutOfRange:
                    return StatusCodes.BadOutOfRange;
                default:
                    return StatusCodes.Bad;
            }
        }

        private static DateTime NormalizeTimestamp(DateTime timestamp)
        {
            if (timestamp == DateTime.MinValue)
                return DateTime.UtcNow;
            return timestamp.Kind == DateTimeKind.Utc ? timestamp : timestamp.ToUniversalTime();
        }

        private static string BuildDescription(ChannelConfig channel, DeviceConfig device, GroupConfig? group, TagConfig tag)
        {
            string groupName = group == null ? string.Empty : group.Name;
            string pointCode = string.IsNullOrWhiteSpace(tag.PointCode) ? tag.Address : tag.PointCode;
            return "Channel=" + channel.Name + "; Device=" + device.Name + "; Group=" + groupName +
                   "; Address=" + tag.Address + "; PointCode=" + pointCode + "; DataType=" + tag.DataType;
        }

        private static string BuildTagKey(ChannelConfig channel, DeviceConfig device, GroupConfig? group, TagConfig tag)
        {
            return BuildIdentityKey(channel.Id, device.Id, group == null ? string.Empty : group.Id, tag.Id);
        }

        private static string BuildTagPath(ChannelConfig channel, DeviceConfig device, GroupConfig? group, TagConfig tag)
        {
            return HistoryValuePath.Build(channel.Name, device.Name, group == null ? null : group.Name ?? string.Empty, tag.Name);
        }

        private static string BuildSnapshotKey(TagValueSnapshot snapshot)
        {
            return BuildIdentityKey(snapshot.ChannelId, snapshot.DeviceId, snapshot.GroupId, snapshot.TagId);
        }

        private static string BuildIdentityKey(string channelId, string deviceId, string groupId, string tagId)
        {
            return "id:" + (channelId ?? string.Empty).Trim() + "/" +
                   (deviceId ?? string.Empty).Trim() + "/" +
                   (groupId ?? string.Empty).Trim() + "/" +
                   (tagId ?? string.Empty).Trim();
        }

        private static string SafeId(string id, string fallback)
        {
            string value = string.IsNullOrWhiteSpace(id) ? fallback : id;
            return string.IsNullOrWhiteSpace(value) ? Guid.NewGuid().ToString("N") : SanitizeNodeId(value);
        }

        private static string DisplayName(string value, string fallback)
        {
            return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        }

        private static string SanitizeBrowseName(string value)
        {
            string text = string.IsNullOrWhiteSpace(value) ? "Node" : value.Trim();
            return text.Replace("/", "_").Replace("\\", "_").Replace(":", "_");
        }

        private static string SanitizeNodeId(string value)
        {
            return SanitizeBrowseName(value).Replace(" ", "_");
        }
    }
}
