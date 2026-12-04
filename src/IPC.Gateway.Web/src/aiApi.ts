import { HttpRequestError, request, SessionExpiredError, type ApiResult } from './api'
import { locale } from './i18n'
import type { TrendSample } from './components/history/historyTrendApi'

export type AiScope = 'local' | 'cloud'

export interface AiCapabilities {
  stream: boolean
  tools: boolean
  json: boolean
  vision: boolean
  thinking?: boolean
}

export interface AiPreset {
  id: string
  name: string
  endpoint: string
  protocol: string
  scope: AiScope
  authType: string
  category?: string
  capabilities: AiCapabilities
}

export interface AiModel {
  id: string
  name: string
  model: string
  scope: AiScope
  capabilities: AiCapabilities
  thinking?: boolean
  webSearch?: boolean
  plugins?: AiMatchedPlugin[]
}

export interface AiMatchedPlugin {
  id: string
  name: string
  format: string
}

export interface AiInstalledPlugin extends AiMatchedPlugin {
  version: string
  runtime: string
  enabled: boolean
  toolCalling: 'native' | 'structured' | 'either'
  providerPresets?: string[]
  protocols?: string[]
}

export interface AiMcpCatalogEntry {
  id: string
  name: string
  version: string
  description: string
  sourceUrl: string
  installed: boolean
  enabled?: boolean
}

export interface AiMcpTool {
  name: string
  description: string
  readOnly: boolean
}

export interface AiMcpServerInput {
  name: string
  endpoint: string
  scope: AiScope
  enabled: boolean
  token?: string
  clearToken?: boolean
  allowedTools: string[]
}

export interface AiMcpServer extends Omit<AiMcpServerInput, 'token' | 'clearToken'> {
  id: string
  hasToken: boolean
  tools: AiMcpTool[]
}

export interface AiMcpConfiguration {
  catalog: AiMcpCatalogEntry[]
  servers: AiMcpServer[]
}

export interface AiPluginProbe {
  native: boolean
  structured: boolean
  verified?: boolean
}

export interface AiProvider extends AiModel {
  presetId: string
  protocol: string
  endpoint: string
  proxyUrl?: string
  authType: string
  enabled: boolean
  timeoutSeconds: number
  options: Record<string, string>
  hasSecret?: boolean
  secret?: string
  clearSecret?: boolean
}

export interface AiPolicy {
  enabled: boolean
  allowGeneralChat?: boolean
  networkMode: AiScope
  diagnosisModelId?: string | null
  diagnosisFallbackId?: string | null
  alarmModelId?: string | null
  alarmFallbackId?: string | null
  autoAlarmSummary: boolean
  concurrency: number
  maxRequestsPerMinute: number
  maxHistoryMinutes: number
}

export interface AiConfig {
  revision: string | number
  policy: AiPolicy
  providers: AiProvider[]
}

export interface AiAvailability {
  enabled: boolean
  networkMode: AiScope
  diagnosisAvailable: boolean
  vision: boolean
  knowledge: boolean
  structured?: boolean
  thinking?: boolean
  defaultScope?: AiScope
  alarmAvailable?: boolean
  alarmScope?: AiScope
  alarmVision?: boolean
  alarmStructured?: boolean
  alarmThinking?: boolean
  webSearch?: boolean
  alarmWebSearch?: boolean
  defaultModelId?: string | null
  alarmModelId?: string | null
  models?: AiModel[]
}

export interface AiEvidence {
  kind: string
  reference?: string
  title: string
  sourceId: string
  timestamp?: string
  path?: string
  channelId?: string
  deviceId?: string
  groupId?: string
  tagId?: string
}

export interface AiMessage {
  role: 'user' | 'assistant'
  text: string
  evidence?: AiEvidence[]
  operations?: AiOperation[]
  attachments?: AiFileAttachment[]
  clarification?: AiClarification
}

export interface AiClarification {
  id: string
  question: string
  choices: string[]
  status: 'pending' | 'answered' | 'canceled'
  createdAt: string
  needsAttachment?: string | null
  attachmentKind?: 'image' | 'table' | null
}

export interface AiFileAttachment {
  id: string
  fileName: string
  format: string
  mimeType: string
  status: 'queued' | 'running' | 'ready' | 'failed' | 'expired'
  sizeBytes?: number
  error?: string
  expiresAt: string
  hasPreview: boolean
}

export interface AiFilePreview {
  from: string
  to: string
  lines: { key: string; name: string; path: string; unit: string; color: string; samples: TrendSample[] }[]
}

export type AiOperationStatus = 'ready' | 'running' | 'succeeded' | 'failed' | 'unknown' | 'expired' | 'superseded'

export interface AiOperation {
  id: string
  kind: string
  title: string
  summary: string
  target?: string
  mode: 'execute' | 'view' | 'draft'
  status: AiOperationStatus
  view?: string
  expiresAt: string
  details: { label: string; before?: unknown; after?: unknown }[]
  data?: unknown
  result?: unknown
  replacesId?: string
  requiresConnectionString?: boolean
  connectionCredentialFields?: ('userName' | 'password')[]
  sqlServerTrustCertificate?: boolean
}

export interface AiSession {
  id: string
  title: string
  updatedAt: string
  scope?: AiScope
  pendingClarificationId?: string | null
}

export interface AiContext {
  title: string
  deviceId?: string
  tagIds?: string[]
  alarmId?: string
  from?: string
  to?: string
}

export interface AiImage {
  mediaType: string
  base64: string
}

export interface AiTableInput {
  fileName: string
  base64: string
}

export interface AiTableToolHint {
  message: string
  tool: string
  downloadUrl?: string
  docsUrl?: string
  transport?: string
  canConfigure?: boolean
}

export interface AiDocument {
  id: string
  title: string
  updatedAt: string
  chunkCount?: number
  length?: number
}

export interface AiUsage {
  provider: string
  model: string
  at: string
  elapsedMs: number
  inputTokens?: number
  outputTokens?: number
  status: string
}

interface AiChatRequest extends Omit<AiContext, 'title'> {
  sessionId?: string
  providerId?: string
  clarificationId?: string
  text: string
  useKnowledge?: boolean
  structured?: boolean
  deepThinking?: boolean
  webSearch?: boolean
  timeZone?: string
  image?: AiImage
  table?: AiTableInput
}

interface AiEvents {
  session: AiSession
  'user-message': { content: string }
  evidence: { items: AiEvidence[] }
  operation: AiOperation
  attachment: AiFileAttachment
  clarification: AiClarification
  tableToolRequired: AiTableToolHint
  delta: { text: string }
  reasoning: { text: string; truncated?: boolean }
  progress: AiProgress
  done: { model?: string; inputTokens?: number; outputTokens?: number; answeredClarificationId?: string }
  error: { message: string; code?: string }
}

export interface AiProgress {
  stage: 'model' | 'tool' | 'table' | 'search-answer'
  tool?: string
}

async function aiRequest<T>(path: string, method = 'GET', body?: unknown, signal?: AbortSignal) {
  const result = await request<ApiResult<T>>('/api/ai' + path, {
    method, signal, cache: 'no-store', headers: { 'Accept-Language': locale.value },
    body: body === undefined ? undefined : JSON.stringify(body)
  })
  if (!result.success) throw new Error(result.errorMessage || '请求失败')
  return result.data
}

function normalizeAiConfig(config: AiConfig): AiConfig {
  return { ...config, policy: { ...config.policy, allowGeneralChat: config.policy.allowGeneralChat === true } }
}

export const loadAiConfig = (signal?: AbortSignal) => aiRequest<AiConfig>('/config', 'GET', undefined, signal).then(normalizeAiConfig)
export const saveAiConfig = (body: AiConfig) => aiRequest<AiConfig>('/config', 'PUT', body).then(normalizeAiConfig)
export const loadAiPresets = (signal?: AbortSignal) => aiRequest<AiPreset[]>('/presets', 'GET', undefined, signal)
export const loadAiAvailability = (signal?: AbortSignal) => aiRequest<AiAvailability>('/available', 'GET', undefined, signal)
export const loadAiPlugins = (signal?: AbortSignal) => aiRequest<AiInstalledPlugin[]>('/plugins', 'GET', undefined, signal)
export const loadAiMcp = (signal?: AbortSignal) => aiRequest<AiMcpConfiguration>('/mcp', 'GET', undefined, signal)
export const installAiMcp = (id: string, signal?: AbortSignal) =>
  aiRequest<AiMcpCatalogEntry[]>('/mcp/install', 'POST', { id }, signal)
export const setAiManagedMcpEnabled = (id: string, enabled: boolean, signal?: AbortSignal) =>
  aiRequest<AiMcpCatalogEntry[]>(`/mcp/managed/${encodeURIComponent(id)}/enabled`, 'PUT', { enabled }, signal)
export async function importAiMcp(file: File, sha256: string, signal?: AbortSignal) {
  const body = new FormData()
  body.set('file', file)
  body.set('sha256', sha256)
  const result = await request<ApiResult<AiMcpCatalogEntry[]>>('/api/ai/mcp/import', {
    method: 'POST', body, signal, cache: 'no-store', headers: { 'Accept-Language': locale.value }
  })
  if (!result.success) throw new Error(result.errorMessage || '请求失败')
  return result.data
}
const mcpServerPath = (id: string) => `/mcp/servers/${encodeURIComponent(id)}`
export const saveAiMcpServer = (id: string, body: AiMcpServerInput, signal?: AbortSignal) =>
  aiRequest<AiMcpServer>(mcpServerPath(id), 'PUT', body, signal)
export const discoverAiMcpServer = (id: string, signal?: AbortSignal) =>
  aiRequest<AiMcpServer>(mcpServerPath(id) + '/test', 'POST', {}, signal)
export const deleteAiMcpServer = (id: string, signal?: AbortSignal) =>
  aiRequest<void>(mcpServerPath(id), 'DELETE', undefined, signal)
export const downloadAiPlugin = (url: string, sha256: string, signal?: AbortSignal) =>
  aiRequest<AiInstalledPlugin>('/plugins/download', 'POST', { url, sha256 }, signal)
export async function uploadAiPlugin(file: File, sha256: string, signal?: AbortSignal) {
  const body = new FormData()
  body.set('file', file)
  body.set('sha256', sha256)
  const result = await request<ApiResult<AiInstalledPlugin>>('/api/ai/plugins/upload', {
    method: 'POST', body, signal, cache: 'no-store', headers: { 'Accept-Language': locale.value }
  })
  if (!result.success) throw new Error(result.errorMessage || '请求失败')
  return result.data
}
export const setAiPluginEnabled = (id: string, enabled: boolean, signal?: AbortSignal) =>
  aiRequest<AiInstalledPlugin>(`/plugins/${encodeURIComponent(id)}/enabled`, 'PUT', { enabled }, signal)
export const probeAiPluginModel = (providerId: string, signal?: AbortSignal) =>
  aiRequest<AiPluginProbe>('/plugins/probe', 'POST', { providerId }, signal)
export const loadAiSessions = (signal?: AbortSignal) => aiRequest<AiSession[]>('/sessions', 'GET', undefined, signal)
export const loadAiSession = (id: string, signal?: AbortSignal) => aiRequest<AiSession & { messages: AiMessage[] }>(`/sessions/${encodeURIComponent(id)}`, 'GET', undefined, signal)
const filePath = (id: string) => '/files/' + encodeURIComponent(id)
export const loadAiFile = (id: string, signal: AbortSignal) => aiRequest<AiFileAttachment>(filePath(id), 'GET', undefined, signal)
export const loadAiFilePreview = (id: string, signal: AbortSignal) => aiRequest<AiFilePreview>(filePath(id) + '/preview', 'GET', undefined, signal)
export async function downloadAiFile(file: AiFileAttachment, signal: AbortSignal) {
  const response = await fetch('/api/ai' + filePath(file.id) + '/download', {
    signal, credentials: 'include', cache: 'no-store', headers: { 'Accept-Language': locale.value }
  })
  if (!response.ok) {
    const error = await response.json().catch(() => undefined)
    if (response.status === 401) throw new SessionExpiredError(error?.errorMessage || '登录已过期，请重新登录')
    throw new HttpRequestError(response.status, error?.errorMessage || '附件下载失败', error?.errorCode)
  }
  if (response.headers.get('Content-Type')?.split(';')[0] !== file.mimeType.split(';')[0])
    throw new Error('下载文件类型与附件不一致。')
  return response.blob()
}
export const deleteAiSession = (id: string) => aiRequest<void>(`/sessions/${encodeURIComponent(id)}`, 'DELETE')
export const cancelAiClarification = (sessionId: string, clarificationId: string, signal?: AbortSignal) =>
  aiRequest<AiClarification>(`/sessions/${encodeURIComponent(sessionId)}/clarifications/${encodeURIComponent(clarificationId)}/cancel`, 'POST', undefined, signal)
export const loadAiOperation = (id: string, signal?: AbortSignal) => aiRequest<AiOperation>(`/operations/${encodeURIComponent(id)}`, 'GET', undefined, signal)
export const executeAiOperation = (id: string, signal?: AbortSignal, body?: { userName?: string; trustServerCertificate?: boolean }) =>
  aiRequest<AiOperation>(`/operations/${encodeURIComponent(id)}/execute`, 'POST', body, signal)
export const loadAiDocuments = (signal?: AbortSignal) => aiRequest<AiDocument[]>('/knowledge', 'GET', undefined, signal)
export const loadAiDocument = (id: string, signal?: AbortSignal) => aiRequest<AiDocument & { text: string }>(`/knowledge/${encodeURIComponent(id)}`, 'GET', undefined, signal)
export const saveAiDocument = (body: { title: string; text: string }, id?: string) => id
  ? aiRequest<AiDocument>(`/knowledge/${encodeURIComponent(id)}`, 'PUT', body)
  : aiRequest<AiDocument>('/knowledge', 'POST', body)
export const deleteAiDocument = (id: string) => aiRequest<void>(`/knowledge/${encodeURIComponent(id)}`, 'DELETE')
export const loadAiUsage = (signal?: AbortSignal) => aiRequest<AiUsage[]>('/usage', 'GET', undefined, signal)
export const loadAiAlarmSummary = (id: string, signal?: AbortSignal) => aiRequest<{
  id: string; text: string; model: string; scope: AiScope; at: string
}>(`/alarm-summaries/${encodeURIComponent(id)}`, 'GET', undefined, signal)
export const testAiProvider = (provider: AiProvider, signal?: AbortSignal) => aiRequest<{
  model: string; elapsedMs: number; capabilities: AiCapabilities; reply: string
}>('/test', 'POST', { provider }, signal)

export async function streamAiChat(
  payload: AiChatRequest,
  handlers: { [K in keyof AiEvents]?: (event: AiEvents[K]) => void },
  signal: AbortSignal
) {
  const response = await fetch('/api/ai/chat/stream', {
    method: 'POST', credentials: 'include', cache: 'no-store', signal,
    headers: { 'Content-Type': 'application/json', Accept: 'text/event-stream', 'Accept-Language': locale.value },
    body: JSON.stringify(payload)
  })
  if (!response.ok) {
    const error = await response.json().catch(() => undefined)
    if (response.status === 401) throw new SessionExpiredError(error?.errorMessage || '登录已过期，请重新登录')
    throw new HttpRequestError(response.status, error?.errorMessage || `HTTP ${response.status}`, error?.errorCode)
  }
  if (!response.body || !response.headers.get('Content-Type')?.includes('text/event-stream')) {
    throw new Error('无法读取助手回复')
  }

  const reader = response.body.pipeThrough(new TextDecoderStream()).getReader()
  let buffer = ''
  let eventName = ''
  let data: string[] = []
  let finished = false
  function processLine(line: string) {
    if (!line) {
      if (eventName && data.length) {
        const name = eventName as keyof AiEvents
        if (name === 'error') {
          const event = JSON.parse(data.join('\n')) as AiEvents['error']
          throw new Error(event.message || '无法读取助手回复')
        }
        if (Object.hasOwn(handlers, name)) handlers[name]?.(JSON.parse(data.join('\n')))
        if (name === 'done') finished = true
      }
      eventName = ''
      data = []
      return
    }
    const split = line.indexOf(':')
    const field = split < 0 ? line : line.slice(0, split)
    const value = split < 0 ? '' : line.slice(split + 1).replace(/^ /, '')
    if (field === 'event') eventName = value
    if (field === 'data') data.push(value)
  }

  try {
    while (!finished) {
      const { value, done } = await reader.read()
      if (done) break
      buffer += value
      let index = buffer.indexOf('\n')
      while (index >= 0 && !finished) {
        processLine(buffer.slice(0, index).replace(/\r$/, ''))
        buffer = buffer.slice(index + 1)
        index = buffer.indexOf('\n')
      }
    }
    if (!finished && !signal.aborted) throw new Error('回复连接已中断')
  } finally {
    await reader.cancel().catch(() => undefined)
    reader.releaseLock()
  }
}
