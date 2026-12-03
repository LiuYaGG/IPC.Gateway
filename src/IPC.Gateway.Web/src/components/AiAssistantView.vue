<template>
  <section class="ai-assistant" :aria-label="tx('智能助手')">
    <a-alert v-if="error" show-icon closable type="error" :message="tx(error)" @close="error = ''" />
    <div class="ai-workspace">
      <aside class="ai-sessions" :aria-label="tx('会话列表')">
        <a-button block type="primary" :disabled="streaming || cancelingClarification" @click="newSession()"><template #icon><PlusOutlined /></template>{{ tx('新建会话') }}</a-button>
        <a-spin :spinning="refreshing">
          <ul v-if="sessions.length">
            <li v-for="session in sessions" :key="session.id" :class="{ selected: session.id === sessionId && tab === 'chat' }">
              <button type="button" class="ai-session-button" :disabled="streaming || cancelingClarification" :aria-current="session.id === sessionId ? 'true' : undefined" @click="openSession(session.id)">
                <span class="ai-session-heading">
                  <strong>{{ session.title || tx('未命名会话') }}</strong>
                  <span v-if="session.pendingClarificationId" class="ai-session-waiting">{{ tx('待回复') }}</span>
                </span>
                <small>{{ formatDateTime(session.updatedAt) }}</small>
              </button>
              <a-popconfirm :title="tx('删除此会话？')" @confirm="removeSession(session.id)">
                <a-button type="text" size="small" danger :title="tx('删除')" :aria-label="tx('删除') + ' ' + session.title" :disabled="streaming || removing || cancelingClarification" @click.stop>
                  <template #icon><DeleteOutlined /></template>
                </a-button>
              </a-popconfirm>
            </li>
          </ul>
          <p v-else class="ai-no-sessions">{{ tx('暂无会话') }}</p>
        </a-spin>
      </aside>
      <a-tabs v-model:active-key="tab" class="ai-main" :animated="false">
        <a-tab-pane key="chat" :tab="tx('对话')">
          <div class="ai-chat">
            <div class="ai-chat-toolbar">
              <a-space wrap>
                <a-select :value="providerId || undefined" :options="models" allow-clear :disabled="refreshing || streaming"
                  :aria-label="tx('选择模型')" :placeholder="tx('使用默认模型')" class="ai-model-select" @change="changeModel" />
                <a-checkbox v-if="availability?.knowledge" v-model:checked="useKnowledge" :disabled="streaming">{{ tx('检索知识库') }}</a-checkbox>
                <a-checkbox v-if="canStructure" v-model:checked="structured" :disabled="streaming">{{ tx('结构化 JSON') }}</a-checkbox>
                <a-tag v-if="cloudModel">{{ tx('云端模型') }}</a-tag>
                <a-popover v-if="matchedPlugins.length" :title="tx('当前模型可用插件')" trigger="click">
                  <template #content>
                    <ul class="ai-model-plugins">
                      <li v-for="plugin in matchedPlugins" :key="plugin.id">
                        {{ plugin.name }} <a-tag>{{ plugin.format.toUpperCase() }}</a-tag>
                      </li>
                    </ul>
                  </template>
                  <a-button size="small">
                    <template #icon><ApiOutlined /></template>{{ tx('工具插件') }} ({{ matchedPlugins.length }})
                  </a-button>
                </a-popover>
              </a-space>
              <a-space wrap>
                <a-button v-if="notificationPermission === 'default'" size="small" @click="emit('enableClarificationNotifications')">
                  <template #icon><BellOutlined /></template>{{ tx('开启提问提醒') }}
                </a-button>
                <a-button size="small" :loading="refreshing" :disabled="streaming" @click="refresh()">{{ tx('刷新') }}</a-button>
              </a-space>
            </div>
            <a-alert v-if="availability && !availability.enabled" type="info" show-icon :message="tx('智能助手尚未启用。')" />
            <a-alert v-else-if="availability && !modelAvailable" type="info" show-icon
              :message="tx(compatibleModels.length ? '请选择可用模型后再发送。' : '当前没有可用模型。请在大模型配置中启用可用模型。')" />
            <div v-if="context" class="ai-context">
              <a-tag :closable="!streaming" @close="context = undefined">{{ tx('诊断上下文') }} · {{ context.title }}</a-tag>
            </div>
            <div class="ai-thread-viewport">
              <div ref="messagesRegion" class="ai-messages" role="log" :aria-label="tx('对话消息')" :aria-busy="streaming || opening"
                @scroll.passive="recordReadingPosition">
                <div ref="messageContent" class="ai-thread-content">
                  <a-empty v-if="!messages.length && !opening" :description="tx('询问运行数据、排查报警、查找功能页面，或准备规则与脚本。')" />
                  <article v-for="(item, index) in messages" :key="index" class="ai-message" :class="[item.role, { 'ai-file-message': item.attachments?.length }]">
                    <div class="ai-message-head">{{ tx(item.role === 'user' ? '你' : '智能助手') }}
                      <a-tag v-if="item.status" :color="item.status === 'failed' ? 'red' : undefined">{{ tx(item.status === 'failed' ? '生成失败' : '已停止') }}</a-tag>
                    </div>
                    <div v-if="streaming && index === messages.length - 1 && item.progress" class="ai-progress" role="status">
                      <a-spin size="small" />
                      <span>{{ progressLabel(item.progress) }}</span>
                    </div>
                    <details v-if="item.reasoning" class="ai-reasoning" :open="item.reasoningOpen" @toggle="toggleReasoning(item, $event)">
                      <summary>{{ tx('模型思考') }}</summary>
                      <div v-follow-reasoning="Boolean(item.reasoningOpen && pageActive && tab === 'chat')" class="ai-reasoning-text" tabindex="0">{{ item.reasoning }}</div>
                      <small v-if="item.reasoningTruncated">{{ tx('思考内容已达到显示上限。') }}</small>
                    </details>
                    <div v-if="messageText(item)" class="ai-message-text">{{ messageText(item) }}</div>
                    <div v-if="item.clarification" class="ai-clarification" :class="{ 'ai-clarification-pending': item.clarification.status === 'pending' }">
                      <a-tag :color="item.clarification.status === 'pending' ? 'gold' : undefined">{{ tx(clarificationStatusLabel[item.clarification.status]) }}</a-tag>
                      <p class="ai-message-text">{{ item.clarification.question }}</p>
                      <template v-if="item.clarification.id === pendingClarification?.id">
                        <div v-if="item.clarification.choices.length" class="ai-clarification-actions">
                          <a-button v-for="choice in item.clarification.choices" :key="choice" size="small" html-type="button"
                            :disabled="!canSend || streaming || opening || cancelingClarification || readingImage || readingTable"
                            @click="answerWithChoice(choice)">{{ choice }}</a-button>
                        </div>
                        <p v-if="needsClarificationAttachment" class="ai-clarification-hint">{{ tx('请重新添加原附件后继续。') }}</p>
                        <div class="ai-clarification-actions">
                          <small>{{ tx('可以稍后回答。') }}</small>
                          <a-button type="link" size="small" html-type="button" :loading="cancelingClarification"
                            :disabled="streaming || opening" @click="stopClarification">{{ tx('取消等待') }}</a-button>
                        </div>
                      </template>
                    </div>
                    <img v-if="item.imageUrl" :src="item.imageUrl" :alt="tx('对话图片')" class="ai-inline-image" />
                    <a-tag v-if="item.tableName" class="ai-table-name"><PaperClipOutlined /> {{ item.tableName }}</a-tag>
                    <div v-if="item.tableHint" class="ai-table-hint">
                      <a-alert type="info" show-icon :message="tx(item.tableHint.message)" />
                      <div class="ai-operation-actions">
                        <span>{{ item.tableHint.tool }}<template v-if="item.tableHint.transport"> · {{ item.tableHint.transport }}</template></span>
                        <a v-if="item.tableHint.downloadUrl" :href="item.tableHint.downloadUrl" target="_blank" rel="noopener noreferrer">{{ tx('官方下载') }}</a>
                        <a v-if="item.tableHint.docsUrl" :href="item.tableHint.docsUrl" target="_blank" rel="noopener noreferrer">{{ tx('配置说明') }}</a>
                        <a-button v-if="item.tableHint.canConfigure && hasPermission(PERMISSIONS.aiManage)" size="small"
                          @click="emit('configureMcp')">{{ tx('打开 MCP 工具配置') }}</a-button>
                        <a-button v-if="item.tableHint === latestTableHint && tableInput" size="small" :disabled="streaming || !canSend || !question.trim()"
                          @click="send">{{ tx('重新分析') }}</a-button>
                      </div>
                    </div>
                    <AiFileCard v-for="file in item.attachments" :key="file.id" :file="file" :active="pageActive && tab === 'chat'"
                      :show-preview="item.live" @update="updateAttachment(item, $event)" @expired="emit('expired', $event)" />
                    <a-spin v-if="streaming && item.role === 'assistant' && index === messages.length - 1 && !item.text && !item.progress && !item.clarification" size="small" />
                    <details v-if="item.evidence?.length" class="ai-evidence">
                      <summary>{{ tx('引用证据') }} · {{ item.evidence.length }}</summary>
                      <ul>
                        <li v-for="(evidence, evidenceIndex) in item.evidence" :key="evidenceIndex">
                          <a-button v-if="canJump(evidence)" type="link" size="small" @click="openEvidence(evidence)">{{ evidenceTitle(evidence) }}</a-button>
                          <a v-else-if="evidence.kind === 'web' && webEvidenceUrl(evidence)" :href="webEvidenceUrl(evidence)" target="_blank"
                            rel="noopener noreferrer">{{ evidenceTitle(evidence) }}</a>
                          <span v-else>{{ evidenceTitle(evidence) }}</span>
                          <small>{{ evidenceKind(evidence.kind) }}<template v-if="evidence.kind !== 'web' && evidence.path && evidence.path !== evidence.title"> · {{ evidence.path }}</template><template v-if="evidence.timestamp"> · {{ formatDateTime(evidence.timestamp) }}</template></small>
                        </li>
                      </ul>
                    </details>
                    <ul v-if="item.operations?.length" class="ai-operation-list">
                      <li v-for="operation in item.operations" :key="operation.id">
                        <div>
                          <strong>{{ operation.title }}</strong>
                          <p>{{ operation.summary }}</p>
                        </div>
                        <div class="ai-operation-actions">
                          <a-tag>{{ tx(statusLabel[operation.status]) }}</a-tag>
                          <a-button size="small" :disabled="streaming || opening" @click="selectedOperation = operation">
                            {{ tx(operation.status !== 'ready' ? '查看操作状态' : operation.mode === 'execute' ? '预览操作' : '查看详情') }}
                          </a-button>
                        </div>
                      </li>
                    </ul>
                  </article>
                </div>
              </div>
              <a-spin v-if="opening" class="ai-loading-session" />
              <a-button v-if="!followingLatest" class="ai-to-bottom" shape="circle" html-type="button"
                :title="tx('滚动到底部')" :aria-label="tx('滚动到底部')" @click="jumpToBottom">
                <template #icon><ArrowDownOutlined /></template>
              </a-button>
            </div>
            <form class="ai-composer" @submit.prevent="send">
              <a-textarea ref="questionInput" v-model:value="question" :aria-label="tx(pendingClarification ? '补充信息' : '问题')"
                :placeholder="tx(pendingClarification ? '输入补充信息后继续' : '输入问题')" :bordered="false"
                :maxlength="4000" :auto-size="{ minRows: 4, maxRows: 8 }" :disabled="!canSend || streaming || opening || cancelingClarification"
                :spellcheck="false" @keydown="handleComposerKey" />
              <div class="ai-composer-actions">
                <div class="ai-composer-tools">
                  <a-button v-if="canThink" class="ai-thinking-toggle" shape="round" html-type="button" :aria-pressed="deepThinking"
                    :disabled="streaming || opening" @click="toggleDeepThinking" @keydown.enter.prevent="handleComposerKey">
                    <template #icon><BulbOutlined /></template>{{ tx('深度思考') }}
                  </a-button>
                  <a-button v-if="canSearchWeb" class="ai-thinking-toggle" shape="round" html-type="button" :aria-pressed="webSearch"
                    :disabled="streaming || opening" @click="toggleWebSearch" @keydown.enter.prevent="handleComposerKey">
                    <template #icon><GlobalOutlined /></template>{{ tx('智能搜索') }}
                  </a-button>
                  <input ref="imageInput" type="file" accept="image/png,image/jpeg,image/webp,image/gif" hidden @change="attachImage" />
                  <a-button v-if="canAttach" :disabled="streaming" @click="imageInput?.click()"><template #icon><PaperClipOutlined /></template>{{ tx('添加图片') }}</a-button>
                  <a-tag v-if="image" :closable="!streaming" @close="image = undefined">{{ image.name }}</a-tag>
                  <input ref="tableFileInput" type="file" accept=".xlsx,.csv" hidden @change="attachTable" />
                  <a-button v-if="canSend" html-type="button" :disabled="streaming || opening || readingImage"
                    @click="tableFileInput?.click()"><template #icon><PaperClipOutlined /></template>{{ tx('添加表格') }}</a-button>
                  <a-tag v-if="tableInput" :closable="!streaming" @close="clearTable">{{ tableInput.fileName }}</a-tag>
                </div>
                <div class="ai-send-actions">
                  <a-button v-if="streaming" danger @click="cancelStream"><template #icon><StopOutlined /></template>{{ tx('停止生成') }}</a-button>
                  <a-button v-else type="primary" html-type="submit"
                    :disabled="!canSend || !question.trim() || opening || readingImage || readingTable || cancelingClarification || needsClarificationAttachment">
                    {{ tx(pendingClarification ? '回复并继续' : '发送') }}
                  </a-button>
                </div>
              </div>
            </form>
          </div>
        </a-tab-pane>
        <a-tab-pane v-if="availability?.knowledge || canManage || documentTarget" key="knowledge" :tab="tx('知识库')">
          <div class="ai-knowledge-tab"><AiKnowledgePanel :target="documentTarget" :can-manage="canManage" /></div>
        </a-tab-pane>
      </a-tabs>
    </div>
    <AiOperationReview v-if="selectedOperation" :key="selectedOperation.id" :initial="selectedOperation" :can-open="canOpenOperation"
      @update="updateOperation" @open="emit('operation', $event)" @applied="emit('operationApplied', $event)"
      @expired="emit('expired', $event)" @close="selectedOperation = undefined" />
  </section>
</template>

<script setup lang="ts">
import { computed, nextTick, onActivated, onBeforeUnmount, onDeactivated, reactive, ref, watch, type Directive, type DirectiveBinding } from 'vue'
import { ApiOutlined, ArrowDownOutlined, BellOutlined, BulbOutlined, DeleteOutlined, GlobalOutlined, PaperClipOutlined, PlusOutlined, StopOutlined } from '@ant-design/icons-vue'
import {
  cancelAiClarification, deleteAiSession, loadAiAvailability, loadAiSession, loadAiSessions, streamAiChat,
  type AiAvailability, type AiClarification, type AiContext, type AiEvidence, type AiFileAttachment, type AiImage, type AiMessage, type AiOperation, type AiProgress, type AiScope, type AiSession,
  type AiTableInput, type AiTableToolHint
} from '../aiApi'
import { SessionExpiredError } from '../api'
import { tx } from '../i18n'
import { formatDateTime } from '../utils/format'
import { PERMISSIONS, usePermissions } from '../utils/permissions'
import AiKnowledgePanel from './AiKnowledgePanel.vue'
import AiFileCard from './AiFileCard.vue'
import AiOperationReview, { statusLabel } from './AiOperationReview.vue'

interface DisplayMessage extends AiMessage {
  live?: boolean
  status?: 'stopped' | 'failed'
  imageUrl?: string
  tableName?: string
  tableHint?: AiTableToolHint
  reasoning?: string
  reasoningOpen?: boolean
  reasoningTruncated?: boolean
  progress?: AiProgress
}
const reasoningLimit = 32000
const bottomTolerance = 4
const reasoningReadingPositions = new WeakMap<HTMLElement, { top: number; following: boolean }>()
const vFollowReasoning: Directive<HTMLElement, boolean> = {
  mounted: restoreReasoningPosition,
  beforeUpdate(element, { oldValue }) {
    if (!oldValue || !element.clientHeight) return
    const top = element.scrollTop
    reasoningReadingPositions.set(element, { top, following: element.scrollHeight - element.clientHeight - top <= bottomTolerance })
  },
  updated: restoreReasoningPosition
}
const clarificationStatusLabel = { pending: '待回复', answered: '已回复', canceled: '已取消等待' }
const toolProgress = new Map([
  ['list_gateway_inventory', '正在查询设备与点位'],
  ['read_gateway_current_values', '正在读取实时数据'],
  ['read_gateway_tag_history', '正在查询历史数据'],
  ['read_gateway_alarms', '正在查询报警'],
  ['read_gateway_audit', '正在查询审计日志'],
  ['read_gateway_module', '正在查询网关功能'],
  ['read_gateway_script', '正在读取脚本'],
  ['list_gateway_script_database', '正在读取脚本数据库配置'],
  ['generate_gateway_file', '正在准备文件'],
  ['read_gateway_diagnostics', '正在读取诊断数据'],
  ['read_gateway_acquisition', '正在读取采集诊断'],
  ['start_gateway_acquisition_trace', '正在启动点位跟踪'],
  ['check_gateway_point_table', '正在检查点表'],
  ['read_gateway_operation_result', '正在读取操作结果'],
  ['search_gateway_knowledge', '正在检索知识库'],
  ['search_public_web', '正在联网搜索'],
  ['search_mcp_tools', '正在查找 MCP 工具'],
  ['call_mcp_tool', '正在调用 MCP 工具'],
  ['prepare_rule_draft', '正在准备规则草稿'],
  ['prepare_script_draft', '正在准备脚本草稿'],
  ['read_gateway_table', '正在读取附件'],
  ['prepare_gateway_table_import', '正在准备点表导入'],
  ['submit_gateway_draft', '正在校验草稿'],
  ['prepare_gateway_operation', '正在准备操作预览'],
  ['get_gateway_operation_schema', '正在检查操作参数'],
  ['prepare_gateway_change', '正在准备操作预览'],
  ['open_gateway_view', '正在查找网关页面']
])
const props = defineProps<{
  launch?: AiContext
  requestedSession?: { id: string }
  notificationPermission?: NotificationPermission
  canOpenEvidence: (evidence: AiEvidence) => boolean
  canOpenOperation: (operation: AiOperation) => boolean
}>()
const emit = defineEmits<{
  evidence: [AiEvidence]; operation: [AiOperation]; operationApplied: [AiOperation]; expired: [string]; configureMcp: []
  clarificationAttention: [{ sessionId: string; clarificationId: string; pending: boolean; announce: boolean }]
  clarificationsLoaded: [AiSession[]]
  enableClarificationNotifications: []
}>()
const { hasPermission } = usePermissions()
const canManage = computed(() => hasPermission(PERMISSIONS.aiManage))
const availability = ref<AiAvailability>()
const sessions = ref<AiSession[]>([])
const sessionId = ref('')
const sessionScope = ref<AiScope>()
const tab = ref('chat')
const context = ref<AiContext>()
const messages = ref<DisplayMessage[]>([])
const question = ref('')
const questionInput = ref<{ focus: (options?: FocusOptions) => void }>()
const error = ref('')
const opening = ref(false)
const refreshing = ref(false)
const removing = ref(false)
const streaming = ref(false)
const cancelingClarification = ref(false)
const readingImage = ref(false)
const image = ref<(AiImage & { name: string })>()
const imageInput = ref<HTMLInputElement>()
const tableInput = ref<AiTableInput>()
const tableFileInput = ref<HTMLInputElement>()
const readingTable = ref(false)
const latestTableHint = ref<AiTableToolHint>()
let tableReadRevision = 0
const useKnowledge = ref(true)
const structured = ref(false)
const deepThinking = ref(false)
const webSearch = ref(false)
const providerId = ref('')
const messagesRegion = ref<HTMLElement>()
const messageContent = ref<HTMLElement>()
const followingLatest = ref(true)
const readingPositions = new Map<string, { top: number; following: boolean }>()
let readingTop = 0
let restoringPosition = false
const pageActive = ref(false)
const selectedOperation = ref<AiOperation>()
const documentTarget = ref<{ id: string }>()
let streamRequest: AbortController | undefined
let sessionRequest: AbortController | undefined
let refreshRequest: AbortController | undefined
let clarificationRequest: AbortController | undefined
let pendingLaunch: AiContext | undefined
let pendingRequestedSession: string | undefined
let imageReadRevision = 0

const compatibleModels = computed(() => (availability.value?.models ?? []).filter(model => !sessionScope.value || sessionScope.value === model.scope))
const selectedModel = computed(() => compatibleModels.value.find(model => model.id === providerId.value))
const models = computed(() => compatibleModels.value.map(model => ({
  label: `${model.name} · ${model.model} · ${tx(model.scope === 'cloud' ? '云端' : '本地')}`, value: model.id
})))
const alarmContext = computed(() => !!context.value?.alarmId)
const defaultScope = computed(() => alarmContext.value ? availability.value?.alarmScope ?? availability.value?.defaultScope : availability.value?.defaultScope)
const defaultAvailable = computed(() => availability.value && (!sessionScope.value || !defaultScope.value || sessionScope.value === defaultScope.value) &&
  (alarmContext.value ? availability.value.alarmAvailable ?? availability.value.diagnosisAvailable : availability.value.diagnosisAvailable))
const modelAvailable = computed(() => Boolean(selectedModel.value || defaultAvailable.value))
const canSend = computed(() => Boolean(availability.value?.enabled && modelAvailable.value && hasPermission(PERMISSIONS.aiUse)))
const matchedPlugins = computed(() => {
  if (!canSend.value) return []
  const defaultModelId = alarmContext.value ? availability.value?.alarmModelId ?? availability.value?.defaultModelId :
    availability.value?.defaultModelId
  return (selectedModel.value ?? compatibleModels.value.find(model => model.id === defaultModelId))?.plugins ?? []
})
const canAttach = computed(() => Boolean(canSend.value && (selectedModel.value?.capabilities.vision ??
  (alarmContext.value ? availability.value?.alarmVision ?? availability.value?.vision : availability.value?.vision))))
const canStructure = computed(() => Boolean(modelAvailable.value && (selectedModel.value?.capabilities.json ??
  (alarmContext.value ? availability.value?.alarmStructured ?? availability.value?.structured : availability.value?.structured))))
const canThink = computed(() => canSend.value && (selectedModel.value
  ? Boolean(selectedModel.value.capabilities.thinking ?? selectedModel.value.thinking)
  : Boolean(alarmContext.value ? availability.value?.alarmThinking ?? availability.value?.thinking : availability.value?.thinking)))
const canSearchWeb = computed(() => canSend.value && (selectedModel.value
  ? Boolean(selectedModel.value.webSearch)
  : Boolean(alarmContext.value ? availability.value?.alarmWebSearch : availability.value?.webSearch)))
const modelScope = computed(() => selectedModel.value?.scope ?? defaultScope.value)
const cloudModel = computed(() => modelAvailable.value && modelScope.value === 'cloud')
const pendingClarification = computed(() => pendingIn(messages.value))
const needsClarificationAttachment = computed(() => {
  const pending = pendingClarification.value
  if (!pending?.needsAttachment) return false
  if (pending.attachmentKind === 'image') return !image.value
  if (pending.attachmentKind === 'table') return !tableInput.value
  return !image.value && !tableInput.value
})
watch(canAttach, value => { if (!value) clearImage() })
watch(canStructure, value => { if (!value) structured.value = false })
watch(canThink, value => { if (!value) deepThinking.value = false })
watch(canSearchWeb, value => { if (!value) webSearch.value = false })
watch(() => selectedModel.value?.id ?? (alarmContext.value ? availability.value?.alarmModelId : availability.value?.defaultModelId),
  () => { webSearch.value = false })
watch(() => props.launch, launch => {
  pendingLaunch = launch
  openPendingLaunch()
}, { immediate: true })
watch(() => props.requestedSession, requested => {
  if (!requested) return
  pendingRequestedSession = requested.id
  openRequestedSession()
}, { immediate: true })
watch(selectedOperation, operation => { if (!operation && !openRequestedSession()) openPendingLaunch() })

watch([messagesRegion, messageContent], ([region, content], _, onCleanup) => {
  if (!region || !content) return
  const observer = new ResizeObserver(() => {
    if (visibleMessages() && !restoringPosition && followingLatest.value) jumpToBottom()
  })
  observer.observe(region)
  observer.observe(content)
  onCleanup(() => observer.disconnect())
}, { flush: 'post' })
watch(tab, value => { if (value === 'chat') restoreReadingPosition() })
onActivated(() => {
  pageActive.value = true
  if (!openRequestedSession() && !openPendingLaunch()) restoreReadingPosition()
  if (!streaming.value) void refresh(false)
})
onDeactivated(() => {
  pageActive.value = false
  cancelPageRequests()
})
onBeforeUnmount(() => {
  pageActive.value = false
  pendingLaunch = undefined
  pendingRequestedSession = undefined
  clarificationRequest?.abort()
  cancelPageRequests()
  cancelStream()
  clearImage()
  clearTable()
})

function cancelPageRequests() {
  refreshRequest?.abort()
  refreshing.value = false
  sessionRequest?.abort()
  opening.value = false
  selectedOperation.value = undefined
}

function report(cause: unknown) {
  const message = cause instanceof Error ? cause.message : '请求失败'
  if (cause instanceof SessionExpiredError) emit('expired', message)
  else error.value = message
}

async function refresh(clearError = true) {
  refreshRequest?.abort()
  const request = refreshRequest = new AbortController()
  refreshing.value = true
  if (clearError) error.value = ''
  const [status, history] = await Promise.allSettled([loadAiAvailability(request.signal), loadAiSessions(request.signal)])
  if (request.signal.aborted) return
  refreshing.value = false
  if (status.status === 'fulfilled') {
    availability.value = status.value
    if (!selectedModel.value) providerId.value = ''
  } else report(status.reason)
  if (history.status === 'fulfilled') {
    sessions.value = history.value
    emit('clarificationsLoaded', history.value)
  }
  else report(history.reason)
}

function openPendingLaunch() {
  if (!pendingLaunch || pendingRequestedSession || streaming.value || cancelingClarification.value || selectedOperation.value || !pageActive.value) return false
  const launch = pendingLaunch
  pendingLaunch = undefined
  newSession(launch)
  return true
}

function openRequestedSession() {
  if (!pendingRequestedSession || streaming.value || cancelingClarification.value || removing.value || selectedOperation.value || !pageActive.value) return false
  const id = pendingRequestedSession
  pendingRequestedSession = undefined
  pendingLaunch = undefined
  if (sessionId.value === id) {
    tab.value = 'chat'
    void nextTick(jumpToBottom)
  } else void openSession(id, true)
  return true
}

function newSession(launch?: AiContext) {
  sessionRequest?.abort()
  opening.value = false
  tab.value = 'chat'
  selectReadingPosition('')
  sessionId.value = ''
  sessionScope.value = undefined
  selectedOperation.value = undefined
  messages.value = []
  question.value = launch ? tx(launch.alarmId ? '请分析此报警并给出排查建议。' : '请分析该设备当前的运行与采集状态。') : ''
  error.value = ''
  context.value = launch
  clearImage()
  clearTable()
  restoreReadingPosition()
}

async function openSession(id: string, fromNotification = false) {
  if (streaming.value || cancelingClarification.value) return
  sessionRequest?.abort()
  const request = sessionRequest = new AbortController()
  opening.value = true
  error.value = ''
  try {
    const session = await loadAiSession(id, request.signal)
    if (request.signal.aborted) return
    tab.value = 'chat'
    selectReadingPosition(session.id)
    sessionId.value = session.id
    sessionScope.value = session.scope
    context.value = undefined
    if (!selectedModel.value && !defaultAvailable.value) providerId.value = compatibleModels.value[0]?.id ?? ''
    else if (!selectedModel.value) providerId.value = ''
    messages.value = session.messages ?? []
    const pending = pendingClarification.value
    const previous = knownPendingId(session.id)
    if (pending) setClarificationAttention(session.id, pending.id, true, false)
    else if (previous) setClarificationAttention(session.id, previous, false, false)
    question.value = ''
    clearImage()
    clearTable()
    if (fromNotification) void nextTick(jumpToBottom)
    else restoreReadingPosition()
  } catch (cause) { if (!request.signal.aborted) report(cause) }
  finally { if (!request.signal.aborted) opening.value = false }
}

async function removeSession(id: string) {
  removing.value = true
  try {
    await deleteAiSession(id)
    const pendingId = knownPendingId(id)
    if (pendingId) setClarificationAttention(id, pendingId, false, false)
    sessions.value = sessions.value.filter(item => item.id !== id)
    if (sessionId.value === id) newSession()
    readingPositions.delete(id)
  } catch (cause) { report(cause) }
  finally { removing.value = false; openRequestedSession() }
}

function knownPendingId(id: string) {
  return sessions.value.find(item => item.id === id)?.pendingClarificationId
}

function setClarificationAttention(sessionId: string, clarificationId: string, pending: boolean, announce: boolean) {
  const session = sessions.value.find(item => item.id === sessionId)
  if (session && (pending || session.pendingClarificationId === clarificationId)) session.pendingClarificationId = pending ? clarificationId : null
  emit('clarificationAttention', { sessionId, clarificationId, pending, announce })
}

function updateClarificationStatus(clarificationId: string, status: 'answered' | 'canceled') {
  const item = messages.value.find(message => message.clarification?.id === clarificationId)
  if (item?.clarification?.status === 'pending') item.clarification = { ...item.clarification, status }
  if (sessionId.value) setClarificationAttention(sessionId.value, clarificationId, false, false)
}

function pendingIn(items: AiMessage[]) {
  return items.find(item => item.clarification?.status === 'pending')?.clarification
}

function messageText(item: AiMessage) {
  const question = item.clarification?.question
  return question && item.text.endsWith(question) ? item.text.slice(0, -question.length).trimEnd() : item.text
}

async function stopClarification() {
  const pending = pendingClarification.value
  if (!pending || !sessionId.value || streaming.value || opening.value || cancelingClarification.value) return
  const id = sessionId.value
  const request = clarificationRequest = new AbortController()
  cancelingClarification.value = true
  error.value = ''
  try {
    const closed = await cancelAiClarification(id, pending.id, request.signal)
    if (request.signal.aborted || id !== sessionId.value) return
    updateClarificationStatus(closed.id, 'canceled')
    question.value = ''
    clearImage()
    clearTable()
  } catch (cause) {
    if (!request.signal.aborted) {
      report(cause)
      await reconcileClarification(id, pending.id)
    }
  } finally {
    cancelingClarification.value = false
    if (!request.signal.aborted && !openRequestedSession()) openPendingLaunch()
  }
}

function answerWithChoice(choice: string) {
  if (!pendingClarification.value || streaming.value || cancelingClarification.value) return
  question.value = choice
  if (needsClarificationAttachment.value) questionInput.value?.focus({ preventScroll: true })
  else void send()
}

function changeModel(id?: string) { providerId.value = id ?? '' }

function clearImage() {
  imageReadRevision++
  readingImage.value = false
  image.value = undefined
}

async function attachImage(event: Event) {
  const input = event.currentTarget as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!file || streaming.value || !canAttach.value) return
  if (!['image/png', 'image/jpeg', 'image/webp', 'image/gif'].includes(file.type) || !file.size || file.size > 4 * 1024 * 1024) {
    error.value = '请选择不超过 4 MiB 的 PNG、JPEG、WebP 或 GIF 图片。'
    return
  }
  clearTable()
  const revision = ++imageReadRevision
  readingImage.value = true
  const reader = new FileReader()
  try {
    const url = await new Promise<string>((resolve, reject) => {
      reader.onload = () => resolve(String(reader.result))
      reader.onerror = () => reject(reader.error)
      reader.readAsDataURL(file)
    })
    if (revision === imageReadRevision) image.value = { name: file.name, mediaType: file.type, base64: url.slice(url.indexOf(',') + 1) }
  } catch (cause) { if (revision === imageReadRevision) report(cause) }
  finally { if (revision === imageReadRevision) readingImage.value = false }
}

function clearTable() {
  tableReadRevision++
  readingTable.value = false
  tableInput.value = undefined
  latestTableHint.value = undefined
}

async function attachTable(event: Event) {
  const input = event.currentTarget as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!file || streaming.value || !canSend.value) return
  if (!/\.(xlsx|csv)$/i.test(file.name) || file.size < 1 || file.size > 4 * 1024 * 1024) {
    error.value = '请选择一个不超过 4 MB 的 XLSX 或 CSV 文件。'
    return
  }
  clearImage()
  clearTable()
  const revision = tableReadRevision
  readingTable.value = true
  try {
    const url = await new Promise<string>((resolve, reject) => {
      const reader = new FileReader()
      reader.onload = () => resolve(String(reader.result))
      reader.onerror = () => reject(reader.error)
      reader.readAsDataURL(file)
    })
    if (revision === tableReadRevision) tableInput.value = { fileName: file.name, base64: url.slice(url.indexOf(',') + 1) }
  } catch (cause) { if (revision === tableReadRevision) report(cause) }
  finally { if (revision === tableReadRevision) readingTable.value = false }
}

function toggleDeepThinking() {
  deepThinking.value = !deepThinking.value
  questionInput.value?.focus({ preventScroll: true })
}

function toggleWebSearch() {
  webSearch.value = !webSearch.value
  questionInput.value?.focus({ preventScroll: true })
}

function handleComposerKey(event: KeyboardEvent) {
  if (event.key !== 'Enter' || event.shiftKey || event.altKey || event.metaKey || event.isComposing || event.keyCode === 229) return
  event.preventDefault()
  if (!event.repeat) void send()
}

async function send() {
  const text = question.value.trim()
  if (!text || !canSend.value || streaming.value || opening.value || readingImage.value || readingTable.value ||
      cancelingClarification.value || needsClarificationAttachment.value || !hasPermission(PERMISSIONS.aiUse)) return
  refreshRequest?.abort()
  refreshing.value = false
  const request = streamRequest = new AbortController()
  const answering = pendingClarification.value
  const answeringSessionId = sessionId.value
  const attachment = image.value
  const table = tableInput.value
  const requestThinking = canThink.value && deepThinking.value
  const displayReasoning = requestThinking || !canThink.value
  // Render the gateway's redacted copy instead of exposing a submitted credential in the conversation.
  const submitted = reactive<DisplayMessage>({ role: 'user', text: '', tableName: table?.fileName,
    imageUrl: attachment && `data:${attachment.mediaType};base64,${attachment.base64}` })
  const reply = reactive<DisplayMessage>({ role: 'assistant', text: '', evidence: [], live: true })
  let answerAccepted = false
  error.value = question.value = ''
  clearImage()
  clearTable()
  streaming.value = true
  messages.value.push(submitted, reply)
  try {
    await streamAiChat({
      sessionId: sessionId.value || undefined, providerId: providerId.value || undefined, text,
      clarificationId: answering?.id,
      timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
      deviceId: context.value?.deviceId, tagIds: context.value?.tagIds, alarmId: context.value?.alarmId,
      from: context.value?.from, to: context.value?.to, useKnowledge: !!availability.value?.knowledge && useKnowledge.value,
      structured: canStructure.value && structured.value, deepThinking: requestThinking,
      webSearch: canSearchWeb.value && webSearch.value,
      image: attachment && { mediaType: attachment.mediaType, base64: attachment.base64 },
      table
    }, {
      session: session => {
        sessionId.value = session.id
        sessionScope.value = session.scope ?? modelScope.value
        sessions.value = [{ ...session, pendingClarificationId: session.pendingClarificationId ?? knownPendingId(session.id) },
          ...sessions.value.filter(item => item.id !== session.id)]
      },
      'user-message': event => { submitted.text = event.content },
      evidence: event => { reply.evidence = event.items },
      attachment: file => { updateAttachment(reply, file) },
      clarification: pending => {
        reply.clarification = pending
        reply.progress = undefined
        if (pending.needsAttachment) {
          image.value = attachment
          tableInput.value = table
        }
        if (answering) {
          updateClarificationStatus(answering.id, 'answered')
          answerAccepted = true
        }
        setClarificationAttention(sessionId.value, pending.id, true, true)
      },
      tableToolRequired: hint => {
        reply.tableHint = hint
        latestTableHint.value = hint
        tableInput.value = table
        question.value = submitted.text
      },
      operation: operation => {
        if (operation.replacesId) {
          const previous = messages.value.flatMap(item => item.operations ?? []).find(item => item.id === operation.replacesId)
          if (previous) updateOperation({ ...previous, status: 'superseded', data: undefined })
        }
        reply.operations = [...(reply.operations ?? []).filter(item => item.id !== operation.id), operation]
      },
      progress: event => { reply.progress = event },
      reasoning: event => {
        if (!displayReasoning || reply.reasoningTruncated) return
        const current = reply.reasoning ?? ''
        const available = reasoningLimit - current.length
        reply.reasoning = current + event.text.slice(0, available)
        reply.reasoningTruncated = Boolean(event.truncated) || event.text.length >= available
        if (!current && reply.reasoning) reply.reasoningOpen = true
      },
      delta: event => { reply.text += event.text },
      done: event => {
        if (answering && !answerAccepted && event.answeredClarificationId === answering.id) {
          updateClarificationStatus(answering.id, 'answered')
          answerAccepted = true
        }
        const session = sessions.value.find(item => item.id === sessionId.value)
        if (session) session.updatedAt = new Date().toISOString()
      }
    }, request.signal)
  } catch (cause) {
    if (!request.signal.aborted) { reply.status = 'failed'; report(cause) }
  } finally {
    if (request.signal.aborted && !reply.clarification) reply.status = 'stopped'
    if (answering && !answerAccepted) {
      question.value = submitted.text
      image.value = attachment
      tableInput.value = table
      if (!request.signal.aborted) await reconcileClarification(answeringSessionId, answering.id)
    }
    reply.progress = undefined
    reply.reasoningOpen = false
    streaming.value = false
    streamRequest = undefined
    if (!openRequestedSession()) openPendingLaunch()
  }
}

async function reconcileClarification(id: string, clarificationId: string) {
  const request = sessionRequest = new AbortController()
  try {
    const session = await loadAiSession(id, request.signal)
    if (request.signal.aborted || sessionId.value !== id) return
    const current = pendingIn(session.messages)
    if (current?.id === clarificationId) return
    messages.value = session.messages
    setClarificationAttention(id, clarificationId, false, false)
    if (current) setClarificationAttention(id, current.id, true, false)
    question.value = error.value = ''
    if (!current?.needsAttachment) {
      clearImage()
      clearTable()
    }
  } catch {
    // Keep the answer available for retry if the session cannot be checked.
  }
}

function progressLabel(progress: AiProgress) {
  if (progress.stage === 'table') return tx('正在读取附件')
  if (progress.stage === 'search-answer') return tx('正在整理搜索结果')
  return tx(progress.stage === 'tool' ? toolProgress.get(progress.tool ?? '') ?? '正在查询网关' : '模型处理中')
}

function toggleReasoning(item: DisplayMessage, event: Event) {
  if (event.currentTarget instanceof HTMLDetailsElement) item.reasoningOpen = event.currentTarget.open
}

function restoreReasoningPosition(element: HTMLElement, { value: visible }: DirectiveBinding<boolean>) {
  if (!visible || !element.clientHeight) return
  const position = reasoningReadingPositions.get(element)
  element.scrollTop = position?.following === false ? position.top : element.scrollHeight
}

function cancelStream() { streamRequest?.abort() }

function visibleMessages() {
  const region = messagesRegion.value
  return pageActive.value && tab.value === 'chat' && region?.isConnected && region.clientHeight ? region : undefined
}

function recordReadingPosition() {
  const region = visibleMessages()
  if (!region || restoringPosition) return
  readingTop = region.scrollTop
  followingLatest.value = region.scrollHeight - region.clientHeight - readingTop <= bottomTolerance
}

function jumpToBottom() {
  const region = visibleMessages()
  if (!region) return
  followingLatest.value = true
  region.scrollTop = region.scrollHeight
  readingTop = region.scrollTop
}

function restoreReadingPosition() {
  restoringPosition = true
  void nextTick(() => {
    const region = visibleMessages()
    if (region) region.scrollTop = followingLatest.value ? region.scrollHeight : readingTop
    restoringPosition = false
  })
}

function selectReadingPosition(id: string) {
  if (sessionId.value) readingPositions.set(sessionId.value, { top: readingTop, following: followingLatest.value })
  const saved = readingPositions.get(id)
  readingTop = saved?.top ?? 0
  followingLatest.value = saved?.following ?? true
}

function canJump(evidence: AiEvidence) {
  return evidence.kind === 'knowledge' ? Boolean(evidence.sourceId) : props.canOpenEvidence(evidence)
}

function openEvidence(evidence: AiEvidence) {
  if (evidence.kind === 'knowledge') {
    documentTarget.value = { id: evidence.sourceId.split(':', 1)[0] }
    tab.value = 'knowledge'
  } else emit('evidence', evidence)
}

function updateOperation(operation: AiOperation) {
  for (const item of messages.value) {
    if (!item.operations) continue
    const index = item.operations.findIndex(entry => entry.id === operation.id)
    if (index >= 0) item.operations.splice(index, 1, operation)
  }
}

function updateAttachment(item: DisplayMessage, file: AiFileAttachment) {
  const files = item.attachments ?? (item.attachments = [])
  const index = files.findIndex(entry => entry.id === file.id)
  if (index === -1) files.push(file)
  else files.splice(index, 1, file)
}

function evidenceKind(kind: string) {
  return tx(({ tag: '实时点位', alarm: '报警记录', 'alarm-query': '报警查询', diagnostic: '设备诊断',
    history: '历史数据', trend: '点位变化分析', 'trend-query': '分析范围', config: '设备配置',
    knowledge: '知识库', web: '网络来源' } as Record<string, string>)[kind] ?? kind)
}

function webEvidenceUrl(evidence: AiEvidence) {
  try {
    const url = new URL(evidence.path ?? '')
    return ['https:', 'http:'].includes(url.protocol) && !url.username && !url.password ? url.href : undefined
  } catch {
    return undefined
  }
}

function evidenceTitle(evidence: AiEvidence) {
  return [evidence.reference, evidence.title || evidence.sourceId].filter(Boolean).join(' · ')
}
</script>

<style scoped>
.ai-assistant { display: flex; flex: 1; flex-direction: column; gap: 12px; min-width: 0; min-height: 0; container-type: inline-size; }
.ai-workspace { display: grid; flex: 1; grid-template-columns: clamp(10rem, 22cqi, 14rem) minmax(0, 1fr); grid-template-rows: minmax(0, 1fr); min-height: 0; border: 1px solid var(--gateway-border); border-radius: 6px; background: white; }
.ai-sessions { min-height: 0; overflow: auto; border-right: 1px solid var(--gateway-border); padding: 12px; }
.ai-sessions ul, .ai-evidence ul { list-style: none; margin: 8px 0 0; padding: 0; }
.ai-sessions li { display: flex; align-items: center; gap: 2px; border-radius: 6px; margin: 3px 0; }
.ai-sessions .selected { background: var(--ui-color-primary-light-9); }
.ai-session-button { min-width: 0; width: 100%; border: 0; padding: 7px; background: transparent; color: inherit; text-align: left; cursor: pointer; }
.ai-session-button strong, .ai-session-button small { display: block; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.ai-session-button small, .ai-no-sessions, .ai-evidence small { color: var(--gateway-muted); }
.ai-session-heading { display: flex; justify-content: space-between; gap: 6px; align-items: center; }
.ai-session-waiting { flex: none; color: #875d10; font-size: .85em; font-weight: 600; }
.ai-no-sessions { margin: 12px 6px; }
.ai-main { min-width: 0; min-height: 0; padding: 0 14px 14px; }
.ai-main :deep(.ant-tabs-content-holder), .ai-main :deep(.ant-tabs-content), .ai-main :deep(.ant-tabs-tabpane-active) { display: flex; flex: 1; min-width: 0; min-height: 0; }
.ai-main :deep(.ant-tabs-content-holder) { overflow: hidden; }
.ai-chat { display: flex; flex: 1; flex-direction: column; gap: 10px; min-width: 0; min-height: 0; }
.ai-knowledge-tab { flex: 1; min-width: 0; min-height: 0; overflow: auto; }
.ai-chat-toolbar, .ai-composer-actions { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 8px; }
.ai-model-select { width: min(330px, 65vw); }
.ai-model-plugins { display: grid; gap: 6px; padding: 0; margin: 0; max-width: 320px; list-style: none; overflow-wrap: anywhere; }
.ai-context .ant-tag { white-space: normal; max-width: 100%; overflow-wrap: anywhere; }
.ai-thread-viewport { position: relative; display: flex; flex: 1; min-width: 0; min-height: 0; }
.ai-messages { flex: 1; overflow: auto; min-width: 0; min-height: 0; padding: 8px; overscroll-behavior: contain; }
.ai-thread-content { display: flow-root; }
.ai-loading-session { position: absolute; top: 8px; left: 50%; transform: translateX(-50%); }
.ai-to-bottom { position: absolute; left: 50%; bottom: 8px; z-index: 1; transform: translateX(-50%); box-shadow: 0 2px 8px rgb(0 0 0 / 15%); }
.ai-message { width: fit-content; max-width: min(92%, 950px); margin: 8px 0; padding: 10px 13px; border: 1px solid var(--gateway-border); border-radius: 8px; }
.ai-message.user { margin-left: auto; background: var(--gateway-soft); }
.ai-message.ai-file-message { width: min(100%, 680px); box-sizing: border-box; }
.ai-message-head { margin-bottom: 6px; font-weight: 600; color: var(--gateway-muted); }
.ai-message-head .ant-tag { margin-left: 6px; }
.ai-message-text { white-space: pre-wrap; overflow-wrap: anywhere; }
.ai-clarification { display: grid; gap: 8px; justify-items: start; margin: 6px 0 0; padding: 8px 10px; border: 1px solid var(--gateway-border); border-radius: 5px; background: var(--gateway-soft); }
.ai-clarification-pending { background: #fffbe6; border-color: #ffe58f; }
.ai-clarification p { margin: 0; }
.ai-clarification-actions { display: flex; flex-flow: row wrap; align-items: center; gap: 6px; min-width: 0; }
.ai-clarification-actions .ant-btn { height: auto; max-width: 100%; white-space: normal; overflow-wrap: anywhere; }
.ai-inline-image { width: auto; max-width: 100%; max-height: 180px; display: block; margin-top: 8px; }
.ai-progress { display: flex; align-items: center; gap: 8px; margin: 5px 0; color: var(--gateway-muted); }
.ai-reasoning { margin: 6px 0; padding: 6px 9px; border-radius: 5px; background: var(--gateway-soft); }
.ai-reasoning-text { max-height: min(32vh, 220px); margin-top: 6px; overflow: auto; white-space: pre-wrap; overflow-wrap: anywhere; }
.ai-reasoning small { display: block; margin-top: 4px; color: var(--gateway-muted); }
.ai-evidence { margin-top: 9px; border-top: 1px solid var(--gateway-border); padding-top: 8px; }
.ai-evidence summary, .ai-reasoning summary { width: fit-content; cursor: pointer; color: var(--gateway-muted); }
.ai-evidence li { display: grid; justify-items: start; gap: 2px; margin: 6px 0; overflow-wrap: anywhere; }
.ai-evidence .ant-btn { height: auto; padding: 0; max-width: 100%; white-space: normal; text-align: left; }
.ai-operation-list { display: grid; gap: 8px; list-style: none; margin: 10px 0 0; padding: 0; }
.ai-operation-list li { display: grid; gap: 8px; padding: 9px 10px; background: var(--gateway-soft); border: 1px solid var(--gateway-border); border-radius: 5px; overflow-wrap: anywhere; }
.ai-operation-list p { margin: 3px 0 0; }
.ai-operation-actions, .ai-send-actions { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; }
.ai-operation-actions .ant-tag { margin: 0; }
.ai-composer { display: grid; flex: none; min-width: 0; gap: 6px; padding: 8px 10px; border: 1px solid var(--ui-border-color); border-radius: 12px; background: white; }
.ai-composer:focus-within { border-color: var(--gateway-primary); }
.ai-composer :deep(textarea.ant-input) { padding: 3px 2px; border: 0; background: transparent; box-shadow: none; }
.ai-composer-tools { display: flex; flex: 1 1 auto; min-width: 0; flex-wrap: wrap; align-items: center; gap: 8px; }
.ai-composer-tools .ant-tag { max-width: 100%; margin: 0; white-space: normal; overflow-wrap: anywhere; }
.ai-table-name { margin-top: 6px; max-width: 100%; white-space: normal; overflow-wrap: anywhere; }
.ai-table-hint { display: grid; gap: 8px; margin-top: 8px; }
.ai-composer .ai-thinking-toggle { border-radius: 999px; }
.ai-composer .ai-thinking-toggle[aria-pressed="true"] { color: var(--ui-color-primary-dark-2); border-color: var(--ui-color-primary-light-3); background: var(--ui-color-primary-light-9); }
.ai-thinking-toggle:focus-visible { outline: 2px solid var(--gateway-primary); outline-offset: 2px; }
.ai-send-actions { margin-left: auto; }
@container (max-width: 650px) {
  .ai-workspace { grid-template-columns: minmax(0, 1fr); grid-template-rows: fit-content(108px) minmax(0, 1fr); }
  .ai-sessions { border-right: 0; border-bottom: 1px solid var(--gateway-border); }
  .ai-main { padding: 0 10px 10px; }
}
@media (max-height: 660px) {
  .ai-main :deep(.ant-tabs-content-holder) { overflow: auto; }
  .ai-chat { min-height: 310px; }
  .ai-thread-viewport { min-height: 56px; }
}
</style>
