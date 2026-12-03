<template>
  <a-modal :open="true" centered :width="680" :title="operation.title" wrap-class-name="ai-operation-modal" :mask-closable="false"
    :closable="!submitting" :keyboard="!submitting" @cancel="close">
    <a-spin :spinning="loading">
      <div class="ai-operation-review">
        <a-alert v-if="error" type="error" :message="tx(error)" show-icon />
        <div class="ai-operation-heading">
          <a-tag :color="statusColor[operation.status]">{{ tx(statusLabel[operation.status]) }}</a-tag>
          <span v-if="operation.target">{{ operation.target }}</span>
        </div>
        <p>{{ operation.summary }}</p>
        <dl v-if="operation.details.length" class="ai-operation-details">
          <div v-for="(detail, index) in operation.details" :key="index">
            <dt>{{ detail.label }}</dt>
            <dd v-if="detail.before != null">
              <span>{{ tx('当前值') }}</span>
              <pre>{{ displayValue(detail.before) }}</pre>
            </dd>
            <dd v-if="detail.after != null">
              <span v-if="detail.before != null">{{ tx('拟变更值') }}</span>
              <pre>{{ displayValue(detail.after) }}</pre>
            </dd>
          </div>
        </dl>
        <small v-if="operation.status === 'ready' && operation.expiresAt" class="ai-operation-expiry">
          {{ tx('确认有效期') }} · {{ formatDateTime(operation.expiresAt) }}
        </small>
        <a-alert v-if="readyForReview && needsNewConnectionProposal" type="info" show-icon
          :message="tx('请返回对话，让助手重新准备此数据库连接。')" />
        <div v-if="actionAvailable && needsUserName" class="ai-operation-credential">
          <label for="ai-operation-database-user">{{ tx('数据库账号') }}</label>
          <a-input
            id="ai-operation-database-user"
            v-model:value="databaseUserName"
            autocomplete="off"
            :disabled="submitting"
            aria-required="true"
          />
        </div>
        <div v-if="actionAvailable && canChooseSqlServerTrust" class="ai-operation-certificate" role="group"
          aria-labelledby="ai-operation-certificate-label" aria-describedby="ai-operation-certificate-hint">
          <a-checkbox v-model:checked="trustServerCertificate" :disabled="submitting">
            <span id="ai-operation-certificate-label">{{ tx('信任 SQL Server 服务器证书') }}</span>
          </a-checkbox>
          <small id="ai-operation-certificate-hint">{{ tx('勾选后继续使用 TLS 加密，同时跳过服务器证书验证。请先核实服务器身份。') }}</small>
        </div>
        <a-alert v-if="fresh && operation.status === 'ready' && operation.mode === 'draft' && canOpen(operation)" type="info" show-icon
          :message="tx('草稿将在对应编辑器中打开，请检查内容并手动保存。')" />
        <a-alert v-if="accessUnavailable" type="info" show-icon :message="tx('此页面或草稿当前不可用。')" />
        <a-alert v-if="operation.status === 'unknown' || operation.status === 'running'" type="info" show-icon
          :message="tx('可刷新状态以查询网关的执行结果。')" />
        <div v-if="operation.result != null" class="ai-operation-result">
          <strong>{{ tx('网关执行结果') }}</strong>
          <a-button v-if="pointTableExport" type="link" :loading="exporting" @click="downloadPointTable">{{ tx('下载点表 CSV') }}</a-button>
          <pre v-else>{{ displayValue(operation.result) }}</pre>
        </div>
      </div>
    </a-spin>
    <template #footer>
      <a-button :disabled="submitting" @click="close">{{ tx('关闭') }}</a-button>
      <a-button :loading="loading" :disabled="submitting" @click="refresh">{{ tx('刷新状态') }}</a-button>
      <a-button v-if="actionAvailable" type="primary" :loading="submitting" :disabled="loading || missingConnectionInput" @click="apply">
        {{ tx(operation.mode === 'execute' ? '确认执行' : operation.mode === 'draft' ? '打开草稿' : '打开页面') }}
      </a-button>
    </template>
  </a-modal>
</template>

<script lang="ts">
import type { AiOperationStatus } from '../aiApi'

export const statusLabel: Record<AiOperationStatus, string> = {
  ready: '待处理', running: '执行中', succeeded: '执行成功', failed: '执行失败', unknown: '结果待确认',
  expired: '操作已过期', superseded: '草稿已被替换'
}

const statusColor: Partial<Record<AiOperationStatus, string>> = {
  ready: 'blue', running: 'processing', succeeded: 'success', failed: 'error', unknown: 'warning'
}
</script>

<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { executeAiOperation, loadAiOperation, type AiOperation } from '../aiApi'
import { SessionExpiredError } from '../api'
import { tx } from '../i18n'
import { formatDateTime } from '../utils/format'
import { exportTagsCsv } from '../api'

const props = defineProps<{ initial: AiOperation; canOpen: (operation: AiOperation) => boolean }>()
const emit = defineEmits<{ close: []; update: [AiOperation]; open: [AiOperation]; applied: [AiOperation]; expired: [string] }>()
const operation = ref(props.initial)
const fresh = ref(false)
const loading = ref(false)
const submitting = ref(false)
const exporting = ref(false)
const error = ref('')
const databaseUserName = ref('')
const trustServerCertificate = ref<boolean>()
let request: AbortController | undefined

const accessUnavailable = computed(() => fresh.value && operation.value.status === 'ready' &&
  operation.value.mode !== 'execute' && !props.canOpen(operation.value))
const readyForReview = computed(() => fresh.value && operation.value.status === 'ready')
const credentialFields = computed(() => operation.value.mode === 'execute' ? operation.value.connectionCredentialFields ?? [] : [])
const needsNewConnectionProposal = computed(() => operation.value.mode === 'execute' &&
  (operation.value.requiresConnectionString === true || credentialFields.value.includes('password')))
const actionAvailable = computed(() => readyForReview.value && !accessUnavailable.value && !needsNewConnectionProposal.value)
const canChooseSqlServerTrust = computed(() => operation.value.mode === 'execute' &&
  typeof operation.value.sqlServerTrustCertificate === 'boolean')
const needsUserName = computed(() => credentialFields.value.includes('userName'))
const missingConnectionInput = computed(() => needsUserName.value && !databaseUserName.value.trim())
const pointTableExport = computed(() => {
  if (operation.value.kind !== 'point-table-export' || operation.value.status !== 'succeeded') return undefined
  const target = operation.value.result as { channelId?: string; deviceId?: string } | undefined
  return typeof target?.channelId === 'string' && typeof target.deviceId === 'string' ? target : undefined
})

onMounted(refresh)
onBeforeUnmount(() => {
  databaseUserName.value = ''
  request?.abort()
})

function accept(value: AiOperation) {
  operation.value = value
  trustServerCertificate.value = value.sqlServerTrustCertificate
  fresh.value = true
  emit('update', value)
}

function report(errorValue: unknown) {
  const message = errorValue instanceof Error ? errorValue.message : '请求失败'
  if (errorValue instanceof SessionExpiredError) emit('expired', message)
  else error.value = message
}

async function refresh() {
  if (loading.value || submitting.value) return
  databaseUserName.value = ''
  const controller = request = new AbortController()
  loading.value = true
  fresh.value = false
  error.value = ''
  try {
    accept(await loadAiOperation(operation.value.id, controller.signal))
  } catch (cause) {
    if (!controller.signal.aborted) report(cause)
  } finally {
    loading.value = false
  }
}

async function apply() {
  if (!actionAvailable.value || missingConnectionInput.value || loading.value || submitting.value) return
  const current = operation.value
  const changedTrust = canChooseSqlServerTrust.value && trustServerCertificate.value !== current.sqlServerTrustCertificate
  const body = needsUserName.value || changedTrust ? {
    userName: needsUserName.value ? databaseUserName.value : undefined,
    trustServerCertificate: changedTrust ? trustServerCertificate.value : undefined
  } : undefined
  databaseUserName.value = ''
  error.value = ''
  submitting.value = true
  const controller = request = new AbortController()
  try {
    const updated = current.mode === 'execute'
      ? await executeAiOperation(current.id, controller.signal, body)
      : await loadAiOperation(current.id, controller.signal)
    if (controller.signal.aborted) return
    accept(updated)
    if (updated.mode === 'execute' && updated.status === 'succeeded') emit('applied', updated)
    if (updated.mode !== 'execute' && updated.status === 'ready' && props.canOpen(updated)) {
      emit('open', updated)
      emit('close')
    }
  } catch (cause) {
    if (controller.signal.aborted) return
    fresh.value = false
    report(cause)
    if (current.mode !== 'execute' || cause instanceof SessionExpiredError) return
    try {
      const updated = await loadAiOperation(current.id, controller.signal)
      if (controller.signal.aborted) return
      accept(updated)
      if (updated.status !== 'ready') error.value = ''
    } catch (refreshError) {
      if (controller.signal.aborted) return
      if (refreshError instanceof SessionExpiredError) report(refreshError)
      else error.value = '暂时无法确认网关执行结果，请刷新状态。'
    }
  } finally {
    submitting.value = false
  }
}

function close() {
  if (submitting.value) return
  databaseUserName.value = ''
  emit('close')
}

async function downloadPointTable() {
  const target = pointTableExport.value
  if (!target || exporting.value) return
  exporting.value = true
  error.value = ''
  try {
    const output = await exportTagsCsv(target.channelId, target.deviceId)
    const url = URL.createObjectURL(output)
    const link = document.createElement('a')
    link.href = url
    link.download = 'ipc-gateway-tags.csv'
    link.click()
    window.setTimeout(() => URL.revokeObjectURL(url), 1000)
  } catch (cause) {
    report(cause)
  } finally {
    exporting.value = false
  }
}

function displayValue(value: unknown): string {
  if (value == null) return '—'
  return typeof value === 'string' ? value : JSON.stringify(value, null, 2)
}
</script>

<style scoped>
.ai-operation-review { display: grid; gap: 12px; overflow-wrap: anywhere; }
.ai-operation-review p, .ai-operation-details, .ai-operation-details dd { margin: 0; }
.ai-operation-heading { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
.ai-operation-heading .ant-tag { margin: 0; }
.ai-operation-details { display: grid; gap: 8px; }
.ai-operation-details > div { padding: 8px 10px; border: 1px solid var(--gateway-border); border-radius: 5px; }
.ai-operation-details dt { font-weight: 600; }
.ai-operation-details dd { display: flex; flex-wrap: wrap; align-items: baseline; gap: 4px 12px; }
.ai-operation-details dd span, .ai-operation-expiry { color: var(--gateway-muted); }
.ai-operation-details pre, .ai-operation-result pre { margin: 3px 0 0; white-space: pre-wrap; overflow-wrap: anywhere; }
.ai-operation-credential { display: grid; gap: 6px; }
.ai-operation-certificate { display: grid; gap: 4px; }
.ai-operation-certificate small { color: var(--gateway-muted); }
.ai-operation-result { padding: 8px 10px; background: var(--gateway-soft); border-radius: 5px; }
:global(.ai-operation-modal .ant-modal-content) { display: flex; flex-direction: column; max-height: calc(100dvh - 32px); }
:global(.ai-operation-modal .ant-modal-header), :global(.ai-operation-modal .ant-modal-footer) { flex: none; }
:global(.ai-operation-modal .ant-modal-body) { min-height: 0; max-height: none; padding-right: 0; overflow: auto; }
</style>
