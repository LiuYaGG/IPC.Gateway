<template>
  <section class="ai-knowledge" :aria-label="tx('知识库')">
    <div class="ai-knowledge-actions">
      <a-button :loading="loading" @click="load">{{ tx('刷新') }}</a-button>
      <a-button v-if="canManage" type="primary" @click="newDocument"><template #icon><PlusOutlined /></template>{{ tx('添加文档') }}</a-button>
    </div>
    <a-alert v-if="error" type="error" show-icon :message="tx(error)" />
    <a-table size="small" :data-source="documents" :columns="columns" row-key="id" :loading="loading" :pagination="{ pageSize: 10 }" :scroll="{ x: 490 }">
      <template #bodyCell="{ column, record }">
        <a-button v-if="column.key === 'title'" type="link" class="ai-document-link" @click="openDocument(record.id)">{{ record.title }}</a-button>
        <template v-else-if="column.key === 'updatedAt'">{{ formatDateTime(record.updatedAt) }}</template>
        <template v-else-if="column.key === 'chunkCount'">{{ record.chunkCount ?? '—' }}</template>
        <a-popconfirm v-else-if="column.key === 'action' && canManage" :title="tx('删除此知识库文档？')" @confirm="removeDocument(record.id)">
          <a-button type="link" danger :disabled="saving">{{ tx('删除') }}</a-button>
        </a-popconfirm>
      </template>
    </a-table>
    <a-modal v-model:open="editorOpen" :title="tx(canManage ? documentId ? '编辑文档' : '添加文档' : '查看文档')"
      width="740px" :mask-closable="false" destroy-on-close>
      <a-spin :spinning="opening">
        <a-form layout="vertical" :disabled="saving || opening">
          <a-form-item :label="tx('文档标题')"><a-input v-model:value="title" :maxlength="160" :readonly="!canManage" /></a-form-item>
          <a-form-item v-if="canManage" :label="tx('导入文本文件')">
            <input type="file" accept="text/plain,text/markdown,.txt,.md,.markdown" @change="importText" />
          </a-form-item>
          <a-form-item :label="tx('文档正文')">
            <a-textarea v-model:value="body" :rows="12" :maxlength="131072" :readonly="!canManage" :show-count="canManage" />
          </a-form-item>
        </a-form>
        <a-alert v-if="editorError" type="error" show-icon :message="tx(editorError)" />
      </a-spin>
      <template #footer>
        <a-button :disabled="saving" @click="editorOpen = false">{{ tx('关闭') }}</a-button>
        <a-button v-if="canManage" type="primary" :loading="saving" :disabled="opening || importing || !title.trim() || !body.trim()" @click="saveDocument">{{ tx('保存') }}</a-button>
      </template>
    </a-modal>
  </section>
</template>

<script setup lang="ts">
import { computed, onActivated, onBeforeUnmount, onDeactivated, onMounted, ref, watch } from 'vue'
import { PlusOutlined } from '@ant-design/icons-vue'
import { deleteAiDocument, loadAiDocument, loadAiDocuments, saveAiDocument, type AiDocument } from '../aiApi'
import { HttpRequestError } from '../api'
import { tx } from '../i18n'
import { formatDateTime } from '../utils/format'

const props = defineProps<{ canManage: boolean; target?: { id: string } }>()
const documents = ref<AiDocument[]>([])
const error = ref('')
const editorError = ref('')
const loading = ref(false)
const saving = ref(false)
const opening = ref(false)
const importing = ref(false)
const editorOpen = ref(false)
const documentId = ref('')
const title = ref('')
const body = ref('')
let listRequest: AbortController | undefined
let documentRequest: AbortController | undefined
let revision = 0

const columns = computed(() => [
  { title: tx('文档标题'), key: 'title' },
  { title: tx('更新时间'), key: 'updatedAt', width: 180 },
  { title: tx('片段数'), key: 'chunkCount', width: 90 },
  ...(props.canManage ? [{ title: tx('操作'), key: 'action', width: 90 }] : [])
])

onMounted(load)
onActivated(() => { if (!loading.value) void load() })
onDeactivated(cancelRequests)
onBeforeUnmount(cancelRequests)
watch(() => props.target, target => { if (target?.id) void openDocument(target.id) }, { immediate: true })
watch(editorOpen, open => { if (!open) { documentRequest?.abort(); revision++; importing.value = false } })

function cancelRequests() {
  listRequest?.abort()
  documentRequest?.abort()
  editorOpen.value = loading.value = false
}

async function load() {
  listRequest?.abort()
  const request = listRequest = new AbortController()
  loading.value = true
  error.value = ''
  try { documents.value = await loadAiDocuments(request.signal) }
  catch (cause) { if (!request.signal.aborted) error.value = errorMessage(cause) }
  finally { if (!request.signal.aborted) loading.value = false }
}

function newDocument() {
  documentRequest?.abort()
  documentId.value = title.value = body.value = editorError.value = ''
  opening.value = false
  editorOpen.value = true
}

async function openDocument(id: string) {
  newDocument()
  documentId.value = id
  const request = documentRequest = new AbortController()
  opening.value = true
  try {
    const document = await loadAiDocument(id, request.signal)
    if (request.signal.aborted) return
    documentId.value = document.id
    title.value = document.title
    body.value = document.text
  } catch (cause) { if (!request.signal.aborted) editorError.value = errorMessage(cause) }
  finally { if (!request.signal.aborted) opening.value = false }
}

async function importText(event: Event) {
  const input = event.currentTarget as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!file || !props.canManage) return
  const currentRevision = ++revision
  importing.value = true
  try {
    if (file.size > 4 * 131072) throw new Error('文档正文最多 131072 个字符。')
    const text = await file.text()
    if (!editorOpen.value || currentRevision !== revision) return
    if (text.length > 131072) throw new Error('文档正文最多 131072 个字符。')
    body.value = text
    if (!title.value.trim()) title.value = file.name.replace(/\.(?:txt|md|markdown)$/i, '').slice(0, 160)
    editorError.value = ''
  } catch (cause) { if (currentRevision === revision) editorError.value = errorMessage(cause) }
  finally { if (currentRevision === revision) importing.value = false }
}

async function saveDocument() {
  if (saving.value || !props.canManage || !title.value.trim() || !body.value.trim()) return
  saving.value = true
  editorError.value = ''
  try {
    await saveAiDocument({ title: title.value.trim(), text: body.value }, documentId.value || undefined)
    editorOpen.value = false
    await load()
  } catch (cause) { editorError.value = errorMessage(cause) }
  finally { saving.value = false }
}

async function removeDocument(id: string) {
  if (saving.value || !props.canManage) return
  saving.value = true
  error.value = ''
  try { await deleteAiDocument(id); await load() }
  catch (cause) { error.value = errorMessage(cause) }
  finally { saving.value = false }
}

function errorMessage(cause: unknown) {
  if (cause instanceof HttpRequestError) {
    if (cause.code === 'AI_KNOWLEDGE_FULL') return '本地知识库已达到存储上限。'
    if (cause.code === 'AI_KNOWLEDGE_INVALID') return '请输入有效标题和符合长度限制的正文。'
  }
  return cause instanceof Error ? cause.message : '请求失败'
}
</script>

<style scoped>
.ai-knowledge { display: grid; gap: 12px; }
.ai-knowledge-actions { display: flex; justify-content: end; gap: 8px; }
.ai-document-link { text-align: left; padding: 0; white-space: normal; height: auto; overflow-wrap: anywhere; }
</style>
