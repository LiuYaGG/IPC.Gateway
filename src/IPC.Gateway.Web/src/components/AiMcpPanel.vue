<template>
  <section class="ai-mcp" :aria-label="tx('MCP 工具')">
    <a-alert v-if="error" type="error" show-icon :message="tx(error)" />
    <a-alert v-else-if="notice" type="success" show-icon :message="tx(notice)" />

    <a-card class="panel-card" size="small" :title="tx('社区工具')">
      <template #extra>
        <a-space wrap>
          <a-button :loading="loading" :disabled="busy" @click="load">{{ tx('刷新') }}</a-button>
          <a-button v-if="canManage" :disabled="busy || loading" @click="openImport">
            <template #icon><UploadOutlined /></template>{{ tx('导入离线包') }}
          </a-button>
        </a-space>
      </template>
      <p class="ai-mcp-help">{{ tx('在线安装会下载工具和依赖。纯内网可导入离线包，也可连接已部署的 MCP 服务。') }}</p>
      <p v-if="canManage" class="ai-mcp-help">{{ tx('Excel MCP Server 安装需要网关服务可访问 CPython 3.11–3.14 和 pip。离线包包含工具依赖。') }}</p>
      <a-spin :spinning="loading">
        <div v-if="catalog.length" class="ai-mcp-grid">
          <a-card v-for="entry in catalog" :key="entry.id" size="small" class="ai-mcp-entry">
            <div class="ai-mcp-entry-head">
              <span class="ai-mcp-icon" aria-hidden="true"><FileExcelOutlined v-if="entry.id === 'excel-mcp-server'" /><ApiOutlined v-else /></span>
              <div class="ai-mcp-name"><strong>{{ entry.name }}</strong><small>{{ entry.version }}</small></div>
            </div>
            <p v-if="entry.description">{{ tx(entry.description) }}</p>
            <div class="ai-mcp-entry-actions">
              <a v-if="sourceLink(entry.sourceUrl)" :href="sourceLink(entry.sourceUrl)" target="_blank" rel="noopener noreferrer">{{ tx('查看源码') }}</a>
              <a-space v-if="entry.installed" wrap>
                <a-tag :color="entry.enabled !== false ? 'green' : undefined">{{ tx('已安装') }}</a-tag>
                <a-switch v-if="canManage" :checked="entry.enabled !== false" :loading="operation === 'managed:' + entry.id"
                  :disabled="busy || loading" :aria-label="`${tx('启用')} ${entry.name}`"
                  :checked-children="tx('启用')" :un-checked-children="tx('停用')"
                  @change="toggleManaged(entry.id, $event === true)" />
                <a-tag v-else>{{ tx(entry.enabled !== false ? '启用' : '停用') }}</a-tag>
              </a-space>
              <a-button v-else-if="canManage" type="primary" :loading="operation === 'install:' + entry.id"
                :disabled="busy || loading" :aria-label="`${tx('安装')} ${entry.name}`" @click="install(entry.id)">
                <template #icon><DownloadOutlined /></template>{{ tx('安装') }}
              </a-button>
            </div>
          </a-card>
        </div>
        <a-empty v-else-if="!loading" :description="tx('暂无可安装的 MCP 工具。')" />
      </a-spin>
    </a-card>

    <a-card class="panel-card" size="small" :title="tx('MCP 服务连接')">
      <template #extra>
        <a-button v-if="canManage" type="primary" :disabled="busy || loading" @click="edit()">
          <template #icon><PlusOutlined /></template>{{ tx('添加服务') }}
        </a-button>
      </template>
      <a-table row-key="id" size="small" :data-source="servers" :columns="columns" :loading="loading"
        :pagination="false" :scroll="{ x: 780 }">
        <template #emptyText>{{ tx('尚未添加 MCP 服务。') }}</template>
        <template #bodyCell="{ column, record }">
          <div v-if="column.key === 'server'" class="ai-mcp-name">
            <strong>{{ record.name }}</strong>
            <small class="ai-mcp-endpoint" :title="record.endpoint">{{ record.endpoint }}</small>
          </div>
          <template v-else-if="column.key === 'scope'">{{ tx(record.scope === 'cloud' ? '云端' : '本机或内网') }}</template>
          <template v-else-if="column.key === 'tools'">{{ record.allowedTools.length }} / {{ record.tools.length }}</template>
          <a-tag v-else-if="column.key === 'state'" :color="record.enabled ? 'green' : undefined">{{ tx(record.enabled ? '启用' : '停用') }}</a-tag>
          <a-space v-else-if="column.key === 'actions'" wrap>
            <a-button type="link" size="small" :disabled="busy || loading" @click="edit(record)">{{ tx(canManage ? '编辑' : '查看') }}</a-button>
            <template v-if="canManage">
              <a-button type="link" size="small" :disabled="busy || loading" :loading="operation === 'test:' + record.id"
                @click="discover(record.id)">{{ tx('测试连接') }}</a-button>
              <a-popconfirm :title="tx('移除此 MCP 服务？')" :ok-text="tx('删除')" :cancel-text="tx('取消')"
                :disabled="busy || loading" @confirm="remove(record.id)">
                <a-button type="link" size="small" danger :disabled="busy || loading" :loading="operation === 'remove:' + record.id">{{ tx('删除') }}</a-button>
              </a-popconfirm>
            </template>
          </a-space>
        </template>
      </a-table>
    </a-card>

    <a-modal v-model:open="editorOpen" centered :title="tx(existing ? (canManage ? '编辑 MCP 服务' : '查看 MCP 服务') : '添加 MCP 服务')"
      :mask-closable="!busy" :closable="!busy" :keyboard="!busy" :footer="!canManage ? null : undefined"
      :ok-text="tx('保存')" :cancel-text="tx('取消')" :cancel-button-props="{ disabled: busy }"
      :confirm-loading="operation === 'save'" @ok="save" @after-close="resetEditor">
      <a-form layout="vertical" :disabled="busy || !canManage">
        <a-form-item :label="tx('服务名称')" required>
          <a-input v-model:value="draft.name" :aria-label="tx('服务名称')" :maxlength="100" />
        </a-form-item>
        <a-form-item :label="tx('连接地址')" required>
          <a-input v-model:value="draft.endpoint" :aria-label="tx('连接地址')" placeholder="http://127.0.0.1:8017/mcp" inputmode="url" :maxlength="512" />
        </a-form-item>
        <div class="ai-mcp-form-row">
          <a-form-item :label="tx('网络范围')">
            <a-radio-group v-model:value="draft.scope" :options="scopes" />
          </a-form-item>
          <a-form-item :label="tx('启用')">
            <a-switch v-model:checked="draft.enabled" :aria-label="tx('启用 MCP 服务')" :disabled="connectionChanged || !draft.allowedTools.length" />
          </a-form-item>
        </div>
        <a-form-item v-if="canManage" :label="tx('访问令牌')" :extra="existing?.hasToken ? tx('已保存令牌。地址和范围相同时，留空可保留。') : undefined">
          <a-input-password v-model:value="draft.token" :aria-label="tx('访问令牌')" autocomplete="new-password"
            :maxlength="4096" :disabled="draft.clearToken" />
          <a-checkbox v-if="existing?.hasToken" v-model:checked="draft.clearToken">{{ tx('清除已保存令牌') }}</a-checkbox>
        </a-form-item>
        <a-form-item :label="tx('允许调用的工具')">
          <p v-if="connectionChanged" class="ai-mcp-help">{{ tx('保存连接后，点击测试连接获取工具，再选择允许调用的工具。') }}</p>
          <div v-else class="ai-mcp-permissions">
            <a-checkbox-group v-model:value="draft.allowedTools" :aria-label="tx('允许调用的工具')">
              <a-checkbox v-for="tool in existing?.tools" :key="tool.name" :value="tool.name">
                <span class="ai-mcp-tool-label">
                  <strong>{{ tool.name }}</strong>
                  <a-tag :color="tool.readOnly ? 'green' : 'orange'">{{ tx(tool.readOnly ? '声明只读' : '可能写入') }}</a-tag>
                  <small v-if="tool.description">{{ tool.description }}</small>
                </span>
              </a-checkbox>
            </a-checkbox-group>
          </div>
        </a-form-item>
        <a-alert v-if="editorError" type="error" show-icon :message="tx(editorError)" />
      </a-form>
    </a-modal>

    <a-modal v-model:open="importOpen" centered destroy-on-close :title="tx('导入 MCP 离线安装包')"
      :mask-closable="!busy" :closable="!busy" :keyboard="!busy" :ok-text="tx('导入并安装')" :cancel-text="tx('取消')"
      :confirm-loading="operation === 'import'" :cancel-button-props="{ disabled: busy }" @ok="importPackage" @after-close="resetImport">
      <a-form layout="vertical" :disabled="busy">
        <a-form-item :label="tx('离线 ZIP 文件')" :extra="tx('ZIP 文件大小上限为 96 MiB。')" required>
          <input type="file" accept=".zip,application/zip" :aria-label="tx('离线 ZIP 文件')" :disabled="busy" @change="selectArchive" />
        </a-form-item>
        <a-form-item :label="tx('SHA-256 校验值')" required>
          <a-input v-model:value="checksum" :aria-label="tx('SHA-256 校验值')" spellcheck="false" :maxlength="64" autocomplete="off" />
        </a-form-item>
        <a-alert v-if="importError" type="error" show-icon :message="tx(importError)" />
      </a-form>
    </a-modal>
  </section>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ApiOutlined, DownloadOutlined, FileExcelOutlined, PlusOutlined, UploadOutlined } from '@ant-design/icons-vue'
import {
  deleteAiMcpServer, discoverAiMcpServer, importAiMcp, installAiMcp, loadAiMcp, saveAiMcpServer, setAiManagedMcpEnabled,
  type AiMcpCatalogEntry, type AiMcpServer, type AiMcpServerInput
} from '../aiApi'
import { tx } from '../i18n'

const props = defineProps<{ canManage: boolean }>()
const requests = new AbortController()
const servers = ref<AiMcpServer[]>([])
const catalog = ref<AiMcpCatalogEntry[]>([])
const loading = ref(false)
const operation = ref('')
const busy = computed(() => !!operation.value)
const error = ref('')
const notice = ref('')
const editorOpen = ref(false)
const editorError = ref('')
const existing = ref<AiMcpServer>()
const draft = ref<AiMcpServerInput>(emptyDraft())
const importOpen = ref(false)
const importError = ref('')
const archive = ref<File>()
const checksum = ref('')
const scopes = computed(() => [{ label: tx('本机或内网'), value: 'local' }, { label: tx('云端'), value: 'cloud' }])
const columns = computed(() => [
  { key: 'server', title: tx('服务名称'), width: 280 },
  { key: 'scope', title: tx('网络范围'), width: 120 },
  { key: 'tools', title: tx('授权工具 / 已发现'), width: 130 },
  { key: 'state', title: tx('状态'), width: 75 },
  { key: 'actions', title: tx('操作'), width: 205 },
])
const connectionChanged = computed(() => !existing.value?.tools.length ||
  existing.value.endpoint !== draft.value.endpoint.trim() || existing.value.scope !== draft.value.scope ||
  !!draft.value.token?.trim() || !!draft.value.clearToken)

watch([connectionChanged, () => draft.value.allowedTools.length], ([changed, count]) => {
  if (changed || !count) draft.value.enabled = false
})
onMounted(load)
onBeforeUnmount(() => requests.abort())

function emptyDraft(): AiMcpServerInput {
  return { name: '', endpoint: '', scope: 'local', enabled: false, token: '', clearToken: false, allowedTools: [] }
}

function sourceLink(value: string) {
  try {
    const url = new URL(value)
    if (url.protocol === 'https:' && !url.username && !url.password) return url.href
  } catch { return undefined }
}

function describe(cause: unknown) { return cause instanceof Error ? cause.message : '请求失败' }

async function load() {
  if (loading.value || busy.value) return
  loading.value = true
  error.value = notice.value = ''
  try { await refresh() }
  catch (cause) { if (!requests.signal.aborted) error.value = describe(cause) }
  finally { loading.value = false }
}

async function refresh() {
  const status = await loadAiMcp(requests.signal)
  catalog.value = status.catalog
  servers.value = status.servers
}

function updateServer(server: AiMcpServer) {
  const index = servers.value.findIndex(item => item.id === server.id)
  if (index !== -1) servers.value.splice(index, 1, server)
  else servers.value.push(server)
}

function edit(server?: AiMcpServer) {
  if (busy.value) return
  existing.value = server
  draft.value = server ? {
    name: server.name, endpoint: server.endpoint, scope: server.scope, enabled: server.enabled,
    allowedTools: [...server.allowedTools], token: '', clearToken: false
  } : emptyDraft()
  editorError.value = ''
  editorOpen.value = true
}

function resetEditor() {
  existing.value = undefined
  draft.value = emptyDraft()
  editorError.value = ''
}

function validEndpoint(value: string, cloud: boolean) {
  try {
    const url = new URL(value)
    return (url.protocol === 'https:' || !cloud && url.protocol === 'http:') &&
      !url.username && !url.password && !url.hash && !url.search
  } catch { return false }
}

function serverId() {
  return 'mcp-' + Array.from(crypto.getRandomValues(new Uint8Array(8)), part => part.toString(16).padStart(2, '0')).join('')
}

async function save() {
  if (busy.value || !props.canManage) return
  editorError.value = ''
  const name = draft.value.name.trim()
  const endpoint = draft.value.endpoint.trim()
  if (!name || !validEndpoint(endpoint, draft.value.scope === 'cloud')) {
    editorError.value = '请输入服务名称和有效的 HTTP 或 HTTPS 地址。云端服务需要 HTTPS。'
    return
  }
  if (draft.value.enabled && (connectionChanged.value || !draft.value.allowedTools.length)) {
    editorError.value = '启用服务前，请测试连接并选择允许调用的工具。'
    return
  }
  const pendingDiscovery = connectionChanged.value
  await run('save', async () => {
    const server = await saveAiMcpServer(existing.value?.id ?? serverId(), {
      ...draft.value, name, endpoint, token: draft.value.clearToken ? undefined : draft.value.token?.trim() || undefined,
      enabled: !pendingDiscovery && draft.value.enabled,
      allowedTools: pendingDiscovery ? [] : draft.value.allowedTools
    }, requests.signal)
    updateServer(server)
    editorOpen.value = false
    notice.value = pendingDiscovery ? '连接参数已保存。测试连接后选择允许调用的工具。' : 'MCP 服务已保存。'
  }, editorError)
}

async function discover(id: string) {
  await run('test:' + id, async () => {
    updateServer(await discoverAiMcpServer(id, requests.signal))
    notice.value = '连接测试完成，已刷新可选工具。'
  })
}

async function remove(id: string) {
  await run('remove:' + id, async () => {
    await deleteAiMcpServer(id, requests.signal)
    servers.value = servers.value.filter(item => item.id !== id)
    notice.value = 'MCP 服务已删除。'
  })
}

async function install(id: string) {
  await run('install:' + id, async () => {
    catalog.value = await installAiMcp(id, requests.signal)
    notice.value = 'MCP 工具已安装。使用支持工具调用或结构化 JSON 的模型即可调用。'
  })
}

async function toggleManaged(id: string, enabled: boolean) {
  await run('managed:' + id, async () => {
    catalog.value = await setAiManagedMcpEnabled(id, enabled, requests.signal)
  })
}

function openImport() {
  resetImport()
  importOpen.value = true
}

function resetImport() {
  checksum.value = importError.value = ''
  archive.value = undefined
}

function selectArchive(event: Event) {
  archive.value = (event.target as HTMLInputElement).files?.[0]
  importError.value = ''
}

async function importPackage() {
  if (busy.value || !props.canManage) return
  importError.value = ''
  const file = archive.value
  const hash = checksum.value.trim()
  if (!file?.size || !/\.zip$/i.test(file.name) || file.size > 96 * 1024 * 1024) {
    importError.value = '请选择不超过 96 MiB 的 MCP 离线 ZIP 包。'
    return
  }
  if (!/^[0-9a-f]{64}$/i.test(hash)) {
    importError.value = '请输入 64 位十六进制 SHA-256 校验值。'
    return
  }
  await run('import', async () => {
    catalog.value = await importAiMcp(file, hash, requests.signal)
    importOpen.value = false
    notice.value = 'MCP 工具已安装。使用支持工具调用或结构化 JSON 的模型即可调用。'
  }, importError)
}

async function run(id: string, action: () => Promise<void>, failure = error) {
  if (busy.value || loading.value || !props.canManage) return
  operation.value = id
  error.value = ''
  notice.value = ''
  failure.value = ''
  try { await action() }
  catch (cause) { if (!requests.signal.aborted) failure.value = describe(cause) }
  finally { operation.value = '' }
}
</script>

<style scoped>
.ai-mcp { display: grid; gap: 12px; min-width: 0; }
.ai-mcp :deep(.ant-card-head-wrapper) { flex-wrap: wrap; gap: 4px 12px; }
.ai-mcp-grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(min(100%, 330px), 1fr)); gap: 12px; }
.ai-mcp-entry :deep(.ant-card-body) { display: grid; gap: 12px; }
.ai-mcp-entry-head { display: flex; align-items: center; gap: 12px; }
.ai-mcp-icon {
  flex: none; display: grid; place-items: center; width: 42px; height: 42px; border-radius: 8px;
  color: var(--gateway-primary, #1677ff); background: var(--gateway-primary-soft, #edf4ff); font-size: 22px;
}
.ai-mcp-name { display: grid; min-width: 0; gap: 2px; overflow-wrap: anywhere; }
.ai-mcp-name small, .ai-mcp-help, .ai-mcp-entry p { color: var(--gateway-muted); }
.ai-mcp-endpoint { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.ai-mcp-entry p { margin: 0; overflow-wrap: anywhere; }
.ai-mcp-entry-actions { display: flex; gap: 10px; align-items: center; justify-content: space-between; flex-wrap: wrap; }
.ai-mcp-entry-actions :deep(.ant-tag) { margin-inline-end: 0; }
.ai-mcp-form-row { display: flex; flex-wrap: wrap; gap: 4px 24px; }
.ai-mcp-permissions { max-height: 260px; overflow: auto; }
.ai-mcp-permissions :deep(.ant-checkbox-group) { display: grid; gap: 8px; }
.ai-mcp-tool-label { display: inline-flex; flex-wrap: wrap; align-items: center; gap: 4px 8px; overflow-wrap: anywhere; }
.ai-mcp-tool-label small { flex: 1 0 100%; color: var(--gateway-muted); }
input[type='file'] { max-width: 100%; }
</style>
