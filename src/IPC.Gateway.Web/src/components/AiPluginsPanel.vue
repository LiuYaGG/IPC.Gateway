<template>
  <section class="ai-plugins" :aria-label="tx('工具插件')">
    <a-card class="panel-card" size="small" :title="tx('已安装插件')">
      <template #extra>
        <a-space wrap>
          <a-button :loading="loading" :disabled="changing" @click="load">{{ tx('刷新') }}</a-button>
          <template v-if="canInstall">
            <a-button :disabled="loading || changing" @click="openInstall('upload')">
              <template #icon><UploadOutlined /></template>{{ tx('导入 ZIP') }}
            </a-button>
            <a-button :disabled="loading || changing" @click="openInstall('download')">
              <template #icon><CloudDownloadOutlined /></template>{{ tx('在线下载') }}
            </a-button>
          </template>
        </a-space>
      </template>
      <a-alert v-if="error" type="error" show-icon class="ai-plugin-result" :message="tx(error)" />
      <a-alert v-else-if="notice" type="success" show-icon class="ai-plugin-result" :message="tx(notice)" />
      <a-table :loading="loading" :data-source="plugins" :columns="columns" row-key="id" size="small" :scroll="{ x: 745 }" :pagination="false">
        <template #emptyText>{{ tx('暂无已安装的工具插件。') }}</template>
        <template #bodyCell="{ column, record }">
          <div v-if="column.key === 'plugin'" :title="record.id" class="ai-plugin-name">
            <strong>{{ record.name }}</strong><small>{{ record.version }}</small>
          </div>
          <a-tag v-else-if="column.key === 'format'">{{ record.format.toUpperCase() }}</a-tag>
          <div v-else-if="column.key === 'matching'" class="ai-plugin-matching">
            <span>{{ tx(toolCallingLabels[record.toolCalling as AiInstalledPlugin['toolCalling']] ?? '自动匹配') }}</span>
            <small v-if="record.providerPresets?.length">{{ tx('供应商预设') }} · {{ record.providerPresets.join(', ') }}</small>
            <small v-if="record.protocols?.length">{{ tx('调用协议') }} · {{ record.protocols.join(', ') }}</small>
          </div>
          <template v-else-if="column.key === 'enabled'">
            <a-switch v-if="canInstall" :checked="record.enabled" :disabled="loading || changing" :loading="changingId === record.id"
              :checked-children="tx('启用')" :un-checked-children="tx('停用')" :aria-label="record.name"
              @change="changeEnabled(record.id, $event === true)" />
            <a-tag v-else :color="record.enabled ? 'green' : undefined">{{ tx(record.enabled ? '启用' : '停用') }}</a-tag>
          </template>
        </template>
      </a-table>
    </a-card>

    <a-card class="panel-card" size="small" :title="tx('检测模型插件能力')">
      <p class="ai-plugin-help">{{ tx('工具插件会根据模型的工具调用能力自动匹配。请选择已保存的模型进行检测。') }}</p>
      <div class="ai-plugin-probe">
        <a-select v-model:value="probeModelId" :options="modelOptions" :disabled="probing" :aria-label="tx('选择模型')"
          :placeholder="tx('选择模型')" show-search option-filter-prop="label" allow-clear />
        <a-button :disabled="!probeModelId" :loading="probing" @click="probe">{{ tx('检测能力') }}</a-button>
      </div>
      <a-alert v-if="probeError" type="error" show-icon class="ai-probe-result" :message="tx(probeError)" />
      <div v-else-if="probeResult" class="ai-probe-result" role="status">
        <a-tag v-if="probeResult.native" color="green">{{ tx('原生工具调用通过') }}</a-tag>
        <a-tag v-if="probeResult.structured" color="green">{{ tx('结构化工具调用通过') }}</a-tag>
        <a-tag v-if="!probeResult.native && !probeResult.structured" color="orange">{{ tx('未通过插件能力检测') }}</a-tag>
      </div>
    </a-card>

    <a-modal v-model:open="installOpen" centered :title="tx(installMode === 'download' ? '在线下载插件' : '导入插件包')"
      :mask-closable="false" :closable="!installing" :keyboard="!installing"
      :ok-text="tx(installMode === 'download' ? '下载并安装' : '导入并安装')" :cancel-text="tx('取消')"
      :cancel-button-props="{ disabled: installing }" :confirm-loading="installing" @ok="install" @after-close="clearInstall">
      <p class="ai-plugin-help">{{ tx('请从可信来源获取插件 ZIP 和对应的 SHA-256 校验值。安装成功后可在列表中启用。') }}</p>
      <a-form layout="vertical" :disabled="installing">
        <a-form-item v-if="installMode === 'download'" :label="tx('插件下载地址')" required>
          <a-input v-model:value="url" :aria-label="tx('插件下载地址')" inputmode="url"
            placeholder="https://example.com/plugin.zip" :maxlength="2048" />
        </a-form-item>
        <a-form-item v-else :label="tx('插件 ZIP 文件')" required>
          <input type="file" accept=".zip,application/zip" :aria-label="tx('插件 ZIP 文件')" :disabled="installing" @change="selectFile" />
        </a-form-item>
        <a-form-item :label="tx('SHA-256 校验值')" required>
          <a-input v-model:value="sha256" :aria-label="tx('SHA-256 校验值')" :maxlength="128" spellcheck="false" autocomplete="off" />
        </a-form-item>
      </a-form>
      <a-alert v-if="installError" type="error" show-icon :message="tx(installError)" />
    </a-modal>
  </section>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { CloudDownloadOutlined, UploadOutlined } from '@ant-design/icons-vue'
import {
  downloadAiPlugin, loadAiPlugins, probeAiPluginModel, setAiPluginEnabled, uploadAiPlugin,
  type AiConfig, type AiInstalledPlugin, type AiPluginProbe
} from '../aiApi'
import { tx } from '../i18n'
import { PERMISSIONS, usePermissions } from '../utils/permissions'

const props = defineProps<{ config?: AiConfig; canInstall: boolean }>()
const { hasPermission } = usePermissions()
const plugins = ref<AiInstalledPlugin[]>([])
const loading = ref(false)
const changingId = ref('')
const error = ref('')
const notice = ref('')
const installOpen = ref(false)
const installMode = ref<'download' | 'upload'>('download')
const installing = ref(false)
const changing = computed(() => installing.value || !!changingId.value)
const installError = ref('')
const url = ref('')
const sha256 = ref('')
const file = ref<File>()
const probeModelId = ref<string>()
const probing = ref(false)
const probeResult = ref<AiPluginProbe>()
const probeError = ref('')
const requests = new AbortController()
let probeRequest: AbortController | undefined

const toolCallingLabels: Record<AiInstalledPlugin['toolCalling'], string> = {
  either: '原生或结构化工具调用', native: '原生工具调用', structured: '结构化工具调用'
}
const columns = computed(() => [
  { title: tx('插件'), key: 'plugin', width: 195 },
  { title: tx('格式'), key: 'format', width: 85 },
  { title: tx('运行平台'), dataIndex: 'runtime', width: 120 },
  { title: tx('匹配条件'), key: 'matching' },
  { title: tx('状态'), key: 'enabled', width: 110 }
])
const modelOptions = computed(() => (props.config?.providers ?? []).filter(model => model.enabled).map(model => ({
  value: model.id, label: `${model.name} · ${model.model}`,
  disabled: model.scope === 'cloud' && (props.config?.policy.networkMode !== 'cloud' || !hasPermission(PERMISSIONS.aiCloud))
})))
watch([probeModelId, () => props.config?.revision], () => {
  probeRequest?.abort()
  probeRequest = undefined
  probing.value = false
  probeResult.value = undefined
  probeError.value = ''
})
watch(modelOptions, options => {
  if (probeModelId.value && !options.some(model => !model.disabled && model.value === probeModelId.value)) {
    probeModelId.value = undefined
  }
})
onMounted(load)
onBeforeUnmount(() => { requests.abort(); probeRequest?.abort() })

function describe(cause: unknown) { return cause instanceof Error ? cause.message : '请求失败' }

async function load() {
  if (loading.value || changing.value) return
  loading.value = true
  error.value = notice.value = ''
  try { plugins.value = await loadAiPlugins(requests.signal) }
  catch (cause) { if (!requests.signal.aborted) error.value = describe(cause) }
  finally { loading.value = false }
}

function openInstall(mode: 'download' | 'upload') {
  clearInstall()
  installMode.value = mode
  installOpen.value = true
}

function clearInstall() {
  url.value = sha256.value = installError.value = ''
  file.value = undefined
}

function selectFile(event: Event) {
  file.value = (event.target as HTMLInputElement).files?.[0]
  installError.value = ''
}

function updatePlugin(plugin: AiInstalledPlugin) {
  plugins.value = [...plugins.value.filter(row => row.id !== plugin.id), plugin]
    .sort((a, b) => a.name.localeCompare(b.name) || a.id.localeCompare(b.id))
}

function validDownloadUrl(value: string) {
  try {
    const source = new URL(value)
    return source.protocol === 'https:' && !source.username && !source.password && !source.hash
  } catch { return false }
}

async function install() {
  if (installing.value || !props.canInstall) return
  const hash = sha256.value.trim()
  const endpoint = url.value.trim()
  const archive = file.value
  const online = installMode.value === 'download'
  installError.value = ''
  if (!/^[a-f0-9]{64}$/i.test(hash)) {
    installError.value = '请输入 64 位十六进制 SHA-256 校验值。'
    return
  }
  if (online && !validDownloadUrl(endpoint)) {
    installError.value = '请输入有效的 HTTPS 插件下载地址。'
    return
  }
  if (!online && (!archive || !/\.zip$/i.test(archive.name) || !archive.size || archive.size > 128 * 1024 * 1024)) {
    installError.value = '请选择不超过 128 MiB 的 ZIP 插件包。'
    return
  }
  installing.value = true
  try {
    const plugin = online ? await downloadAiPlugin(endpoint, hash, requests.signal) :
      await uploadAiPlugin(archive!, hash, requests.signal)
    updatePlugin(plugin)
    error.value = ''
    notice.value = '插件已安装。请在列表中启用。'
    installOpen.value = false
  } catch (cause) {
    if (!requests.signal.aborted) installError.value = describe(cause)
  } finally { installing.value = false }
}

async function changeEnabled(id: string, enabled: boolean) {
  if (loading.value || changing.value || !props.canInstall) return
  changingId.value = id
  error.value = notice.value = ''
  try {
    updatePlugin(await setAiPluginEnabled(id, enabled, requests.signal))
  }
  catch (cause) { if (!requests.signal.aborted) error.value = describe(cause) }
  finally { changingId.value = '' }
}

async function probe() {
  if (probing.value || !probeModelId.value) return
  probing.value = true
  probeError.value = ''
  probeResult.value = undefined
  const request = probeRequest = new AbortController()
  try {
    const result = await probeAiPluginModel(probeModelId.value, request.signal)
    if (!request.signal.aborted) probeResult.value = result
  }
  catch (cause) { if (!request.signal.aborted) probeError.value = describe(cause) }
  finally { if (probeRequest === request) probing.value = false }
}
</script>

<style scoped>
.ai-plugins { display: grid; gap: 12px; min-width: 0; }
.ai-plugins :deep(.ant-card-head-wrapper) { flex-wrap: wrap; column-gap: 12px; }
.ai-plugin-name, .ai-plugin-matching { display: grid; min-width: 0; gap: 2px; overflow-wrap: anywhere; }
.ai-plugin-name small, .ai-plugin-matching small, .ai-plugin-help { color: var(--gateway-muted); }
.ai-plugin-help, .ai-plugin-result { margin-bottom: 12px; }
.ai-plugin-probe { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
.ai-plugin-probe :deep(.ant-select) { width: min(100%, 440px); }
.ai-probe-result { margin-top: 12px; }
input[type='file'] { max-width: 100%; }
</style>
