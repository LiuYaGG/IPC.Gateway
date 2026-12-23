import { requestSensitiveApproval } from './utils/sensitiveOperation'
import { beginConfigurationSave, endConfigurationSave } from './utils/configurationSaveState'
import { sendMultipartFile, type FileUploadProgress } from './utils/multipartUpload'

export interface ApiResult<T> {
  success: boolean;
  errorMessage?: string;
  data: T;
}

export interface GatewayStatus {
  projectRevision?: string;
  isRunning: boolean;
  projectName: string;
  configurationStore: string;
  deviceCount: number;
  groupCount: number;
  tagCount: number;
  enabledDeviceCount: number;
  onlineDeviceCount: number;
  goodTagCount: number;
  badTagCount: number;
  noDataTagCount: number;
  startedTime: string;
  lastReloadTime: string;
  devices: DeviceRuntimeStatus[];
  tags: TagValueSnapshot[];
  recentErrors: RuntimeErrorDetail[];
  mqtt: MqttRuntimeStatus;
  opcUa: OpcUaServerRuntimeStatus;
  history: HistoryRuntimeStatus;
  flowRuleEngine: RuleEngineRuntimeStatus;
  scheduler: RuntimeSchedulerStatus;
  system: SystemResourceStatus;
}

export interface GatewayHealthResponse {
  success: boolean;
  status: string;
  service: string;
  version: string;
  timestamp: string;
  startedTime: string;
  uptimeSeconds: number;
  isRunning: boolean;
  projectId: string;
  projectName: string;
  errorMessage: string;
  runtime: GatewayHealthRuntimeSummary;
  components: GatewayHealthComponent[];
}

export interface GatewayHealthRuntimeSummary {
  deviceCount: number;
  onlineDeviceCount: number;
  tagCount: number;
  goodTagCount: number;
  badTagCount: number;
  noDataTagCount: number;
  recentErrorCount: number;
  mqttConnected: boolean;
  historyRunning: boolean;
  ruleEngineRunning: boolean;
}

export interface GatewayHealthComponent {
  name: string;
  status: string;
  message: string;
  data: Record<string, unknown>;
}

export interface StorageHealthConfig {
  degradedAvailableMegabytes: number;
  unhealthyAvailableMegabytes: number;
  degradedAvailablePercent: number;
  unhealthyAvailablePercent: number;
}

export interface GatewayAuditLogQuery {
  limit?: number;
  offset?: number;
  target?: string;
  outcome?: string;
  username?: string;
  from?: string;
  to?: string;
}

export interface GatewayAuditLogEntry {
  timestamp: string;
  level: string;
  action: string;
  target: string;
  outcome: string;
  userName: string;
  role: string;
  remoteIpAddress: string;
  method: string;
  path: string;
  traceId: string;
  errorMessage: string;
  rawDetail: string;
  source: string;
}

export interface GatewayAuditLogQueryResult {
  totalCount?: number | null;
  limit: number;
  offset: number;
  returned: number;
  hasMore: boolean;
  items: GatewayAuditLogEntry[];
}

export interface GatewaySecuritySummary {
  protocolDrivers: { requireSignature: boolean; publicKeyConfigured: boolean };
  passwordPolicy: GatewayPasswordPolicy;
  accountLockout: GatewayAccountLockout;
  tls: GatewayTlsSummary;
  api: GatewayApiSecuritySummary;
  apiTokens: GatewayApiTokenSummary;
  secretStorage: GatewaySecretStorageSummary;
  certificates: GatewayCertificateManagementSummary;
}

export interface GatewayPasswordPolicy {
  enabled: boolean;
  minLength: number;
  maxLength: number;
  requireUppercase: boolean;
  requireLowercase: boolean;
  requireDigit: boolean;
  requireSymbol: boolean;
  rejectUsernameInPassword: boolean;
}

export interface GatewayAccountLockout {
  enabled: boolean;
  maxFailedAttempts: number;
  lockoutMinutes: number;
  resetFailedCountOnSuccess: boolean;
}

export interface GatewayTlsSummary {
  requireHttps: boolean;
  enableHttpsRedirection: boolean;
  enableHsts: boolean;
  hstsMaxAgeDays: number;
  httpsPort: number;
  minimumProtocol: string;
  certificateConfigured: boolean;
}

export interface GatewayApiSecuritySummary {
  requireAuthenticationForHealth: boolean;
  auditUnauthorizedRequests: boolean;
  auditForbiddenRequests: boolean;
  auditConfigurationRequestHash: boolean;
  maxAuditedBodyBytes: number;
}

export interface GatewayApiTokenSummary {
  enabled: boolean;
  headerName: string;
  requireHttps: boolean;
  configuredTokenCount: number;
  enabledTokenCount: number;
}

export interface GatewaySecretStorageSummary {
  enabled: boolean;
  environmentVariableName: string;
  masterKeyConfigured: boolean;
}

export interface GatewayCertificateManagementSummary {
  includeTlsCertificate: boolean;
  includeOpcUaCertificateStore: boolean;
  expiringSoonDays: number;
}

export interface GatewayCertificateInventory {
  expiringSoonDays: number;
  totalCount: number;
  healthyCount: number;
  expiringSoonCount: number;
  expiredCount: number;
  certificates: GatewayCertificateInfo[];
}

export interface GatewayCertificateInfo {
  source: string;
  path: string;
  subject: string;
  issuer: string;
  thumbprint: string;
  serialNumber: string;
  notBefore: string;
  notAfter: string;
  daysRemaining: number;
  hasPrivateKey: boolean;
  state: string;
  errorMessage: string;
}

export interface GatewayPermissionInfo {
  key: string;
  name: string;
  group: string;
  page: string;
  action: string;
  description: string;
}

export interface GatewayRoleInfo {
  id: string;
  name: string;
  displayName: string;
  description: string;
  enabled: boolean;
  isSystem: boolean;
  permissions: string[];
  userCount: number;
  createdTime: string;
  updatedTime: string;
}

export interface GatewayRoleSaveRequest {
  name: string;
  displayName: string;
  description: string;
  enabled: boolean;
  permissions: string[];
}

export interface GatewayUserInfo {
  id: string;
  username: string;
  displayName: string;
  role: string;
  enabled: boolean;
  createdTime: string;
}

export interface GatewayCurrentUserResponse {
  success: boolean;
  user: GatewayUserInfo | null;
  permissions: string[];
}

export interface GatewayUserSaveRequest {
  username: string;
  displayName: string;
  role: string;
  enabled: boolean;
  password: string;
}

export interface GatewayUserPasswordResetRequest {
  newPassword: string;
}

export interface CircuitBreakerStatus {
  name: string;
  enabled: boolean;
  state: string;
  isOpen: boolean;
  isHalfOpen: boolean;
  consecutiveFailures: number;
  consecutiveSuccesses: number;
  totalFailures: number;
  totalSuccesses: number;
  totalTrips: number;
  totalRejected: number;
  openedTime: string;
  nextRetryTime: string;
  lastFailureTime: string;
  lastFailureMessage: string;
  degradedMode: string;
}

export interface DeviceRuntimeStatus {
  channelId: string;
  channelName: string;
  deviceId: string;
  deviceName: string;
  protocol: string;
  enabled: boolean;
  isConnected: boolean;
  isPolling: boolean;
  status: string;
  consecutiveFailures: number;
  totalReads: number;
  successfulReads: number;
  failedReads: number;
  successRate: number;
  lastPollTime: string;
  lastSuccessTime: string;
  lastFailureTime: string;
  nextReconnectTime: string;
  lastReconnectDelayMs: number;
  nextPollTime: string;
  currentTaskId: number;
  lastTaskStatus: string;
  lastTaskDurationMs: number;
  slowPollCount: number;
  timeoutCount: number;
  lastError: string;
  protocolCircuitBreaker: CircuitBreakerStatus;
  deviceState: string;
  transportConnected: boolean;
  isIsolated: boolean;
  recoveryState: string;
  isolatedSinceTime: string;
  nextRecoveryProbeTime: string;
  channelKey: string;
  channelStatus: string;
  channelConsecutiveFailures: number;
  channelLastSuccessTime: string;
  channelLastFailureTime: string;
  channelLastError: string;
}

export interface TagValueSnapshot {
  diagnosticPushQueueMs?: number;
  runtimeRevision?: number;
  channelId: string;
  channelName: string;
  deviceId: string;
  deviceProtocol: string;
  groupId: string;
  tagId: string;
  deviceName: string;
  groupName: string;
  tagName: string;
  rawValueText?: string;
  valueText: string;
  unit?: string;
  pointCode?: string;
  assetPath?: string;
  businessType?: string;
  source?: string;
  precision?: number;
  dataType: string;
  mqttPublishEnabled: boolean;
  cleaningApplied?: boolean;
  cleaningAction?: string;
  cleaningMessage?: string;
  quality: string;
  timestamp: string;
  errorMessage?: string;
  tagState: string;
  lastReadError?: string;
  isTagIsolated?: boolean;
  isStaticValidationError?: boolean;
  tagConsecutiveFailures?: number;
  nextTagRecoveryProbeTime?: string;
}

// Each row is a full sample. An omitted raw value is identical to the current
// processed value; an explicit empty string must stay empty.
export function decodeTagSnapshot(tag: TagValueSnapshot) {
  tag.rawValueText ??= tag.valueText;
  return tag;
}

export interface RuntimeErrorDetail {
  category: string;
  channelId: string;
  channelName: string;
  deviceId: string;
  deviceName: string;
  groupId: string;
  groupName: string;
  tagId: string;
  tagName: string;
  message: string;
  suggestion: string;
  source: string;
  timestamp: string;
}

export interface RuntimeEventEnvelope<T> {
  clusterId?: string;
  epoch?: string;
  sourceInstanceId?: string;
  sequence: number;
  type: string;
  timestamp: string;
  data: T;
}

export interface RuntimeTagsChangedEvent {
  tags: TagValueSnapshot[];
  pendingCount: number;
}

export interface RuntimeDevicesChangedEvent {
  devices: DeviceRuntimeStatus[];
  removedDeviceKeys: string[];
}

export interface RuntimeStatusPatchEvent {
  status: Partial<GatewayStatus>;
}

export interface SystemResourceStatus {
  cpuUsagePercent: number;
  memoryUsagePercent: number;
  totalMemoryBytes: number;
  availableMemoryBytes: number;
  usedMemoryBytes: number;
  processWorkingSetBytes: number;
  threadPoolAvailableWorkerThreads: number;
  threadPoolMaxWorkerThreads: number;
  threadPoolAvailableCompletionPortThreads: number;
  threadPoolMaxCompletionPortThreads: number;
  threadPoolWorkerUtilizationPercent: number;
  sampleTime: string;
  source: string;
}

export interface RuntimeSchedulerStatus {
  isolationStrategy: string;
  healthStatus: string;
  healthMessage: string;
  maxConcurrentDevicePolls: number;
  schedulerIntervalMs: number;
  backpressureEnabled: boolean;
  backpressureActive: boolean;
  queueHighWatermark: number;
  queueLowWatermark: number;
  backpressureDelayMs: number;
  maxDevicePollsQueuedPerSchedulerTick: number;
  slowPollThresholdMs: number;
  pollTimeoutMs: number;
  totalQueued: number;
  totalStarted: number;
  totalCompleted: number;
  totalFailed: number;
  totalSlow: number;
  totalBackpressureThrottled: number;
  totalRateLimited: number;
  tagValueChangedPendingCount: number;
  tagValueChangedQueueLimit: number;
  tagValueChangedMaxObservedPendingCount: number;
  totalTagValueChangedQueued: number;
  totalTagValueChangedDispatched: number;
  totalTagValueChangedDropped: number;
  queue: RuntimePollingQueueStatus;
  timeout: RuntimeTimeoutStats;
  tasks: RuntimePollingTaskStatus[];
}

export interface RuntimePollingQueueStatus {
  pendingCount: number;
  recoveryPendingCount: number;
  runningCount: number;
  queueLimit: number;
  highWatermark: number;
  lowWatermark: number;
  utilizationPercent: number;
  backpressureActive: boolean;
  availableWorkers: number;
  rejectedCount: number;
  backpressureThrottledCount: number;
  rateLimitedCount: number;
  maxObservedPendingCount: number;
  lastBackpressureTime: string;
  lastBackpressureMessage: string;
}

export interface RuntimeTimeoutStats {
  pollTimeoutCount: number;
  readTimeoutCount: number;
  recentPollTimeoutCount: number;
  recentReadTimeoutCount: number;
  timeoutWindowSeconds: number;
  lastTimeoutTime: string;
  lastTimeoutDeviceName: string;
  lastTimeoutMessage: string;
}

export interface RuntimePollingTaskStatus {
  deviceId: string;
  deviceName: string;
  taskId: number;
  status: string;
  isQueued: boolean;
  isRunning: boolean;
  queuedTime: string;
  startedTime: string;
  finishedTime: string;
  lastDurationMs: number;
  slowPollCount: number;
  timeoutCount: number;
  lastError: string;
}

export interface ProjectConfig {
  projectId: string;
  name: string;
  channels: ChannelConfig[];
  devices: DeviceConfig[];
  rules: EdgeRuleConfig[];
  flowRules: FlowRuleDefinition[];
}

export interface ChannelConfig {
  id: string;
  name: string;
  enabled: boolean;
  protocol: string;
  driverId: string;
  maxConcurrentDevicePolls: number;
  schedulingWeight: number;
}

export interface EdgeRuleConfig {
  recordAlarmHistory?: boolean | null;
  requireManualHandling?: boolean;
  id: string;
  name: string;
  enabled: boolean;
  conditionType: string;
  sourceChannelId: string;
  sourceChannelName: string;
  sourceDeviceId: string;
  sourceGroupId: string;
  sourceTagId: string;
  sourcePointCode: string;
  sourceDeviceName: string;
  sourceGroupName: string;
  sourceTagName: string;
  sourceDataType: string;
  lowLimit: number;
  highLimit: number;
  deadband: number;
  rateLimitPerSecond: number;
  operator: string;
  compareValue: number;
  logicalOperator: string;
  conditions: EdgeRuleCondition[];
  durationSeconds: number;
  publishToMqtt: boolean;
  publishOnClear: boolean;
  publishTopicTemplate: string;
  publishQos: number;
  activeMessage: string;
  clearMessage: string;
  transformMultiplier?: number;
  transformOffset?: number;
  transformUseAbsolute?: boolean;
  transformExpression?: string;
  transformTimeoutMilliseconds?: number;
  valueScriptId?: string;
  valueScriptVersion?: number;
  qualityOperator?: string;
  qualityValues?: string;
  windowStatistic?: string;
  windowSeconds?: number;
  windowSampleCount?: number;
  aggregationStatistic?: string;
  trendMode?: string;
  trendWindowSeconds?: number;
  trendSampleCount?: number;
  trendMinSlopePerSecond?: number;
  trendChangeThreshold?: number;
  trendStableDeadband?: number;
  noChangeTimeoutSeconds?: number;
  noChangeDeadband?: number;
  noChangeMaxAgeSeconds?: number;
  stateName?: string;
  stateExpectedValue?: string;
  stateClearValue?: string;
  stateTimeoutSeconds?: number;
  relatedChannelId?: string;
  relatedChannelName?: string;
  relatedDeviceId?: string;
  relatedGroupId?: string;
  relatedTagId?: string;
  relatedDeviceName?: string;
  relatedGroupName?: string;
  relatedTagName?: string;
  relatedPointCode?: string;
  relatedDataType?: string;
  relationOperator?: string;
  relationMultiplier?: number;
  relationOffset?: number;
  contextName?: string;
  contextExpectedValue?: string;
  contextOperator?: string;
  contextChannelId?: string;
  contextChannelName?: string;
  contextDeviceId?: string;
  contextGroupId?: string;
  contextTagId?: string;
  contextDeviceName?: string;
  contextGroupName?: string;
  contextTagName?: string;
  contextPointCode?: string;
  contextDataType?: string;
  cycleStartValue?: string;
  cycleEndValue?: string;
  cycleMinSeconds?: number;
  cycleMaxSeconds?: number;
  taktTargetSeconds?: number;
  taktTolerancePercent?: number;
  anomalyMode?: string;
  anomalyThreshold?: number;
  anomalyBaselineWindowSeconds?: number;
  anomalyBaselineSampleCount?: number;
  modelPurpose?: string;
  modelPath?: string;
  modelInputTags?: string;
  modelInputName?: string;
  modelInputNames?: string;
  modelOutputName?: string;
  modelOutputIndex?: number;
  modelOperator?: string;
  modelThreshold?: number;
  modelTimeoutMilliseconds?: number;
  alarmSeverity?: string;
  alarmSuppressSeconds?: number;
  alarmReTriggerSeconds?: number;
  alarmEscalateAfterSeconds?: number;
  actionDelaySeconds?: number;
  actionCooldownSeconds?: number;
  actionMaxPerMinute?: number;
  sequenceWindowSeconds?: number;
  sequenceStepTimeoutSeconds?: number;
  sequenceMinIntervalSeconds?: number;
  sequenceResetOnMismatch?: boolean;
  clearDurationSeconds?: number;
  description: string;
  actions?: EdgeRuleActionConfig[];
}

export interface EdgeRuleActionConfig {
  alarmMessage?: boolean;
  recordAlarmHistory?: boolean | null;
  requireManualHandling?: boolean | null;
  id: string;
  actionType: string;
  enabled: boolean;
  executeOnActive: boolean;
  executeOnClear: boolean;
  topicTemplate: string;
  qos: number;
  activeMessage: string;
  clearMessage: string;
  emailSmtpHost: string;
  emailSmtpPort: number;
  emailEnableSsl: boolean;
  emailUsername: string;
  emailPassword: string;
  emailFrom: string;
  emailTo: string;
  emailCc: string;
  emailSubjectTemplate: string;
  emailBodyTemplate: string;
  webhookUrl: string;
  webhookMethod: string;
  webhookHeaders: string;
  webhookBodyTemplate: string;
  webhookContentType: string;
  webhookTimeoutSeconds: number;
  webhookRetryCount: number;
  debugLabel: string;
}

export interface EdgeRuleCondition {
  id: string;
  sourceChannelId: string;
  sourceChannelName: string;
  sourceDeviceId: string;
  sourceGroupId: string;
  sourceTagId: string;
  sourcePointCode: string;
  sourceDeviceName: string;
  sourceGroupName: string;
  sourceTagName: string;
  sourceDataType: string;
  operator: string;
  compareValue: number;
  transformMultiplier?: number;
  transformOffset?: number;
  transformUseAbsolute?: boolean;
  transformExpression?: string;
  valueScriptId?: string;
  valueScriptVersion?: number;
}

export interface FlowRuleDefinition {
  recordAlarmHistory?: boolean | null;
  requireManualHandling?: boolean;
  id: string;
  name: string;
  description: string;
  enabled: boolean;
  version: number;
  lifecycleState: string;
  publishedVersion: number;
  publishedTime: string;
  publishedBy: string;
  mode: string;
  compiledRuleId: string;
  nodes: FlowRuleNode[];
  edges: FlowRuleEdge[];
  createdTime: string;
  updatedTime: string;
}

export interface FlowRuleNode {
  alarmMessage?: boolean;
  recordAlarmHistory?: boolean | null;
  requireManualHandling?: boolean | null;
  id: string;
  nodeType: string;
  label: string;
  x: number;
  y: number;
  channelId: string;
  channelName: string;
  deviceId: string;
  groupId: string;
  tagId: string;
  deviceName: string;
  groupName: string;
  tagName: string;
  pointCode: string;
  dataType: string;
  conditionType: string;
  operator: string;
  compareValue: number;
  lowLimit: number;
  highLimit: number;
  deadband: number;
  rateLimitPerSecond: number;
  hysteresisMode: string;
  hysteresisOnValue: number;
  hysteresisOffValue: number;
  expression: string;
  alarmLevels: FlowRuleAlarmLevel[];
  qualityOperator: string;
  qualityValues: string;
  windowStatistic: string;
  windowSeconds: number;
  windowSampleCount: number;
  aggregationStatistic: string;
  trendMode: string;
  trendWindowSeconds: number;
  trendSampleCount: number;
  trendMinSlopePerSecond: number;
  trendChangeThreshold: number;
  trendStableDeadband: number;
  noChangeTimeoutSeconds: number;
  noChangeDeadband: number;
  noChangeMaxAgeSeconds: number;
  stateName: string;
  stateExpectedValue: string;
  stateClearValue: string;
  stateTimeoutSeconds: number;
  relatedChannelId: string;
  relatedChannelName: string;
  relatedDeviceId: string;
  relatedGroupId: string;
  relatedTagId: string;
  relatedDeviceName: string;
  relatedGroupName: string;
  relatedTagName: string;
  relatedPointCode: string;
  relatedDataType: string;
  relationOperator: string;
  relationMultiplier: number;
  relationOffset: number;
  contextName: string;
  contextExpectedValue: string;
  contextOperator: string;
  contextChannelId: string;
  contextChannelName: string;
  contextDeviceId: string;
  contextGroupId: string;
  contextTagId: string;
  contextDeviceName: string;
  contextGroupName: string;
  contextTagName: string;
  contextPointCode: string;
  contextDataType: string;
  cycleStartValue: string;
  cycleEndValue: string;
  cycleMinSeconds: number;
  cycleMaxSeconds: number;
  taktTargetSeconds: number;
  taktTolerancePercent: number;
  anomalyMode: string;
  anomalyThreshold: number;
  anomalyBaselineWindowSeconds: number;
  anomalyBaselineSampleCount: number;
  modelPurpose: string;
  modelPath: string;
  modelInputTags: string;
  modelInputName: string;
  modelInputNames: string;
  modelOutputName: string;
  modelOutputIndex: number;
  modelOperator: string;
  modelThreshold: number;
  modelTimeoutMilliseconds: number;
  alarmSeverity: string;
  alarmSuppressSeconds: number;
  alarmReTriggerSeconds: number;
  alarmEscalateAfterSeconds: number;
  actionDelaySeconds: number;
  actionCooldownSeconds: number;
  actionMaxPerMinute: number;
  debugEnabled: boolean;
  debugLabel: string;
  transformMultiplier: number;
  transformOffset: number;
  transformUseAbsolute: boolean;
  transformExpression: string;
  transformTimeoutMilliseconds: number;
  valueScriptId: string;
  valueScriptVersion: number;
  valueScriptCategory: string;
  valueScriptInputDataType: string;
  valueScriptOutputDataType: string;
  sequenceWindowSeconds: number;
  sequenceStepTimeoutSeconds: number;
  sequenceMinIntervalSeconds: number;
  sequenceResetOnMismatch: boolean;
  clearDurationSeconds: number;
  logicalOperator: string;
  durationSeconds: number;
  publishToMqtt: boolean;
  publishOnClear: boolean;
  topicTemplate: string;
  publishQos: number;
  activeMessage: string;
  clearMessage: string;
  executeOnActive: boolean;
  executeOnClear: boolean;
  emailSmtpHost: string;
  emailSmtpPort: number;
  emailEnableSsl: boolean;
  emailUsername: string;
  emailPassword: string;
  emailFrom: string;
  emailTo: string;
  emailCc: string;
  emailSubjectTemplate: string;
  emailBodyTemplate: string;
  webhookUrl: string;
  webhookMethod: string;
  webhookHeaders: string;
  webhookBodyTemplate: string;
  webhookContentType: string;
  webhookTimeoutSeconds: number;
  webhookRetryCount: number;
}

export interface FlowRuleAlarmLevel {
  id: string;
  name: string;
  severity: string;
  operator: string;
  compareValue: number;
  message: string;
}

export interface FlowRuleEdge {
  id: string;
  sourceNodeId: string;
  targetNodeId: string;
  sourcePort: string;
  targetPort: string;
}

export interface DeviceConfig {
  id: string;
  channelId: string;
  name: string;
  enabled: boolean;
  protocol: string;
  connection: PlcConnection;
  defaultScanRateMs: number;
  failureRetryDelayMs: number;
  maxFailureRetryDelayMs: number;
  tags: TagConfig[];
  groups: GroupConfig[];
}

export interface PlcConnection {
  protocol: string;
  host: string;
  port: number;
  rack: number;
  slot: number;
  timeoutMilliseconds: number;
  wordOrder: string;
  transport: string;
  dataBits: number;
  serialParity: string;
  serialStopBits: string;
  username: string;
  password: string;
  opcUaSecurityPolicy: string;
  opcUaMessageSecurityMode: string;
  opcUaAutoTrustServerCertificate: boolean;
  opcUaQueueSize: number;
  opcDaServerProgId: string;
  opcDaGroupName: string;
  driverId: string;
  driverOptionsJson: string;
}

export interface GatewayConnectionParameterDefinition {
  udpDefaultPort?: number | null;
  key: string;
  label: string;
  parameterType: string;
  group: string;
  defaultValue: string;
  placeholder: string;
  helpText: string;
  unit: string;
  required: boolean;
  secret: boolean;
  advanced: boolean;
  readOnly: boolean;
  min?: number | null;
  max?: number | null;
  options: string[];
}

export interface GatewayProtocolCatalogItem {
  tagAddressExamples?: Record<string, string>;
  driverId: string;
  displayName: string;
  protocol: string;
  category: string;
  builtIn: boolean;
  signatureStatus: string;
  signatureError: string;
  capabilities: GatewayProtocolCapabilities;
  parameters: GatewayConnectionParameterDefinition[];
}

export interface GatewayProtocolCapabilities {
  asyncKind: string;
  preferredReadMode: string;
  supportsRead: boolean;
  supportsWrite: boolean;
  supportsNativeAsync: boolean;
  supportsBatchRead: boolean;
  supportsSubscription: boolean;
  supportsAddressValidation: boolean;
  supportsConcurrentRequests: boolean;
  requiresSerializedAccess: boolean;
  maxBatchItems: number;
  maxSubscriptionItems: number;
  notes: string;
}

export interface GroupConfig {
  id: string;
  deviceId: string;
  name: string;
  enabled: boolean;
  scanRateMs: number;
  tags: TagConfig[];
}

export interface TagConfig {
  id: string;
  deviceId: string;
  groupId: string;
  name: string;
  protocol: string;
  address: string;
  meterAddress: string;
  meterDataIdentifier: string;
  meterType: string;
  dataType: string;
  elementCount: number;
  elementOffset: number;
  enabled: boolean;
  mqttPublishEnabled: boolean;
  accessMode: string;
  scanRateMs: number;
  failureRetryDelayMs: number;
  unit: string;
  pointCode: string;
  assetPath: string;
  businessType: string;
  source: string;
  precision: number;
  scaling: ScalingConfig;
  cleaning: DataCleaningConfig;
  alarm: TagAlarmConfig;
  description: string;
  isVirtual: boolean;
  virtualModel: VirtualModelTagConfig;
}

export interface VirtualModelTagConfig {
  modelId: string;
  modelVersion: number;
  inputName: string;
  inputNames: string;
  outputName: string;
  outputIndex: number;
  triggerMode: "OnInputChanged" | "Interval";
  intervalMilliseconds: number;
  debounceMilliseconds: number;
  maxInputAgeMilliseconds: number;
  timeoutMilliseconds: number;
  failurePolicy: "KeepLastGood" | "UseFallback" | "MarkBad";
  fallbackValue: string;
  boolThreshold: number;
  inputs: VirtualModelInputBinding[];
}

export interface VirtualModelInputBinding {
  featureName: string;
  tagPath: string;
  multiplier: number;
  offset: number;
}

export interface ScalingConfig {
  enabled: boolean;
  multiplier: number;
  offset: number;
  clampEnabled: boolean;
  minValue: number;
  maxValue: number;
  decimalPlaces: number;
}

export interface DataCleaningConfig {
  enabled: boolean;
  outOfRangeEnabled: boolean;
  minValue: number;
  maxValue: number;
  deadbandEnabled: boolean;
  deadband: number;
  duplicateFilterEnabled: boolean;
  spikeFilterEnabled: boolean;
  spikeThreshold: number;
  spikeWindowSeconds: number;
  enumMappingEnabled: boolean;
  enumMappings: DataCleaningEnumMapping[];
  unitConversionEnabled: boolean;
  sourceUnit: string;
  targetUnit: string;
  unitMultiplier: number;
  unitOffset: number;
  preserveLastGoodOnFilter: boolean;
  valueScriptEnabled: boolean;
  valueScriptId: string;
  valueScriptVersion: number;
  valueScriptTimeoutMilliseconds: number;
  valueScriptFailurePolicy: "KeepLastGood" | "UseOriginal" | "MarkBad";
}

export interface DataCleaningEnumMapping {
  rawValue: string;
  cleanValue: string;
  description: string;
}

export interface TagAlarmConfig {
  requireManualHandling?: boolean;
  enabled: boolean;
  lowLimit: number;
  highLimit: number;
  lowAlarmMessage: string;
  highAlarmMessage: string;
  warningDeviation: number;
  lowWarningMessage: string;
  highWarningMessage: string;
}

export interface MqttStatus {
  enabled: boolean;
  connected: boolean;
  state: string;
  host: string;
  port: number;
  lastError: string;
}

export interface MqttRuntimeStatus {
  enabled: boolean;
  gatewayId: string;
  gatewayName: string;
  siteName: string;
  cloudProtocolVersion: string;
  configVersion: number;
  publishMode: string;
  isRunning: boolean;
  isConnected: boolean;
  broker: string;
  subscribeTopic: string;
  publishEnabled: boolean;
  publishTopicTemplate: string;
  publishQos: number;
  heartbeatTopic: string;
  statusTopic: string;
  commandReplyTopicTemplate: string;
  sparkplugEnabled: boolean;
  sparkplugNamespace: string;
  sparkplugGroupId: string;
  sparkplugEdgeNodeId: string;
  sparkplugNodeBirthTopic: string;
  sparkplugNodeDeathTopic: string;
  outboxDirectory: string;
  outboxQuarantineDirectory: string;
  lastError: string;
  lastMessage: string;
  lastWriteResult: string;
  lastPublishResult: string;
  lastConnectedTime: string;
  lastMessageTime: string;
  lastPublishTime: string;
  lastPublishFailureTime: string;
  lastSparkplugBirthTime: string;
  lastSparkplugDeathTime: string;
  nextPublishRetryTime: string;
  circuitBreaker: CircuitBreakerStatus;
  reconnectCount: number;
  receivedCount: number;
  successfulWrites: number;
  failedWrites: number;
  publishedCount: number;
  failedPublishes: number;
  sparkplugBirthCount: number;
  sparkplugDeathCount: number;
  sparkplugDataCount: number;
  outboxPendingCount: number;
  alarmPendingCount: number;
  alarmOldestPendingAgeSeconds: number;
  outboxEnqueuedCount: number;
  outboxBytes: number;
  outboxExpiredDeletedCount: number;
  outboxOverflowDeletedCount: number;
  outboxInvalidMessageCount: number;
  outboxQuarantinedMessageCount: number;
  outboxQuarantineCount: number;
  outboxQuarantineBytes: number;
  outboxQuarantineExpiredDeletedCount: number;
  outboxOldestPendingTime: string;
  outboxNewestPendingTime: string;
  outboxOldestQuarantineTime: string;
  outboxNewestQuarantineTime: string;
  outboxOldestPendingAgeSeconds: number;
  publishRetryBackoffSeconds: number;
  publishConsecutiveFailureCount: number;
}

export interface OpcUaServerRuntimeStatus {
  advertisedEndpointUrl?: string;
  listenEndpointUrl?: string;
  enabled: boolean;
  isRunning: boolean;
  applicationName: string;
  endpointUrl: string;
  namespaceUri: string;
  channelNodeCount: number;
  deviceNodeCount: number;
  groupNodeCount: number;
  tagNodeCount: number;
  valueUpdateCount: number;
  startedTime: string;
  lastReloadTime: string;
  lastValueUpdateTime: string;
  lastError: string;
  lastMessage: string;
}

export interface OpcUaServerConfig {
  advertisedEndpointUrl?: string;
  listenEndpointUrl?: string;
  certificateAlternativeNames?: string[];
  enabled: boolean;
  applicationName: string;
  applicationUri: string;
  productUri: string;
  host: string;
  port: number;
  endpointPath: string;
  endpointUrl: string;
  namespaceUri: string;
  certificateStorePath: string;
  autoAcceptUntrustedCertificates: boolean;
  allowAnonymous: boolean;
  usernamePasswordEnabled: boolean;
  username: string;
  password: string;
  passwordConfigured: boolean;
  securityPolicy: string;
  securityMode: 'None' | 'Sign' | 'SignAndEncrypt';
  allowSecurityPolicyNone: boolean;
  enableBasic256SignAndEncrypt: boolean;
  enableBasic256Sha256SignAndEncrypt: boolean;
  minimumSamplingIntervalMs: number;
  publishDiagnostics: boolean;
}

export interface HistoryRuntimeStatus {
  enabled: boolean;
  isRunning: boolean;
  directory: string;
  retentionDays: number;
  valueFiles: number;
  alarmFiles: number;
  publishFiles: number;
  totalBytes: number;
  coldDirectory: string;
  tieringEnabled: boolean;
  retentionPolicy: string;
  hotRetentionDays: number;
  coldRetentionDays: number;
  storageCompressionEnabled: boolean;
  autoCleanupEnabled: boolean;
  cleanupIntervalHours: number;
  lastCleanupTime: string;
  nextCleanupTime: string;
  hotFileCount: number;
  coldFileCount: number;
  compressedFileCount: number;
  hotBytes: number;
  coldBytes: number;
  compressedBytes: number;
  dataProcessingEnabled: boolean;
  compressionEnabled: boolean;
  downsamplingEnabled: boolean;
  alignmentEnabled: boolean;
  fillEnabled: boolean;
  aggregationEnabled: boolean;
  receivedValueCount: number;
  writtenValueCount: number;
  skippedValueCount: number;
  compressedValueCount: number;
  downsampledValueCount: number;
  filledValueCount: number;
  aggregatedValueCount: number;
  isDegraded: boolean;
  lastErrorTime: string;
  lastError: string;
  circuitBreaker: CircuitBreakerStatus;
}

export interface HistoryConfig {
  enabled: boolean;
  directory: string;
  retentionDays: number;
  maxViewRecords: number;
  dataProcessing: HistoryDataProcessingConfig;
  storage: HistoryStorageConfig;
}

export interface HistoryStorageConfig {
  tieringEnabled: boolean;
  coldDirectory: string;
  retentionPolicy: string;
  hotRetentionDays: number;
  coldRetentionDays: number;
  compressionEnabled: boolean;
  compressHotFiles: boolean;
  compressColdFiles: boolean;
  compressAfterDays: number;
  autoCleanupEnabled: boolean;
  cleanupIntervalHours: number;
  maxStorageMegabytes: number;
  valueFileSegmentMegabytes: number;
}

export interface HistoryDataProcessingConfig {
  enabled: boolean;
  compressionEnabled: boolean;
  compressionTolerance: number;
  compressDuplicateText: boolean;
  downsamplingEnabled: boolean;
  downsamplingIntervalMs: number;
  alignmentEnabled: boolean;
  alignmentIntervalMs: number;
  fillEnabled: boolean;
  fillIntervalMs: number;
  fillMaxGapSeconds: number;
  fillMode: string;
  aggregationEnabled: boolean;
  aggregationIntervalSeconds: number;
  aggregationMethods: string;
  maxSyntheticPointsPerInput: number;
}

export interface RuleEngineRuntimeStatus {
  isRunning: boolean;
  enabled: boolean;
  ruleCount: number;
  enabledRuleCount: number;
  activeRuleCount: number;
  cachedSnapshotCount: number;
  recentEventCount: number;
  evaluationCount: number;
  triggeredCount: number;
  clearedCount: number;
  failedEvaluationCount: number;
  actionFailureCount: number;
  pendingActionCount: number;
  droppedActionCount: number;
  pendingInputEventCount: number;
  maxObservedPendingInputEventCount: number;
  droppedInputEventCount: number;
  lastEvaluationTime: string;
  lastEventTime: string;
  lastErrorTime: string;
  lastError: string;
  circuitBreaker: CircuitBreakerStatus;
  recentEvents: RuleEngineRuntimeEvent[];
  rules: RuleEngineRuleRuntimeStatus[];
}

export interface RuleEngineRuleRuntimeStatus {
  ruleId: string;
  ruleName: string;
  conditionType: string;
  isActive: boolean;
  activeState: string;
  lastEvaluationTime: string;
  lastTriggeredTime: string;
  lastClearedTime: string;
  lastErrorTime: string;
  lastError: string;
  evaluationCount: number;
  triggeredCount: number;
  clearedCount: number;
  failedEvaluationCount: number;
  actionFailureCount: number;
  recentEvents: RuleEngineRuntimeEvent[];
}

export interface RuleEngineRuntimeEvent {
  eventId: string;
  ruleId: string;
  ruleName: string;
  conditionType: string;
  eventType: string;
  state: string;
  message: string;
  severity: string;
  topic: string;
  pointCode: string;
  channelId: string;
  channelName: string;
  deviceId: string;
  deviceName: string;
  groupId: string;
  groupName: string;
  tagId: string;
  tagName: string;
  value: number;
  threshold: number;
  timestamp: string;
}

export interface SyncPayload {
  status: GatewayStatus;
  project: ProjectConfig;
  mqtt: Record<string, unknown>;
  opcUa: OpcUaServerConfig;
  history: HistoryConfig;
  storageHealth: StorageHealthConfig;
}

export interface WriteTagCommand {
  channelId: string;
  deviceId: string;
  groupId: string;
  tagId: string;
  channelName?: string;
  deviceName: string;
  groupName: string;
  tagName: string;
  dataType: string;
  valueText: string;
  timeoutMilliseconds?: number;
}

export interface WriteTagResult {
  outcomeUnknown?: boolean;
  writeExecution?: PlcWriteExecution
  success: boolean;
  channelId: string;
  channelName: string;
  deviceId: string;
  groupId: string;
  tagId: string;
  deviceName: string;
  groupName: string;
  tagName: string;
  dataType: string;
  quality: string;
  timestamp: string;
  errorMessage?: string;
  currentValueText: string;
}
export interface PlcWriteExecution {
  commandId:string
  lastAttemptId?:string
  confirmedSegments:number
  outcome:string
}

export interface GatewayPackageCompatibility {
  minimumGlibcVersion?: string;
  operatingSystem: string;
  architecture: string;
  runtimeIdentifier: string;
  targetFramework: string;
  requiredDotNetMajor: number;
  minimumHaStateVersion: number;
  maximumHaStateVersion: number;
}
export interface GatewayUpdatePackageManifest {
  compatibility?: GatewayPackageCompatibility;
  manifestVersion: number;
  packageId: string;
  product: string;
  packageType: string;
  version: string;
  minVersion: string;
  createdTime: string;
  buildId: string;
  entryDirectory: string;
  requiresRestart: boolean;
  description: string;
  hashAlgorithm: string;
  files: GatewayUpdatePackageFileDigest[];
  signatureAlgorithm: string;
  signature: string;
  signer: string;
  signedTime?: string | null;
}

export interface GatewayUpdatePackageFileDigest {
  path: string;
  sha256: string;
  sizeBytes: number;
}

export interface GatewayUpdatePackageRecord {
  packageId: string;
  packageType: string;
  version: string;
  fileName: string;
  storedPath: string;
  sha256: string;
  sizeBytes: number;
  uploadedTime: string;
  status: string;
  errorMessage: string;
  manifestVersion: number;
  fileCount: number;
  contentHashValid: boolean;
  signatureValid: boolean;
  trustStatus: string;
  trustMessage: string;
  signer: string;
  signedTime?: string | null;
  manifest: GatewayUpdatePackageManifest;
}

export interface GatewayRollbackPoint {
  rollbackId: string;
  version: string;
  sourcePackageId: string;
  createdTime: string;
  directory: string;
  sizeBytes: number;
  fileCount: number;
}

export interface GatewayPendingUpdateAction {
  progressPercent?: number;
  progressMessage?: string;
  actionId: string;
  actionType: string;
  packageId: string;
  rollbackId: string;
  version: string;
  packagePath: string;
  sourceDirectory: string;
  targetDirectory: string;
  rollbackDirectory: string;
  scriptPath: string;
  requiresServiceRestart: boolean;
  createdTime: string;
  status: string;
  errorMessage?: string;
  executionLogPath?: string;
  appliedTime?: string | null;
}

export interface GatewayUpdateStatus {
  applySupportMessage?: string;
  runtimeCompatibility?: GatewayPackageCompatibility;
  enabled: boolean;
  supportsApply?: boolean;
  maxPackageMegabytes?: number;
  productId: string;
  currentVersion: string;
  installDirectory: string;
  updateDirectory: string;
  offlineScriptPath: string;
  requirePackageFileDigests: boolean;
  requirePackageSignature: boolean;
  trustedPackagePublicKeyConfigured: boolean;
  pendingAction?: GatewayPendingUpdateAction | null;
  packages: GatewayUpdatePackageRecord[];
  rollbackPoints: GatewayRollbackPoint[];
}

export interface GatewayPrepareUpdateResult {
  prepared: boolean;
  message: string;
  pendingAction: GatewayPendingUpdateAction;
}

export interface GatewaySupportRuntimeSummary {
  isRunning: boolean;
  projectId: string;
  projectName: string;
  configurationStore: string;
  deviceCount: number;
  onlineDeviceCount: number;
  tagCount: number;
  goodTagCount: number;
  badTagCount: number;
  noDataTagCount: number;
  startedTime: string;
  lastReloadTime: string;
}

export interface GatewaySupportComponent {
  name: string;
  status: string;
  message: string;
  data: Record<string, unknown>;
}

export interface GatewaySupportAuditEntry {
  timestamp: string;
  action: string;
  outcome: string;
  target: string;
  userName: string;
  path: string;
  traceId: string;
  errorMessage: string;
}

export interface GatewaySupportSnapshot {
  snapshotId: string;
  traceId: string;
  capturedTimeUtc: string;
  capturedBy: string;
  productId: string;
  version: string;
  environmentName: string;
  machineName: string;
  processId: number;
  runtime: GatewaySupportRuntimeSummary;
  components: GatewaySupportComponent[];
  recentErrors: RuntimeErrorDetail[];
  recentAudit: GatewaySupportAuditEntry[];
  auditDetailsIncluded: boolean;
  recommendedActions: string[];
}

export interface GatewayWatchdogCheckResult {
  name: string;
  state: string;
  message: string;
  observedTime: string;
  recoveryRecommended: boolean;
}

export interface GatewayWatchdogRecoveryEvent {
  timestamp: string;
  action: string;
  outcome: string;
  reason: string;
  errorMessage: string;
}

export interface GatewayRestartProtectionStatus {
  recentRecoveryCount: number;
  recentHostRestartRequestCount: number;
  recoveryBlocked: boolean;
  hostRestartBlocked: boolean;
  windowStartTime: string;
  nextAllowedRecoveryTime: string;
}

export interface GatewayWatchdogStatus {
  enabled: boolean;
  state: string;
  startedTime: string;
  lastCheckTime: string;
  lastHealthyTime: string;
  lastRecoveryTime: string;
  lastIssue: string;
  checkCount: number;
  recoveryAttemptCount: number;
  recoverySuccessCount: number;
  recoveryFailureCount: number;
  blockedRecoveryCount: number;
  hostRestartRequestCount: number;
  checks: GatewayWatchdogCheckResult[];
  recentEvents: GatewayWatchdogRecoveryEvent[];
  restartProtection: GatewayRestartProtectionStatus;
}

export interface GatewayWatchdogConfig {
  enabled: boolean;
  checkIntervalSeconds: number;
  startupGraceSeconds: number;
  runtimeNoProgressSeconds: number;
  recoveryCooldownSeconds: number;
  recoveryTimeoutSeconds: number;
  maxRecoveriesPerWindow: number;
  recoveryWindowMinutes: number;
  maxHostRestartRequestsPerWindow: number;
  hostRestartProtectionWindowMinutes: number;
  requestHostStopOnUnrecoverable: boolean;
  stateDirectory: string;
  monitorMqtt: boolean;
  mqttDisconnectedSeconds: number;
  monitorHistory: boolean;
  monitorRuleEngine: boolean;
  monitorOpcUa: boolean;
  monitorScheduler: boolean;
}

export interface GatewayDeviceTemplateSummary {
  nameEn?: string;
  descriptionEn?: string;
  driverId: string;
  defaultPort: number;
  defaultHost: string;
  defaultStation?: number | null;
  templateId: string;
  name: string;
  protocol: string;
  description: string;
  groupCount: number;
  tagCount: number;
}

export interface GatewayDeviceTemplateApplyRequest {
  channelId: string;
  station?: number;
  deviceName: string;
  host: string;
  port: number;
  groupName: string;
  defaultScanRateMs: number;
}

export interface GatewayDeviceTemplateApplyResult {
  device: DeviceConfig;
  addedGroupCount: number;
  addedTagCount: number;
}

export interface GatewayTagImportResult {
  totalRows: number;
  addedCount: number;
  updatedCount: number;
  warnings: string[];
}

export interface GatewayCompatibilityMatrix {
  gatewayVersion: string;
  configurationSchemaVersion: string;
  backupSchemaVersion: string;
  minimumSupportedPluginManifestVersion: string;
  items: GatewayCompatibilityItem[];
}

export interface GatewayCompatibilityItem {
  capability: string;
  currentVersion: string;
  compatibleRange: string;
  status: string;
  notes: string;
}

export interface GatewayProtocolDriverInfo {
  driverId: string;
  displayName: string;
  protocol: string;
  version: string;
  minGatewayVersion: string;
  maxGatewayVersion: string;
  assemblyPath: string;
  assemblySha256: string;
  signatureStatus: string;
  signatureError: string;
  signer: string;
  loadContextId: string;
  builtIn: boolean;
  capabilities: GatewayProtocolCapabilities;
}

export class SessionExpiredError extends Error {}
export class NetworkRequestError extends Error {}
export class HttpRequestError extends Error {
  constructor(readonly status: number, message: string, readonly code?: string) { super(message); }
}

export type GatewayStartupState = 'starting' | 'ready' | 'failed' | 'stopping';
export class GatewayStartupError extends HttpRequestError {
  constructor(readonly state: Exclude<GatewayStartupState, 'ready'>, message: string) { super(503, message); }
}

export async function loadStartupState(signal: AbortSignal): Promise<GatewayStartupState> {
  const status = await request<{ state: GatewayStartupState }>('/api/startup/status', { signal, cache: 'no-store' });
  if (!['starting', 'ready', 'failed', 'stopping'].includes(status.state))
    throw new Error('无法获取网关启动状态');
  return status.state;
}

export async function request<T>(url: string, init?: RequestInit, legacyFallback?: () => Promise<T>): Promise<T> {
  const saving = url.startsWith('/api/config/') && !!init?.method && !['GET', 'HEAD'].includes(init.method.toUpperCase());
  if (saving) beginConfigurationSave();
  try {
  let response: Response;
  let approvalTicket:string|undefined;
  for(let attempt=0;;attempt++){
  try {
    const headers=new Headers(init?.headers);
    if(!headers.has("Content-Type") && !(init?.body instanceof FormData))headers.set("Content-Type","application/json");
    if(approvalTicket)headers.set("X-IPC-Reauth",approvalTicket);
    response = await fetch(url, { ...init, credentials: "include", headers });
  } catch (error) {
    if (isAbortError(error)) throw error;
    throw new NetworkRequestError(
      localizeErrorMessage(
        error instanceof Error ? error.message : undefined,
      ) || "网络请求失败，请检查后端服务。",
    );
  }

  if (legacyFallback && (response.status === 404 ||
    (response.ok && response.headers.get("Content-Type")?.includes("text/html")))) {
    return legacyFallback();
  }
  if (!response.ok) {
    const payload = (await response.json().catch(() => undefined)) as
      { errorMessage?: string; errorCode?: string; state?: string; reauthContext?:string } | undefined;
    if(response.status===403 && payload?.errorCode==="REAUTH_REQUIRED" && payload.reauthContext && attempt===0 && typeof init?.body!=="object") {
      try { approvalTicket=await requestSensitiveApproval(payload.reauthContext,init?.signal); }
      catch (error) {
        if(isAbortError(error))throw error;
        throw new HttpRequestError(403,error instanceof Error?error.message:String(error),"REAUTH_NOT_COMPLETED");
      }
      if(init?.signal?.aborted)throw new DOMException("Aborted","AbortError");
      continue;
    }
    const message = localizeErrorMessage(payload?.errorMessage);
    if (response.status === 401) throw new SessionExpiredError(message || "登录已过期，请重新登录");
    if (response.status === 503 && (payload?.state === 'starting' || payload?.state === 'failed' || payload?.state === 'stopping'))
      throw new GatewayStartupError(payload.state, message);
    throw new HttpRequestError(response.status, message || `请求失败（HTTP ${response.status}）`, payload?.errorCode);
  }

  return (await response.json()) as T;
  }
  } finally { if (saving) endConfigurationSave(); }
}

async function requestHealth<T>(url: string, signal?: AbortSignal): Promise<T> {
  let response: Response;
  try {
    response = await fetch(url, {
      credentials: "include",
      signal,
      headers: {
        Accept: "application/json",
      },
    });
  } catch (error) {
    if (isAbortError(error)) throw error;
    throw new Error(
      localizeErrorMessage(
        error instanceof Error ? error.message : undefined,
      ) || "网络请求失败，请检查后端服务。",
    );
  }

  if (response.status === 401) {
    throw new Error("登录已过期，请重新登录");
  }

  const payload = await response.json().catch(() => undefined);
  if (!response.ok && response.status !== 503) {
    throw new Error(`请求失败（HTTP ${response.status}）`);
  }

  return payload as T;
}

export interface GatewayCaptchaChallenge {
  success: boolean;
  challengeId: string;
  backgroundImage: string;
  pieceImage: string;
  width: number;
  height: number;
  pieceWidth: number;
  pieceHeight: number;
  pieceY: number;
  expiresAt: string;
}

export interface GatewayCaptchaVerification {
  success: boolean;
  verificationToken: string;
  expiresAt: string;
}

export async function createCaptchaChallenge(signal?: AbortSignal) {
  const result = await request<GatewayCaptchaChallenge & { errorMessage?: string }>(
    "/api/auth/captcha/challenge",
    { method: "POST", signal, cache: "no-store" },
  );
  if (!result.success) throw new Error(result.errorMessage || "验证码加载失败，请刷新重试");
  return result;
}

export async function verifyCaptcha(challengeId: string, offsetX: number, signal?: AbortSignal) {
  const result = await request<GatewayCaptchaVerification & { errorMessage?: string }>(
    "/api/auth/captcha/verify",
    { method: "POST", body: JSON.stringify({ challengeId, offsetX }), signal, cache: "no-store" },
  );
  if (!result.success) throw new Error(result.errorMessage || "拼图验证失败，请重新验证");
  return result;
}

export async function login(username: string, password: string, captchaToken: string) {
  return request<{ success: boolean; token: string; errorMessage?: string }>(
    "/api/auth/login",
    {
      method: "POST",
      body: JSON.stringify({ username, password, captchaToken }),
    },
  );
}

export async function logout() {
  return request<{ success: boolean }>("/api/auth/logout", { method: "POST" });
}

export async function loadCurrentUser(signal?: AbortSignal) {
  return request<GatewayCurrentUserResponse>("/api/auth/me", { signal });
}

export async function changeCurrentPassword(
  currentPassword: string,
  newPassword: string,
) {
  const result = await request<ApiResult<{ changed: boolean }>>(
    "/api/auth/password",
    {
      method: "PUT",
      body: JSON.stringify({ currentPassword, newPassword }),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "密码修改失败",
    );
  return result.data;
}

export async function loadUsers() {
  const result = await request<ApiResult<GatewayUserInfo[]>>("/api/auth/users");
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "人员加载失败",
    );
  return result.data;
}

export async function createUser(user: GatewayUserSaveRequest) {
  const result = await request<ApiResult<GatewayUserInfo>>("/api/auth/users", {
    method: "POST",
    body: JSON.stringify(user),
  });
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "人员新增失败",
    );
  return result.data;
}

export async function updateUser(
  username: string,
  user: GatewayUserSaveRequest,
) {
  const result = await request<ApiResult<GatewayUserInfo>>(
    `/api/auth/users/${encodeURIComponent(username)}`,
    {
      method: "PUT",
      body: JSON.stringify(user),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "人员更新失败",
    );
  return result.data;
}

export async function resetUserPassword(
  username: string,
  payload: GatewayUserPasswordResetRequest,
) {
  const result = await request<ApiResult<GatewayUserInfo>>(
    `/api/auth/users/${encodeURIComponent(username)}/password`,
    {
      method: "PUT",
      body: JSON.stringify(payload),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "密码重置失败",
    );
  return result.data;
}

export async function deleteUser(username: string) {
  const result = await request<ApiResult<{ deleted: boolean }>>(
    `/api/auth/users/${encodeURIComponent(username)}`,
    {
      method: "DELETE",
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "人员删除失败",
    );
  return result.data;
}

export async function loadRolePermissions() {
  const result = await request<ApiResult<GatewayPermissionInfo[]>>(
    "/api/auth/permissions",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "角色权限加载失败",
    );
  return result.data;
}

export async function loadRoles() {
  const result = await request<ApiResult<GatewayRoleInfo[]>>("/api/auth/roles");
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "角色加载失败",
    );
  return result.data;
}

export async function createRole(role: GatewayRoleSaveRequest) {
  const result = await request<ApiResult<GatewayRoleInfo>>("/api/auth/roles", {
    method: "POST",
    body: JSON.stringify(role),
  });
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "角色新增失败",
    );
  return result.data;
}

export async function updateRole(
  roleName: string,
  role: GatewayRoleSaveRequest,
) {
  const result = await request<ApiResult<GatewayRoleInfo>>(
    `/api/auth/roles/${encodeURIComponent(roleName)}`,
    {
      method: "PUT",
      body: JSON.stringify(role),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "角色更新失败",
    );
  return result.data;
}

export async function updateRolePermissions(
  roleName: string,
  permissions: string[],
) {
  const result = await request<ApiResult<GatewayRoleInfo>>(
    `/api/auth/roles/${encodeURIComponent(roleName)}/permissions`,
    {
      method: "PUT",
      body: JSON.stringify({ permissions }),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "权限分配保存失败",
    );
  return result.data;
}

export async function deleteRole(roleName: string) {
  const result = await request<ApiResult<{ deleted: boolean }>>(
    `/api/auth/roles/${encodeURIComponent(roleName)}`,
    {
      method: "DELETE",
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "角色删除失败",
    );
  return result.data;
}

export async function loadSync(signal?: AbortSignal) {
  const result = await request<ApiResult<SyncPayload>>("/api/config/sync", {
    signal,
  });
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "同步运行数据失败",
    );
  result.data.status.tags.forEach(decodeTagSnapshot);
  return result.data;
}

export async function loadStatus(signal?: AbortSignal) {
  const result = await request<ApiResult<GatewayStatus>>("/api/config/status", {
    signal,
  });
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) ||
        "Runtime status failed to load",
    );
  result.data.tags.forEach(decodeTagSnapshot);
  return result.data;
}

export async function loadProtocolCatalog() {
  const result = await request<ApiResult<GatewayProtocolCatalogItem[]>>(
    "/api/config/protocols",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) ||
        "Protocol catalog failed to load",
    );
  return result.data;
}

export async function loadReadyHealth(signal?: AbortSignal) {
  return requestHealth<GatewayHealthResponse>("/api/health/ready", signal);
}

export async function loadStorageHealth() {
  const result = await request<ApiResult<StorageHealthConfig>>(
    "/api/config/storage-health",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "历史库健康配置加载失败",
    );
  return result.data;
}

export async function loadAuditLogs(query: GatewayAuditLogQuery = {}) {
  const params = buildAuditLogParams(query);
  const suffix = params.toString() ? `?${params.toString()}` : "";
  const result = await request<ApiResult<GatewayAuditLogQueryResult>>(
    `/api/config/audit${suffix}`,
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "审计日志加载失败",
    );
  return result.data;
}

export async function exportAuditLogs(query: GatewayAuditLogQuery = {}) {
  const params = buildAuditLogParams(query);
  const suffix = params.toString() ? `?${params.toString()}` : "";
  let response: Response;
  try {
    response = await fetch(`/api/config/audit/export${suffix}`, {
      credentials: "include",
      headers: {
        Accept: "text/csv",
      },
    });
  } catch (error) {
    if (isAbortError(error)) throw error;
    throw new Error(
      localizeErrorMessage(
        error instanceof Error ? error.message : undefined,
      ) || "网络请求失败，请检查后端服务。",
    );
  }

  if (!response.ok) {
    throw new Error(
      response.status === 401
        ? "登录已过期，请重新登录"
        : `导出失败（HTTP ${response.status}）`,
    );
  }

  return await response.blob();
}

export async function loadSecuritySummary() {
  const result = await request<ApiResult<GatewaySecuritySummary>>(
    "/api/security/summary",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "工业安全配置加载失败",
    );
  return result.data;
}

export async function loadSecurityCertificates() {
  const result = await request<ApiResult<GatewayCertificateInventory>>(
    "/api/security/certificates",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "证书状态加载失败",
    );
  return result.data;
}

export async function loadUpdateStatus(signal?: AbortSignal) {
  const result = await request<ApiResult<GatewayUpdateStatus>>(
    "/api/maintenance/updates/status",
    { signal },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "安装升级状态加载失败",
    );
  return result.data;
}

export async function loadUpdateProgress(signal: AbortSignal) {
  type Progress = Pick<GatewayUpdateStatus, "currentVersion" | "pendingAction">;
  const init = { signal, cache: "no-store" as const };
  const result = await request<ApiResult<Progress>>(
    "/api/maintenance/updates/progress", init,
    () => request<ApiResult<Progress>>("/api/maintenance/updates/status", init),
  );
  if (!result.success) throw new Error(localizeErrorMessage(result.errorMessage) || "安装升级状态加载失败");
  return result.data;
}

export async function applyPendingUpdate(actionId: string) {
  const result = await request<ApiResult<GatewayPendingUpdateAction>>(
    "/api/maintenance/updates/apply",
    {
      method: "POST",
      body: JSON.stringify({ actionId }),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "执行升级失败",
    );
  return result.data;
}

export async function loadSupportSnapshot() {
  const result = await request<ApiResult<GatewaySupportSnapshot>>(
    "/api/maintenance/support/snapshot",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "售后快照生成失败",
    );
  return result.data;
}

export async function uploadUpdatePackage(file: File, onProgress?: (progress: FileUploadProgress) => void, onTransferred?: () => void) {
  let response: { status: number; responseText: string };
  try {
    response = await sendMultipartFile('/api/maintenance/updates/packages', file, onProgress, onTransferred);
  } catch (error) {
    if (isAbortError(error)) throw error;
    throw new Error(
      localizeErrorMessage(
        error instanceof Error ? error.message : undefined,
      ) || "升级包上传失败",
    );
  }

  let result: ApiResult<GatewayUpdatePackageRecord> | undefined;
  try { result = JSON.parse(response.responseText) } catch { /* A proxy may return a non-JSON error. */ }
  if (response.status < 200 || response.status >= 300 || !result?.success) {
    throw new Error(
      localizeErrorMessage(result?.errorMessage) ||
        `升级包上传失败（HTTP ${response.status}）`,
    );
  }
  return result.data;
}

export async function prepareUpdatePackage(packageId: string) {
  const result = await request<ApiResult<GatewayPrepareUpdateResult>>(
    `/api/maintenance/updates/packages/${encodeURIComponent(packageId)}/prepare`,
    {
      method: "POST",
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "离线升级准备失败",
    );
  return result.data;
}

export async function prepareUpdateRollback(rollbackId: string) {
  const result = await request<ApiResult<GatewayPrepareUpdateResult>>(
    `/api/maintenance/updates/rollback/${encodeURIComponent(rollbackId)}/prepare`,
    {
      method: "POST",
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "版本回滚准备失败",
    );
  return result.data;
}

export async function loadWatchdogStatus() {
  const result = await request<ApiResult<GatewayWatchdogStatus>>(
    "/api/maintenance/watchdog/status",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "看门狗状态加载失败",
    );
  return result.data;
}

export async function loadWatchdogConfig() {
  const result = await request<ApiResult<GatewayWatchdogConfig>>(
    "/api/maintenance/watchdog/config",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "看门狗配置加载失败",
    );
  return result.data;
}

export async function saveWatchdogConfig(options: GatewayWatchdogConfig) {
  const result = await request<ApiResult<GatewayWatchdogConfig>>(
    "/api/maintenance/watchdog/config",
    {
      method: "PUT",
      body: JSON.stringify(options),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "看门狗配置保存失败",
    );
  return result.data;
}

export async function loadDeviceTemplates() {
  const result = await request<ApiResult<GatewayDeviceTemplateSummary[]>>(
    "/api/commercial/device-templates",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) ||
        "Device templates failed to load",
    );
  return result.data;
}

export async function applyDeviceTemplate(
  templateId: string,
  payload: GatewayDeviceTemplateApplyRequest,
) {
  const result = await request<ApiResult<GatewayDeviceTemplateApplyResult>>(
    `/api/commercial/device-templates/${encodeURIComponent(templateId)}/apply`,
    {
      method: "POST",
      body: JSON.stringify(payload),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) ||
        "Device template apply failed",
    );
  return result.data;
}

export async function exportTagsCsv(channelId = "", deviceId = "") {
  const parameters = new URLSearchParams();
  if (channelId) parameters.set("channelId", channelId);
  if (deviceId) parameters.set("deviceId", deviceId);
  const suffix = parameters.size ? `?${parameters.toString()}` : "";
  let response: Response;
  try {
    response = await fetch(`/api/commercial/tags/export${suffix}`, {
      credentials: "include",
      headers: { Accept: "text/csv" },
    });
  } catch (error) {
    if (isAbortError(error)) throw error;
    throw new Error(
      localizeErrorMessage(
        error instanceof Error ? error.message : undefined,
      ) || "Tag export failed",
    );
  }
  if (!response.ok)
    throw new Error(`Tag export failed (HTTP ${response.status})`);
  return await response.blob();
}

export async function importTagsCsv(
  csv: string,
  channelId = "",
  deviceId = "",
) {
  const parameters = new URLSearchParams();
  if (channelId) parameters.set("channelId", channelId);
  if (deviceId) parameters.set("deviceId", deviceId);
  const suffix = parameters.size ? `?${parameters.toString()}` : "";
  const result = await request<ApiResult<GatewayTagImportResult>>(
    `/api/commercial/tags/import${suffix}`,
    {
      method: "POST",
      headers: { "Content-Type": "text/csv" },
      body: csv,
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "Tag import failed",
    );
  return result.data;
}

export async function exportProjectBackup() {
  let response: Response;
  try {
    response = await fetch("/api/commercial/project/backup", {
      credentials: "include",
      headers: { Accept: "application/x-protobuf" },
    });
  } catch (error) {
    if (isAbortError(error)) throw error;
    throw new Error(
      localizeErrorMessage(
        error instanceof Error ? error.message : undefined,
      ) || "Project backup failed",
    );
  }
  if (!response.ok)
    throw new Error(`Project backup failed (HTTP ${response.status})`);
  return await response.blob();
}

export async function restoreProjectBackup(file: Blob) {
  const result = await request<
    ApiResult<{
      backupId: string;
      projectId: string;
      projectName: string;
      deviceCount: number;
      tagCount: number;
    }>
  >("/api/commercial/project/restore", {
    method: "POST",
    headers: { "Content-Type": "application/x-protobuf" },
    body: file,
  });
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "Project restore failed",
    );
  return result.data;
}

export async function loadCompatibilityMatrix() {
  const result = await request<ApiResult<GatewayCompatibilityMatrix>>(
    "/api/commercial/compatibility",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) ||
        "Compatibility matrix failed to load",
    );
  return result.data;
}

export interface GatewayDriverSigningInfo { assemblySha256: string; payloadBase64: string; trustedPublicKeyPem: string }
export async function prepareDriverSigning(driverId: string) {
  const result = await request<ApiResult<GatewayDriverSigningInfo>>(`/api/commercial/drivers/${encodeURIComponent(driverId)}/signing`);
  if (!result.success) throw new Error(localizeErrorMessage(result.errorMessage) || '驱动签名失败');
  return result.data;
}
export async function saveDriverTrustPolicy(requireSignature: boolean) {
  const result = await request<ApiResult<GatewaySecuritySummary['protocolDrivers']>>('/api/security/driver-trust', {
    method: 'PUT', body: JSON.stringify({ requireSignature }),
  });
  if (!result.success) throw new Error(localizeErrorMessage(result.errorMessage) || '驱动验签策略保存失败');
  return result.data;
}
export async function applyDriverSignature(driverId: string, data: { assemblySha256: string; publicKeyPem: string; signature: string; signer: string }) {
  const result = await request<ApiResult<boolean>>(`/api/commercial/drivers/${encodeURIComponent(driverId)}/signing`, { method: 'POST', body: JSON.stringify(data) });
  if (!result.success) throw new Error(localizeErrorMessage(result.errorMessage) || '驱动签名失败');
  return result.data;
}

export async function loadProtocolDrivers() {
  const result = await request<ApiResult<GatewayProtocolDriverInfo[]>>(
    "/api/commercial/drivers",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) ||
        "Protocol driver status failed to load",
    );
  return result.data;
}

function buildAuditLogParams(query: GatewayAuditLogQuery = {}) {
  const params = new URLSearchParams();
  if (query.limit) params.set("limit", String(query.limit));
  if (query.offset) params.set("offset", String(query.offset));
  if (query.target) params.set("target", query.target);
  if (query.outcome) params.set("outcome", query.outcome);
  if (query.username) params.set("username", query.username);
  if (query.from) params.set("from", query.from);
  if (query.to) params.set("to", query.to);
  return params;
}

export async function loadTagSnapshots(
  query: Partial<
    Pick<
      TagValueSnapshot,
      | "channelId"
      | "channelName"
      | "deviceId"
      | "deviceName"
      | "groupId"
      | "groupName"
      | "tagId"
      | "tagName"
    >
  > = {},
) {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(query)) {
    if (value) params.set(key, value);
  }

  const suffix = params.toString() ? `?${params.toString()}` : "";
  const result = await request<ApiResult<TagValueSnapshot[]>>(
    `/api/config/status/tags${suffix}`,
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "标签实时值加载失败",
    );
  result.data.forEach(decodeTagSnapshot);
  return result.data;
}

export async function saveProject(project: ProjectConfig) {
  const result = await request<ApiResult<ProjectConfig>>(
    "/api/config/project",
    {
      method: "PUT",
      body: JSON.stringify(project),
    },
  );
  if (!result.success)
    throw new Error(localizeErrorMessage(result.errorMessage) || "保存失败");
  return result.data;
}

export async function loadDevices() {
  const result = await request<ApiResult<DeviceConfig[]>>(
    "/api/config/devices",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "设备加载失败",
    );
  return result.data;
}

export async function loadChannels() {
  const result = await request<ApiResult<ChannelConfig[]>>(
    "/api/config/channels",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "通道加载失败",
    );
  return result.data;
}

export async function createChannel(channel: ChannelConfig) {
  const result = await request<ApiResult<ChannelConfig>>(
    "/api/config/channels",
    {
      method: "POST",
      body: JSON.stringify(channel),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "通道新增失败",
    );
  return result.data;
}

export async function updateChannel(channelId: string, channel: ChannelConfig) {
  const result = await request<ApiResult<ChannelConfig>>(
    `/api/config/channels/${encodeURIComponent(channelId)}`,
    {
      method: "PUT",
      body: JSON.stringify(channel),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "通道更新失败",
    );
  return result.data;
}

export async function deleteChannel(channelId: string) {
  const result = await request<ApiResult<ChannelConfig>>(
    `/api/config/channels/${encodeURIComponent(channelId)}`,
    {
      method: "DELETE",
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "通道删除失败",
    );
  return result.data;
}

export async function createDevice(device: DeviceConfig) {
  const result = await request<ApiResult<DeviceConfig>>("/api/config/devices", {
    method: "POST",
    body: JSON.stringify(device),
  });
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "设备新增失败",
    );
  return result.data;
}

export async function updateDevice(deviceId: string, device: DeviceConfig) {
  const result = await request<ApiResult<DeviceConfig>>(
    `/api/config/devices/${encodeURIComponent(deviceId)}`,
    {
      method: "PUT",
      body: JSON.stringify(device),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "设备更新失败",
    );
  return result.data;
}

export async function deleteDevice(deviceId: string) {
  const result = await request<ApiResult<DeviceConfig>>(
    `/api/config/devices/${encodeURIComponent(deviceId)}`,
    {
      method: "DELETE",
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "设备删除失败",
    );
  return result.data;
}

export async function createGroup(deviceId: string, group: GroupConfig) {
  const result = await request<ApiResult<GroupConfig>>(
    `/api/config/devices/${encodeURIComponent(deviceId)}/groups`,
    {
      method: "POST",
      body: JSON.stringify(group),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "分组新增失败",
    );
  return result.data;
}

export async function updateGroup(groupId: string, group: GroupConfig) {
  const result = await request<ApiResult<GroupConfig>>(
    `/api/config/groups/${encodeURIComponent(groupId)}`,
    {
      method: "PUT",
      body: JSON.stringify(group),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "分组更新失败",
    );
  return result.data;
}

export async function deleteGroup(groupId: string) {
  const result = await request<ApiResult<GroupConfig>>(
    `/api/config/groups/${encodeURIComponent(groupId)}`,
    {
      method: "DELETE",
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "分组删除失败",
    );
  return result.data;
}

export async function createDeviceTag(deviceId: string, tag: TagConfig) {
  const result = await request<ApiResult<TagConfig>>(
    `/api/config/devices/${encodeURIComponent(deviceId)}/tags`,
    {
      method: "POST",
      body: JSON.stringify(tag),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "标签新增失败",
    );
  return result.data;
}

export async function createGroupTag(groupId: string, tag: TagConfig) {
  const result = await request<ApiResult<TagConfig>>(
    `/api/config/groups/${encodeURIComponent(groupId)}/tags`,
    {
      method: "POST",
      body: JSON.stringify(tag),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "标签新增失败",
    );
  return result.data;
}

export async function updateTag(tagId: string, tag: TagConfig) {
  const result = await request<ApiResult<TagConfig>>(
    `/api/config/tags/${encodeURIComponent(tagId)}`,
    {
      method: "PUT",
      body: JSON.stringify(tag),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "标签更新失败",
    );
  return result.data;
}

export async function deleteTag(tagId: string) {
  const result = await request<ApiResult<TagConfig>>(
    `/api/config/tags/${encodeURIComponent(tagId)}`,
    {
      method: "DELETE",
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "标签删除失败",
    );
  return result.data;
}

export async function writeTag(command: WriteTagCommand, headers?: Record<string,string>) {
  const result = await request<ApiResult<WriteTagResult>>(
    "/api/config/tags/write",
    {
      headers: { 'Content-Type':'application/json', ...headers },
      method: "POST",
      body: JSON.stringify(command),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "标签写入失败",
    );
  return result.data;
}

export async function saveMqtt(options: Record<string, unknown>) {
  const result = await request<ApiResult<Record<string, unknown>>>(
    "/api/config/mqtt",
    {
      method: "PUT",
      body: JSON.stringify(options),
    },
  );
  if (!result.success)
    throw new Error(localizeErrorMessage(result.errorMessage) || "保存失败");
  return result.data;
}

export async function saveMessageLanguage(locale: 'zh-CN' | 'en-US') {
  const result = await request<ApiResult<{ locale: string }>>('/api/preferences/message-language', {
    method: 'PUT', body: JSON.stringify({ locale }), signal: AbortSignal.timeout(10000)
  });
  if (!result.success) throw new Error(result.errorMessage || 'MQTT 发布语言保存失败');
  return result.data;
}

export async function saveOpcUa(options: OpcUaServerConfig) {
  const result = await request<ApiResult<OpcUaServerConfig>>(
    "/api/config/opcua",
    {
      method: "PUT",
      body: JSON.stringify(options),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) ||
        "保存 OPC UA Server 配置失败",
    );
  return result.data;
}

export async function loadHistoryConfig() {
  const result = await request<ApiResult<HistoryConfig>>("/api/config/history");
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "历史库配置加载失败",
    );
  return result.data;
}

export async function saveHistory(options: HistoryConfig) {
  const result = await request<ApiResult<HistoryConfig>>(
    "/api/config/history",
    {
      method: "PUT",
      body: JSON.stringify(options),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "历史库配置保存失败",
    );
  return result.data;
}

export async function loadMqttStatus() {
  const result = await request<ApiResult<MqttRuntimeStatus>>(
    "/api/config/status/mqtt",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "MQTT 状态加载失败",
    );
  return result.data;
}

export async function loadOpcUaStatus() {
  const result = await request<ApiResult<OpcUaServerRuntimeStatus>>(
    "/api/config/status/opcua",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "OPC UA Server 状态加载失败",
    );
  return result.data;
}

export async function loadRuleEngineStatus() {
  const result = await request<ApiResult<RuleEngineRuntimeStatus>>(
    "/api/config/rules/status",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "规则引擎状态加载失败",
    );
  return result.data;
}

export async function loadRules() {
  const result =
    await request<ApiResult<EdgeRuleConfig[]>>("/api/config/rules");
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "规则加载失败",
    );
  return result.data;
}

export async function createRule(rule: EdgeRuleConfig) {
  const result = await request<ApiResult<EdgeRuleConfig>>("/api/config/rules", {
    method: "POST",
    body: JSON.stringify(rule),
  });
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "规则新增失败",
    );
  return result.data;
}

export async function updateRule(ruleId: string, rule: EdgeRuleConfig) {
  const result = await request<ApiResult<EdgeRuleConfig>>(
    `/api/config/rules/${encodeURIComponent(ruleId)}`,
    {
      method: "PUT",
      body: JSON.stringify(rule),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "规则更新失败",
    );
  return result.data;
}

export async function deleteRule(ruleId: string) {
  const result = await request<ApiResult<EdgeRuleConfig>>(
    `/api/config/rules/${encodeURIComponent(ruleId)}`,
    {
      method: "DELETE",
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "规则删除失败",
    );
  return result.data;
}

export async function loadFlowRuleEngineStatus() {
  const result = await request<ApiResult<RuleEngineRuntimeStatus>>(
    "/api/config/flow-rules/status",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "规则引擎状态加载失败",
    );
  return result.data;
}

export async function loadFlowRules() {
  const result = await request<ApiResult<FlowRuleDefinition[]>>(
    "/api/config/flow-rules",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "规则引擎加载失败",
    );
  return result.data;
}

export async function createFlowRule(rule: FlowRuleDefinition) {
  const result = await request<ApiResult<FlowRuleDefinition>>(
    "/api/config/flow-rules",
    {
      method: "POST",
      body: JSON.stringify(rule),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "规则引擎新增失败",
    );
  return result.data;
}

export async function updateFlowRule(ruleId: string, rule: FlowRuleDefinition) {
  const result = await request<ApiResult<FlowRuleDefinition>>(
    `/api/config/flow-rules/${encodeURIComponent(ruleId)}`,
    {
      method: "PUT",
      body: JSON.stringify(rule),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "规则引擎更新失败",
    );
  return result.data;
}

export async function deleteFlowRule(ruleId: string) {
  const result = await request<ApiResult<FlowRuleDefinition>>(
    `/api/config/flow-rules/${encodeURIComponent(ruleId)}`,
    {
      method: "DELETE",
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "规则引擎删除失败",
    );
  return result.data;
}

export type AlarmProcessingStatus = 'AutoMonitoring' | 'AutoClosed' | 'Recorded' | 'Pending' | 'Acknowledged' | 'Handled'
export interface AlarmOperatorRecord { operator: string; timestampUtc: string; note: string }
export interface AlarmHistoryRow {
  eventId: string;
  timestamp: string;
  channelName: string;
  deviceName: string;
  groupName: string;
  tagName: string;
  tagId: string;
  source: string;
  ruleName: string;
  eventType: string;
  previousState: string;
  state: string;
  value: number | null;
  threshold: number | null;
  message: string;
  deliveryStatus: string;
  alarmStatus?: 'Active' | 'Recovered' | 'Occurred' | 'Unknown'
  canProcess?: boolean
  processingStatus?: AlarmProcessingStatus | null
  recoveredAtUtc?: string | null
  recoveryValue?: number | null
  recoveryObservedAfterRestart?: boolean
  acknowledged?: AlarmOperatorRecord | null
  handled?: AlarmOperatorRecord | null
}

export type HistoryOptionLevel = 'channel' | 'device' | 'group' | 'tag'
export interface AlarmHistoryQuery extends HistoryRecordFilters {
  eventId?: string
  from?: string
  to?: string
  snapshot?: number
  processingStatus?: AlarmProcessingStatus
}
export interface AlarmHistoryPage {
  queriedAtUtc?: string
  total: number
  items: AlarmHistoryRow[]
  snapshot: number
}
export interface HistoryRecordOption { id: string; name: string; path?: string | null }
export interface HistoryRecordFilters {
  channelId?: string
  deviceId?: string
  groupId?: string
  tagId?: string
}
export interface HistoryRecordsQuery extends HistoryRecordFilters {
  from: string
  to: string
  quality?: string
  page: number
  pageSize: number
  snapshot?: string
}
export interface HistoryRecord {
  timestamp: string
  path: string
  valueText?: string | null
  rawValueText?: string | null
  quality?: string
  dataType?: string
  unit?: string
  errorMessage?: string
  edgeProcessingType?: string
  details?: Record<string, unknown>
}
export interface HistoryRecordsPage {
  items: HistoryRecord[]
  page: number
  pageSize: number
  total: number
  snapshot: string
  exportToken?: string
}
function historyParams(params: object) {
  const search = new URLSearchParams()
  for (const [key, value] of Object.entries(params)) {
    // An explicitly empty groupId selects device-level tags.
    if (value != null) search.set(key, String(value))
  }
  return search
}
export async function loadHistoryRecordOptions(level: HistoryOptionLevel, filters: HistoryRecordFilters, search: string, language: string, signal: AbortSignal) {
  const response = await request<ApiResult<HistoryRecordOption[]>>(
    '/api/config/history/options?' + historyParams({ ...filters, level, search }),
    { signal, headers: { 'Accept-Language': language }, cache: 'no-store' }
  )
  if (!response.success) throw new Error(response.errorMessage || '读取点位候选失败')
  return response.data
}
export async function queryHistoryRecords(query: HistoryRecordsQuery, language: string, signal: AbortSignal) {
  const response = await request<ApiResult<HistoryRecordsPage>>(
    '/api/config/history/records?' + historyParams(query),
    { signal, headers: { 'Accept-Language': language }, cache: 'no-store' }
  )
  if (!response.success) throw new Error(response.errorMessage || '历史查询失败')
  return response.data
}
export async function exportHistoryPage(token: string, language: string, signal: AbortSignal) {
  const response = await fetch('/api/config/history/export?' + historyParams({ token, timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone }), {
    credentials: 'include', cache: 'no-store', signal, headers: { 'Accept-Language': language }
  })
  if (!response.ok) {
    const body = await response.json().catch(() => undefined)
    throw new HttpRequestError(response.status, body?.errorMessage || '导出本页失败', body?.errorCode)
  }
  return response.blob()
}

export async function loadAlarmHistoryPage(page: number, pageSize: number, filters: AlarmHistoryQuery, language: string, signal?: AbortSignal) {
  const result = await request<ApiResult<AlarmHistoryPage>>(
    '/api/config/history/alarms?' + historyParams({ ...filters, page, pageSize }),
    { signal, cache: 'no-store', headers: { 'Accept-Language': language } },
  );
  if (!result.success)
    throw new Error(localizeErrorMessage(result.errorMessage) || "读取报警记录失败");
  return result.data;
}

export async function recordAlarmOperatorAction(eventId: string, action: 'acknowledge' | 'handle', note: string, language: string) {
  const result = await request<ApiResult<void>>(
    '/api/history/alarms/' + encodeURIComponent(eventId) + '/' + action,
    { method: 'POST', body: JSON.stringify({ note }), headers: { 'Content-Type': 'application/json', 'Accept-Language': language } }
  )
  if (!result.success) throw new Error(result.errorMessage || '保存报警记录失败')
}

export async function loadAlarmHistoryOptions(level: HistoryOptionLevel, filters: HistoryRecordFilters, search: string, language: string, signal: AbortSignal) {
  const result = await request<ApiResult<HistoryRecordOption[]>>(
    '/api/config/history/alarms/options?' + historyParams({ ...filters, level, search }),
    { signal, cache: 'no-store', headers: { 'Accept-Language': language } }
  )
  if (!result.success) throw new Error(result.errorMessage || '读取报警筛选项失败')
  return result.data
}

export async function exportAlarmHistory(filters: AlarmHistoryQuery, page: number, pageSize: number, language: string, signal: AbortSignal) {
  const response = await fetch('/api/config/history/alarms/export?' + historyParams({ ...filters, page, pageSize, timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone }), {
    credentials: 'include', cache: 'no-store', signal, headers: { 'Accept-Language': language }
  })
  if (!response.ok) {
    const body = await response.json().catch(() => undefined)
    throw new HttpRequestError(response.status, body?.errorMessage || '导出报警记录失败', body?.errorCode)
  }
  return response.blob()
}

export async function loadHistoryStatus() {
  const result = await request<ApiResult<HistoryRuntimeStatus>>(
    "/api/config/status/history",
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "历史库状态加载失败",
    );
  return result.data;
}

export async function saveStorageHealth(options: StorageHealthConfig) {
  const result = await request<ApiResult<StorageHealthConfig>>(
    "/api/config/storage-health",
    {
      method: "PUT",
      body: JSON.stringify(options),
    },
  );
  if (!result.success)
    throw new Error(
      localizeErrorMessage(result.errorMessage) || "历史库健康配置保存失败",
    );
  return result.data;
}

function localizeErrorMessage(message: string | undefined): string {
  const text = (message ?? "").trim();
  if (!text) return "";
  const known: Record<string, string> = {
    "Current user is not allowed to manage users.":
      "当前用户没有人员管理权限。",
    "Current user is not allowed to view role permissions.":
      "当前用户没有查看角色权限的权限。",
    "Current user is not allowed to manage roles.":
      "当前用户没有角色管理权限。",
    "Username is required.": "请输入账号。",
    "Password is required when creating a new user.":
      "新增人员时必须填写密码。",
    "Current password is incorrect.": "当前密码不正确。",
    "Current login account is invalid.": "当前登录账号无效。",
    "Please enter current password.": "请输入当前密码。",
    "Please enter new password.": "请输入新密码。",
    "当前用户没有重置人员密码权限。": "当前用户没有重置人员密码权限。",
    "Selected role does not exist.": "选择的角色不存在。",
    "Selected role is disabled.": "选择的角色已停用。",
    "System roles cannot be disabled.": "系统角色不能停用。",
    "System roles cannot be deleted.": "系统角色不能删除。",
    "This role is still assigned to users and cannot be deleted.":
      "该角色仍有关联人员，不能删除。",
    "Role name must start with a letter and contain only letters, numbers, underscores or hyphens.":
      "角色编码需以字母开头，仅支持字母、数字、下划线和短横线。",
    "未登录或会话已过期。": "登录已过期，请重新登录",
    "当前接口要求通过 HTTPS/TLS 访问。": "当前接口要求通过 HTTPS/TLS 访问。",
    "当前用户没有查看工业安全配置的权限。":
      "当前用户没有查看工业安全配置的权限。",
    "当前用户没有查看证书状态的权限。": "当前用户没有查看证书状态的权限。",
    "Not signed in or session expired.": "登录已过期，请重新登录。",
    "Current user is not allowed to write gateway configuration.":
      "当前用户没有修改网关配置权限。",
    "Tag was not found.": "标签不存在。",
    "Write timed out.": "标签写入超时。",
    "Write value is required.": "请输入写入值。",
    "Value is empty.": "值不能为空。",
    "Value must be true/false or 1/0.": "布尔值只能填写 true/false 或 1/0。",
    "Value must be an Int16 number.": "写入值必须是 Int16 数字。",
    "Value must be a UInt16 number.": "写入值必须是 UInt16 数字。",
    "Value must be an Int32 number.": "写入值必须是 Int32 数字。",
    "Value must be a UInt32 number.": "写入值必须是 UInt32 数字。",
    "Value must be an Int64 number.": "写入值必须是 Int64 数字。",
    "Value must be a UInt64 number.": "写入值必须是 UInt64 数字。",
    "Value must be a finite Float number.": "写入值必须是有效的 Float 数字。",
    "Value must be a finite Double number.": "写入值必须是有效的 Double 数字。",
    "Runtime service is not available.": "运行服务不可用。",
    "Email SMTP host is empty.": "邮件 SMTP 主机不能为空。",
    "Email sender is empty.": "邮件发件人不能为空。",
    "Email recipient is empty.": "邮件收件人不能为空。",
    "Webhook URL is empty.": "Webhook 地址不能为空。",
    "Transform expression did not return a numeric value.":
      "转换表达式没有返回数值。",
    "Failed to fetch": "网络请求失败，请检查后端服务。",
    "NetworkError when attempting to fetch resource.":
      "网络请求失败，请检查后端服务。",
  };
  if (known[text]) return known[text];

  const writeCount =
    /^Write value count exceeds tag ElementCount\. Count: (\d+), ElementCount: (\d+)\.$/.exec(
      text,
    );
  if (writeCount)
    return `写入值数量超过标签元素数量（当前 ${writeCount[1]}，最大 ${writeCount[2]}）。`;

  const invalidArrayItem = /^Invalid array item at index (\d+): (.+)$/.exec(
    text,
  );
  if (invalidArrayItem)
    return `第 ${invalidArrayItem[1]} 项数组值无效：${localizeErrorMessage(invalidArrayItem[2]) || invalidArrayItem[2]}`;

  const unsupportedWriteType = /^Unsupported write data type: (.+)\.$/.exec(
    text,
  );
  if (unsupportedWriteType)
    return `不支持写入的数据类型：${unsupportedWriteType[1]}。`;

  const flowRuleMissing = /^Flow rule was not found: (.+)$/.exec(text);
  if (flowRuleMissing) return `规则引擎不存在：${flowRuleMissing[1]}`;

  const emptyConfiguration = /^(.+) configuration cannot be empty\.$/.exec(
    text,
  );
  if (emptyConfiguration) return `${emptyConfiguration[1]} 配置不能为空。`;

  const webhookHttp = /^Webhook returned HTTP (.+)$/.exec(text);
  if (webhookHttp) return `Webhook 返回 HTTP ${webhookHttp[1]}。`;

  const invalidWebhookHeader = /^Invalid webhook header: (.+)$/.exec(text);
  if (invalidWebhookHeader)
    return `Webhook 请求头无效：${invalidWebhookHeader[1]}。`;

  return text;
}

function isAbortError(error: unknown) {
  return error instanceof DOMException && error.name === "AbortError";
}
