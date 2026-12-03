<template>
  <section class="ai-file" :aria-label="file.fileName">
    <header>
      <component :is="icon" class="ai-file-icon" aria-hidden="true" />
      <div class="ai-file-title">
        <strong>{{ file.fileName }}</strong>
        <small>{{ file.format.toUpperCase() }}<template v-if="file.sizeBytes != null"> · {{ sizeLabel }}</template></small>
      </div>
      <a-tag role="status" :color="statusColor"><a-spin v-if="pending && !paused" size="small" /> {{ tx(statusText) }}</a-tag>
    </header>
    <small v-if="file.status === 'failed'" class="ai-file-error">{{ tx(file.error || '文件生成失败，请重新生成。') }}</small>
    <small v-if="file.status === 'expired'">{{ tx('附件已失效，请重新生成。') }}</small>
    <small v-if="error" class="ai-file-error" role="alert">{{ tx(error) }}</small>
    <div v-if="file.status === 'ready' || paused" class="ai-file-actions">
      <a-button v-if="paused" size="small" @click="retryStatus">{{ tx('重新检查附件') }}</a-button>
      <template v-if="file.status === 'ready' && !denied">
        <a-button v-if="canPreview" size="small" :aria-expanded="expanded" @click="expanded = !expanded">
          <template #icon><EyeOutlined /></template>{{ tx(expanded ? '收起预览' : '预览') }}
        </a-button>
        <a-button size="small" :loading="downloading" @click="download"><template #icon><DownloadOutlined /></template>{{ tx('下载') }}</a-button>
      </template>
    </div>
    <div v-if="expanded && canPreview && file.status === 'ready' && !denied" class="ai-file-preview">
      <a-spin v-if="previewLoading" size="small" />
      <img v-else-if="pictureUrl" :src="pictureUrl" :alt="file.fileName" />
      <template v-else-if="range">
        <HistoryTrendChart v-for="[unit, lines] in plots" :key="unit" :unit="unit" :lines="lines" :range="range" />
        <a-empty v-if="!plots.size" :description="tx('当前范围没有可绘制的数值。')" />
      </template>
    </div>
  </section>
</template>

<script setup lang="ts">
import { computed, defineAsyncComponent, onActivated, onBeforeUnmount, onDeactivated, onMounted, ref, shallowRef, watch } from 'vue'
import { DownloadOutlined, EyeOutlined, FileExcelOutlined, FileImageOutlined, FileOutlined } from '@ant-design/icons-vue'
import { downloadAiFile, loadAiFile, loadAiFilePreview, type AiFileAttachment, type AiFilePreview } from '../aiApi'
import { HttpRequestError, SessionExpiredError } from '../api'
import { tx } from '../i18n'
import { saveGeneratedFile } from '../utils/excelSave'

const HistoryTrendChart = defineAsyncComponent(() => import('./history/HistoryTrendChart.vue'))
const props = defineProps<{ file: AiFileAttachment; active: boolean; showPreview?: boolean }>()
const emit = defineEmits<{ update: [AiFileAttachment]; expired: [string] }>()
const pending = computed(() => props.file.status === 'queued' || props.file.status === 'running')
const image = computed(() => props.file.mimeType === 'image/png')
const canPreview = computed(() => props.file.hasPreview || image.value)
const icon = computed(() => image.value ? FileImageOutlined : ['xlsx', 'csv'].includes(props.file.format) ? FileExcelOutlined : FileOutlined)
const statusText = computed(() => ({ queued: '排队中', running: '正在生成文件', ready: '可下载', failed: '生成失败', expired: '已过期' })[props.file.status])
const statusColor = computed(() => ({ queued: 'default', running: 'processing', ready: 'success', failed: 'error', expired: 'default' })[props.file.status])
const sizeLabel = computed(() => {
  const bytes = props.file.sizeBytes ?? 0
  if (bytes < 1024) return bytes + ' B'
  if (bytes < 1024 * 1024) return (bytes / 1024).toFixed(1) + ' KiB'
  return (bytes / (1024 * 1024)).toFixed(1) + ' MiB'
})
const mounted = ref(false)
const visible = ref(!document.hidden)
const active = computed(() => mounted.value && visible.value && props.active)
const error = ref('')
const denied = ref(false)
const paused = ref(false)
const expanded = ref(!!props.showPreview && image.value)
const downloading = ref(false)
const previewLoading = ref(false)
const preview = shallowRef<AiFilePreview>()
const pictureUrl = ref('')
const range = computed<[number, number] | undefined>(() => {
  const data = preview.value
  if (!data) return
  let first = Infinity
  let last = -Infinity
  for (const line of data.lines) {
    for (const sample of line.samples) {
      const time = Date.parse(sample.timestamp)
      if (!Number.isFinite(time) || !Number.isFinite(sample.value)) continue
      first = Math.min(first, time)
      last = Math.max(last, time)
    }
  }
  if (first === Infinity) return [Date.parse(data.from), Date.parse(data.to)]
  if (first === last) return [first - 1000, last + 1000]
  return [first, last]
})
const plots = computed(() => {
  const groups = new Map<string, AiFilePreview['lines']>()
  for (const line of preview.value?.lines ?? []) {
    if (!line.samples.length) continue
    const group = groups.get(line.unit) ?? []
    group.push(line)
    groups.set(line.unit, group)
  }
  return groups
})
let saveRequest: AbortController | undefined
function visibilityChanged() { visible.value = !document.hidden }
onMounted(() => { mounted.value = true; document.addEventListener('visibilitychange', visibilityChanged) })
onActivated(() => { mounted.value = true })
onDeactivated(() => { mounted.value = false; saveRequest?.abort() })
onBeforeUnmount(() => { document.removeEventListener('visibilitychange', visibilityChanged); saveRequest?.abort() })

// Stop on terminal responses; retry only transient errors with a bounded backoff.
function handleFailure(cause: unknown) {
  if (cause instanceof SessionExpiredError) { emit('expired', cause.message); return true }
  if (cause instanceof HttpRequestError && [404, 410].includes(cause.status)) {
    error.value = ''
    emit('update', { ...props.file, status: 'expired' })
    return true
  }
  if (cause instanceof HttpRequestError && cause.status === 403) {
    denied.value = true
    expanded.value = false
  }
  error.value = cause instanceof Error ? cause.message : '无法读取附件。'
  return cause instanceof HttpRequestError && cause.status >= 400 && cause.status < 500 && cause.status !== 429
}
function retryStatus() { error.value = ''; paused.value = false }
watch([active, pending, paused, () => props.file.id], ([isActive, isPending, isPaused], _, clean) => {
  if (!isActive || !isPending || isPaused) return
  const request = new AbortController()
  let timer: number, failures = 0
  async function check() {
    try {
      const updated = await loadAiFile(props.file.id, request.signal)
      if (request.signal.aborted) return
      error.value = ''
      failures = 0
      emit('update', updated)
      if (updated.status !== 'running' && updated.status !== 'queued') return
    } catch (cause) {
      if (request.signal.aborted) return
      const terminal = handleFailure(cause)
      if (terminal || ++failures >= 4) { paused.value = !terminal; return }
    }
    timer = window.setTimeout(check, 1500 * (2 ** failures))
  }
  timer = window.setTimeout(check, 600)
  clean(() => { request.abort(); window.clearTimeout(timer) })
}, { immediate: true })

watch([active, expanded, () => props.file.status, () => props.file.id], async (_, __, clean) => {
  if (!active.value || !expanded.value || !canPreview.value || props.file.status !== 'ready' || denied.value) return
  const request = new AbortController()
  previewLoading.value = true
  error.value = ''
  clean(() => {
    request.abort()
    preview.value = undefined
    if (pictureUrl.value) URL.revokeObjectURL(pictureUrl.value)
    pictureUrl.value = ''
  })
  try {
    if (props.file.hasPreview) {
      const result = await loadAiFilePreview(props.file.id, request.signal)
      if (!request.signal.aborted) preview.value = result
    } else {
      const blob = await downloadAiFile(props.file, request.signal)
      if (!request.signal.aborted) pictureUrl.value = URL.createObjectURL(blob)
    }
  } catch (cause) {
    if (!request.signal.aborted) handleFailure(cause)
  } finally { if (!request.signal.aborted) previewLoading.value = false }
}, { immediate: true })

async function download() {
  if (downloading.value) return
  const request = saveRequest = new AbortController()
  downloading.value = true
  error.value = ''
  try {
    await saveGeneratedFile(props.file.fileName, props.file.mimeType, () => downloadAiFile(props.file, request.signal), request.signal)
  } catch (cause) {
    if (!request.signal.aborted) handleFailure(cause)
  } finally { downloading.value = false; saveRequest = undefined }
}
</script>

<style scoped>
.ai-file { display: grid; min-width: 0; gap: 8px; margin-top: 8px; padding: 10px 12px; border: 1px solid var(--gateway-border); border-radius: 8px; background: white; }
.ai-file header { display: flex; flex-wrap: wrap; gap: 8px 10px; align-items: center; }
.ai-file-icon { color: var(--gateway-primary); font-size: 21px; }
.ai-file-title { display: grid; gap: 3px; flex: 1 1 100px; min-width: 0; overflow-wrap: anywhere; }
.ai-file small { color: var(--gateway-muted); overflow-wrap: anywhere; }
.ai-file small.ai-file-error { color: #a0262c; }
.ai-file .ant-tag { margin: 0; }
.ai-file-actions { display: flex; flex-wrap: wrap; gap: 8px; }
.ai-file-preview { display: grid; min-width: 0; gap: 8px; }
.ai-file-preview img { max-width: 100%; height: auto; }
</style>
