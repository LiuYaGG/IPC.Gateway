<template>
  <section class="view-stack ai-config" :aria-label="tx('大模型配置')">
    <a-tabs v-model:active-key="tab" :animated="false">
      <a-tab-pane key="models" :tab="tx('模型配置')">
        <div class="ai-config">
    <a-alert v-if="error" type="error" show-icon :message="tx(error)" />
    <a-card class="panel-card" size="small" :title="tx('模型策略')" :loading="loading && !draft">
      <template #extra>
        <a-space wrap>
          <a-button :disabled="saving || dirty" :loading="loading" @click="load">{{ tx('刷新') }}</a-button>
          <a-button :disabled="saving || !dirty" @click="reset">{{ tx('重置') }}</a-button>
          <a-button type="primary" :disabled="!dirty || loading" :loading="saving" @click="save">{{ tx('保存配置') }}</a-button>
        </a-space>
      </template>
      <a-form v-if="draft" layout="vertical" :disabled="saving">
        <a-alert v-if="draft.providers.length === 0" class="ai-policy-note" type="info" show-icon
          :message="tx('首次设置可先保存网络策略，测试供应商连接后再选择默认模型。备用模型可以留空。')" />
        <div class="ai-fields">
          <a-form-item :label="tx('启用智能助手')"><a-switch v-model:checked="draft.policy.enabled" /></a-form-item>
          <a-form-item :label="tx('网络策略')">
            <a-radio-group v-model:value="draft.policy.networkMode" :options="networkOptions" />
          </a-form-item>
          <a-form-item :label="tx('允许回答网关之外的问题')">
            <a-switch v-model:checked="draft.policy.allowGeneralChat" :aria-label="tx('允许回答网关之外的问题')" />
          </a-form-item>
          <a-form-item :label="tx('自动生成报警摘要')"><a-switch v-model:checked="draft.policy.autoAlarmSummary" /></a-form-item>
          <a-form-item :label="tx('诊断默认模型')"><a-select v-model:value="draft.policy.diagnosisModelId" allow-clear :options="modelOptions" /></a-form-item>
          <a-form-item :label="tx('诊断备用模型')"><a-select v-model:value="draft.policy.diagnosisFallbackId" allow-clear :options="modelOptions" /></a-form-item>
          <a-form-item :label="tx('报警默认模型')"
            :extra="draft.policy.autoAlarmSummary && !draft.policy.alarmModelId ? tx('选择报警默认模型后开始生成摘要。') : undefined">
            <a-select v-model:value="draft.policy.alarmModelId" allow-clear :options="modelOptions" />
          </a-form-item>
          <a-form-item :label="tx('报警备用模型')"><a-select v-model:value="draft.policy.alarmFallbackId" allow-clear :options="modelOptions" /></a-form-item>
          <a-form-item :label="tx('最大并发请求数')"><a-input-number v-model:value="draft.policy.concurrency" :min="1" :max="16" :precision="0" /></a-form-item>
          <a-form-item :label="tx('每分钟请求上限')"><a-input-number v-model:value="draft.policy.maxRequestsPerMinute" :min="1" :max="600" :precision="0" /></a-form-item>
          <a-form-item :label="tx('历史查询上限（分钟）')"><a-input-number v-model:value="draft.policy.maxHistoryMinutes" :min="1" :max="10080" :precision="0" /></a-form-item>
        </div>
        <a-alert v-if="draft.policy.networkMode === 'cloud'" type="warning" show-icon
          :message="tx('云端模型可接收问题和当前账号有权访问的业务数据。模型输入会排除凭据、私钥、证书和签名材料。')" />
      </a-form>
    </a-card>

    <a-card v-if="draft" class="panel-card" size="small" :title="tx('模型供应商')">
      <template #extra>
          <a-button type="primary" :disabled="saving || draft.providers.length >= 32" @click="editProvider()"><template #icon><PlusOutlined /></template>{{ tx('添加供应商') }}</a-button>
      </template>
      <a-table size="small" :data-source="draft.providers" :columns="providerColumns" row-key="id" :scroll="{ x: 790 }" :pagination="false">
        <template #bodyCell="{ column, record }">
          <template v-if="column.key === 'scope'">{{ tx(record.scope === 'cloud' ? '云端' : '本地') }}</template>
          <a-tag v-else-if="column.key === 'enabled'" :color="record.enabled ? 'green' : undefined">{{ tx(record.enabled ? '启用' : '停用') }}</a-tag>
          <div v-else-if="column.key === 'capabilities'">
            <a-tag v-for="key in capabilityKeys.filter(key => record.capabilities[key])" :key="key">{{ tx(capabilityLabels[key]) }}</a-tag>
          </div>
          <a-space v-else-if="column.key === 'actions'">
            <a-button type="link" size="small" :disabled="saving" @click="editProvider(record)">{{ tx('编辑') }}</a-button>
            <a-popconfirm :title="tx('删除此供应商？')" @confirm="removeProvider(record.id)">
              <a-button type="link" size="small" danger :disabled="saving">{{ tx('删除') }}</a-button>
            </a-popconfirm>
          </a-space>
        </template>
      </a-table>
    </a-card>

    <a-card v-if="draft" class="panel-card" size="small" :title="tx('近期模型调用')">
      <template #extra><a-button :loading="usageLoading" @click="refreshUsage">{{ tx('刷新') }}</a-button></template>
      <a-alert v-if="usageError" type="error" show-icon :message="tx(usageError)" />
      <a-table size="small" :data-source="usage" :columns="usageColumns" :row-key="usageKey" :scroll="{ x: 710 }" :pagination="{ pageSize: 10 }">
        <template #bodyCell="{ column, record }">
          <template v-if="column.key === 'at'">{{ formatDateTime(record.at) }}</template>
          <template v-else-if="column.key === 'elapsed'">{{ record.elapsedMs }} ms</template>
          <template v-else-if="column.key === 'tokens'">{{ record.inputTokens ?? '—' }} / {{ record.outputTokens ?? '—' }}</template>
        </template>
      </a-table>
    </a-card>

    <a-collapse v-if="draft" v-model:active-key="openPanels">
      <a-collapse-panel key="knowledge" :header="tx('知识库')">
        <AiKnowledgePanel v-if="openPanels.includes('knowledge')" can-manage />
      </a-collapse-panel>
    </a-collapse>
        </div>
      </a-tab-pane>
      <a-tab-pane key="mcp" :tab="tx('MCP 工具')">
        <AiMcpPanel :can-manage="canInstallPlugins" />
      </a-tab-pane>
    </a-tabs>

    <a-modal v-model:open="editorOpen" :title="tx(editingExisting ? '编辑供应商' : '添加供应商')"
      width="min(1100px, calc(100vw - 32px))" wrap-class-name="ai-provider-modal" centered
      :ok-text="tx('应用')" :cancel-text="tx('取消')" :mask-closable="false" @ok="applyProvider" @after-close="clearEditor">
      <a-form layout="vertical" :disabled="testing">
        <div class="ai-provider-fields">
          <a-form-item :label="tx('供应商预设')">
            <a-select :value="editor.presetId || undefined" :options="presetOptions" show-search option-filter-prop="label" @change="choosePreset" />
          </a-form-item>
          <a-form-item :label="tx('名称')" required><a-input v-model:value="editor.name" :maxlength="100" /></a-form-item>
          <a-form-item :label="tx('调用协议')" required><a-select v-model:value="editor.protocol" :options="protocolOptions" /></a-form-item>
          <a-form-item :label="tx('范围')"><a-select v-model:value="editor.scope" :options="scopeOptions" /></a-form-item>
          <a-form-item :label="tx('模型标识')" required><a-input v-model:value="editor.model" :maxlength="240" /></a-form-item>
          <a-form-item :label="tx('服务地址')" required><a-input v-model:value="editor.endpoint" placeholder="https://" /></a-form-item>
          <a-form-item :label="tx('认证方式')"><a-select v-model:value="editor.authType" :options="authOptions" /></a-form-item>
          <a-form-item :label="tx('超时（秒）')"><a-input-number v-model:value="editor.timeoutSeconds" :min="2" :max="300" :precision="0" /></a-form-item>
        </div>
        <a-form-item v-if="editor.scope === 'cloud'" :label="tx('出站代理地址')"
          :extra="tx('填写网关主机可访问的 HTTP 或 HTTPS 代理地址。留空时直连。')">
          <a-input v-model:value="editor.proxyUrl" :aria-label="tx('出站代理地址')" placeholder="http://127.0.0.1:7897"
            inputmode="url" autocomplete="off" spellcheck="false" :maxlength="512" allow-clear />
        </a-form-item>
        <div class="ai-provider-options">
          <a-form-item :label="tx('凭据')" :extra="tx(editor.hasSecret ? '已保存凭据，留空以保留。' : '凭据可以是密钥或供应商要求的 JSON。')">
            <a-textarea v-if="multilineSecret" v-model:value="editor.secret" autocomplete="off" spellcheck="false" :auto-size="{ minRows: 2, maxRows: 5 }" :maxlength="24000" :disabled="editor.clearSecret" />
            <a-input-password v-else v-model:value="editor.secret" autocomplete="new-password" :maxlength="24000" :disabled="editor.clearSecret" />
            <a-space wrap class="ai-credential-options">
              <a-checkbox v-model:checked="multilineSecret">{{ tx('输入多行凭据') }}</a-checkbox>
              <a-checkbox v-if="editor.hasSecret" v-model:checked="editor.clearSecret">{{ tx('清除已保存凭据') }}</a-checkbox>
            </a-space>
          </a-form-item>
          <a-form-item :label="tx('供应商参数（JSON）')" :extra="tx('支持的参数包括 project、location、region、accessKeyId、apiVersion、maxTokens、temperature 和 includeUsage。')">
            <a-textarea v-model:value="optionsText" :auto-size="{ minRows: 2, maxRows: 5 }" spellcheck="false" placeholder='{"location":"global"}' />
          </a-form-item>
        </div>
        <div class="ai-provider-options">
          <a-form-item :label="tx('能力')">
            <a-checkbox-group v-model:value="selectedCapabilities" :options="capabilityOptions" />
          </a-form-item>
          <a-form-item v-if="thinkingOptions.length" :label="tx('深度思考接口')" :extra="tx('已识别的模型会自动选择接口。自定义连接按服务商支持的接口选择。')">
            <a-select v-model:value="thinkingProfile" allow-clear :options="thinkingOptions" :placeholder="tx('自动识别')" />
          </a-form-item>
        </div>
        <div class="ai-provider-actions">
          <a-checkbox v-model:checked="editor.enabled">{{ tx('启用') }}</a-checkbox>
          <a-button :disabled="!!cloudTestBlock" :loading="testing" @click="testProvider">{{ tx('测试连接') }}</a-button>
        </div>
        <a-alert v-if="cloudTestBlock" class="ai-test-result" type="warning" show-icon :message="tx(cloudTestBlock)" />
      </a-form>
      <a-alert v-if="editorError" class="ai-test-result" type="error" show-icon :message="tx(editorError)" />
      <a-alert v-if="testResult" class="ai-test-result" type="success" show-icon
        :message="`${tx('连接测试通过')} · ${testResult.model} · ${testResult.elapsedMs} ms`" :description="testResult.reply" />
    </a-modal>
  </section>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, toRaw, watch } from 'vue'
import { PlusOutlined } from '@ant-design/icons-vue'
import {
  loadAiConfig, loadAiPresets, loadAiUsage, saveAiConfig, testAiProvider,
  type AiCapabilities, type AiConfig, type AiPreset, type AiProvider, type AiUsage
} from '../aiApi'
import { tx } from '../i18n'
import { formatDateTime } from '../utils/format'
import { usePermissions, PERMISSIONS } from '../utils/permissions'
import AiKnowledgePanel from './AiKnowledgePanel.vue'
import AiMcpPanel from './AiMcpPanel.vue'

const props = defineProps<{ canInstallPlugins: boolean; mcpRequest?: number }>()
const { hasPermission } = usePermissions()
const canCloud = computed(() => hasPermission(PERMISSIONS.aiCloud))
const tab = ref('models')
watch(() => props.mcpRequest, request => { if (request) tab.value = 'mcp' }, { immediate: true })
const loading = ref(false)
const saving = ref(false)
const error = ref('')
const presets = ref<AiPreset[]>([])
const saved = ref<AiConfig>()
const draft = ref<AiConfig>()
const dirty = computed(() => JSON.stringify(draft.value) !== JSON.stringify(saved.value))
const usage = ref<AiUsage[]>([])
const usageLoading = ref(false)
const usageError = ref('')
const openPanels = ref<string[]>([])
const editorOpen = ref(false)
const editor = ref(emptyProvider())
const cloudTestBlock = computed(() => {
  if (editor.value.scope !== 'cloud') return ''
  if (!canCloud.value) return '当前账号缺少「使用云端模型」权限。'
  if (saved.value?.policy.networkMode === 'cloud') return ''
  return draft.value?.policy.networkMode === 'cloud'
    ? '「允许云端」尚未保存。请点击「应用」返回页面，再点击「保存配置」。'
    : '请点击「应用」返回页面，在「模型策略」的「网络策略」中选择「允许云端」，然后点击「保存配置」。'
})
const editingExisting = ref(false)
const optionsText = ref('')
const thinkingProfile = ref<string>()
const multilineSecret = ref(false)
const editorError = ref('')
const testing = ref(false)
const testResult = ref<Awaited<ReturnType<typeof testAiProvider>>>()
const pageRequest = new AbortController()
let testRequest: AbortController | undefined
watch([editor, optionsText, thinkingProfile], () => { testResult.value = undefined }, { deep: true })
watch(() => editor.value.scope, scope => {
  if (scope === 'local') editor.value.proxyUrl = undefined
})

const capabilityLabels: Record<Exclude<keyof AiCapabilities, 'thinking'>, string> = {
  stream: '流式输出', tools: '工具调用', json: '结构化 JSON', vision: '视觉'
}
const capabilityKeys = Object.keys(capabilityLabels) as (keyof typeof capabilityLabels)[]
const capabilityOptions = computed(() => capabilityKeys.map(value => ({ value, label: tx(capabilityLabels[value]) })))
const selectedCapabilities = computed({
  get: () => capabilityKeys.filter(key => editor.value.capabilities[key]),
  set: (selected) => { for (const key of capabilityKeys) editor.value.capabilities[key] = selected.includes(key) }
})
const categoryLabels: Record<string, string> = { domestic: '国内云端', international: '国际云端', local: '本地', enterprise: '企业平台' }
const scopeOptions = computed(() => [{ value: 'local', label: tx('本地') }, { value: 'cloud', label: tx('云端') }])
const networkOptions = computed(() => [{ value: 'local', label: tx('仅内网') }, { value: 'cloud', label: tx('允许云端') }])
const modelOptions = computed(() => (draft.value?.providers ?? []).map(provider => ({
  value: provider.id, label: `${provider.name} · ${provider.model}`, disabled: !provider.enabled || (provider.scope === 'cloud' && draft.value?.policy.networkMode === 'local')
})))
const presetOptions = computed(() => [{ value: 'custom', label: tx('自定义') }, ...Object.entries(categoryLabels).map(([category, label]) => ({
  label: tx(label), options: presets.value.filter(preset => preset.category === category).map(preset => ({ value: preset.id, label: preset.name }))
})).filter(group => group.options.length), ...presets.value.filter(preset => !preset.category || !(preset.category in categoryLabels))
  .map(preset => ({ value: preset.id, label: preset.name }))])
const protocolOptions = ['openai-chat', 'openai-responses', 'anthropic-messages', 'gemini', 'vertex-gemini', 'azure-openai', 'bedrock-converse']
  .map(value => ({ value, label: value }))
const thinkingProfiles: Record<string, string[]> = {
  'openai-chat': ['deepseek', 'qwen', 'chat-thinking', 'template-thinking', 'openai-effort'],
  'openai-responses': ['openai-effort'],
  'azure-openai': ['openai-effort'],
  'gemini': ['gemini-budget'],
  'vertex-gemini': ['gemini-budget'],
  'anthropic-messages': ['claude-adaptive']
}
const thinkingOptions = computed(() => (thinkingProfiles[editor.value.protocol] ?? []).map(value => ({ value, label: value })))
watch(() => editor.value.protocol, () => {
  if (thinkingProfile.value && !thinkingOptions.value.some(option => option.value === thinkingProfile.value))
    thinkingProfile.value = undefined
})
const authLabels: Record<string, string> = { bearer: 'Bearer', 'api-key': 'API Key', none: '无认证', 'google-oauth': 'Google OAuth', 'aws-sigv4': 'AWS SigV4', 'azure-api-key': 'Azure API Key' }
const authOptions = computed(() => Object.entries(authLabels).map(([value, label]) => ({ value, label: tx(label) })))
const providerColumns = computed(() => [
  { title: tx('名称'), dataIndex: 'name', width: 135 }, { title: tx('模型标识'), dataIndex: 'model', width: 180 },
  { title: tx('范围'), key: 'scope', width: 90 }, { title: tx('状态'), key: 'enabled', width: 83 },
  { title: tx('能力'), key: 'capabilities', width: 190 }, { title: tx('操作'), key: 'actions', width: 116 }
])
const usageColumns = computed(() => [
  { title: tx('时间'), key: 'at', width: 165 }, { title: tx('供应商'), dataIndex: 'provider', width: 110 },
  { title: tx('模型'), dataIndex: 'model', width: 130 }, { title: tx('耗时'), key: 'elapsed', width: 90 },
  { title: tx('输入 / 输出令牌'), key: 'tokens', width: 150 }, { title: tx('状态'), dataIndex: 'status', width: 95 }
])
const usageKey = (row: AiUsage) => [row.at, row.provider, row.model, row.elapsedMs].join('/')

onMounted(() => { void load(); void refreshUsage() })
onBeforeUnmount(() => { pageRequest.abort(); testRequest?.abort() })

async function load() {
  loading.value = true
  error.value = ''
  try {
    const [config, catalog] = await Promise.all([loadAiConfig(pageRequest.signal), loadAiPresets(pageRequest.signal)])
    saved.value = config
    presets.value = catalog
    reset()
  } catch (cause) {
    if (!pageRequest.signal.aborted) error.value = errorMessage(cause)
  } finally { loading.value = false }
}

function reset() {
  if (saved.value) draft.value = structuredClone(toRaw(saved.value))
  error.value = ''
}

function emptyProvider(): AiProvider {
  return {
    id: '', name: '', presetId: 'custom', model: '', endpoint: '', protocol: 'openai-chat', scope: 'local', authType: 'none',
    enabled: true, timeoutSeconds: 60, options: {}, capabilities: { stream: true, tools: false, json: false, vision: false }
  }
}

async function save() {
  if (!draft.value || saving.value || !dirty.value) return
  const policy = draft.value.policy
  if ([[policy.concurrency, 16], [policy.maxRequestsPerMinute, 600], [policy.maxHistoryMinutes, 10080]].some(([value, max]) =>
    !Number.isInteger(value) || value < 1 || value > max)) {
    error.value = '请填写有效的策略限制。'
    return
  }
  saving.value = true
  error.value = ''
  try {
    saved.value = await saveAiConfig(draft.value)
    reset()
  } catch (cause) { error.value = errorMessage(cause) }
  finally { saving.value = false }
}

async function refreshUsage() {
  if (usageLoading.value) return
  usageLoading.value = true
  usageError.value = ''
  try { usage.value = await loadAiUsage(pageRequest.signal) }
  catch (cause) { if (!pageRequest.signal.aborted) usageError.value = errorMessage(cause) }
  finally { usageLoading.value = false }
}

function editProvider(provider?: AiProvider) {
  editingExisting.value = !!provider
  editor.value = provider ? structuredClone(toRaw(provider)) : {
    ...emptyProvider(), id: Array.from(crypto.getRandomValues(new Uint32Array(4)), value => value.toString(16).padStart(8, '0')).join('')
  }
  const { thinkingProfile: profile, ...options } = editor.value.options ?? {}
  thinkingProfile.value = profile
  optionsText.value = JSON.stringify(options, null, 2)
  multilineSecret.value = false
  editorError.value = ''
  testResult.value = undefined
  editorOpen.value = true
}

function choosePreset(id: string) {
  editor.value.presetId = id
  editor.value.proxyUrl = undefined
  const preset = presets.value.find(item => item.id === id)
  if (!preset) return
  Object.assign(editor.value, {
    name: preset.name, endpoint: preset.endpoint, scope: preset.scope,
    protocol: preset.protocol, authType: preset.authType, capabilities: { ...preset.capabilities }, secret: undefined
  })
  optionsText.value = '{}'
  thinkingProfile.value = undefined
}

function editorPayload(): AiProvider {
  const provider = structuredClone(toRaw(editor.value))
  provider.name = provider.name.trim()
  provider.endpoint = provider.endpoint.trim()
  provider.model = provider.model.trim()
  if (!provider.name || !provider.endpoint || !provider.model || !Number.isInteger(provider.timeoutSeconds) || provider.timeoutSeconds < 2 || provider.timeoutSeconds > 300) {
    throw new Error('请填写名称、服务地址、模型标识和有效超时。')
  }
  const proxyUrl = provider.scope === 'cloud' ? provider.proxyUrl?.trim() : undefined
  if (proxyUrl) {
    let proxy: URL | undefined
    try { proxy = new URL(proxyUrl) } catch { /* Report invalid addresses below. */ }
    if (!proxy || !/^https?:\/\//i.test(proxyUrl) || proxy.username || proxy.password || proxy.port === '0' ||
        proxy.pathname !== '/' || proxy.search || proxy.hash) {
      throw new Error('请填写不带凭据、路径或参数的 HTTP 或 HTTPS 代理地址。')
    }
    provider.proxyUrl = proxyUrl
  } else delete provider.proxyUrl
  try {
    const options: unknown = JSON.parse(optionsText.value || '{}')
    if (!options || typeof options !== 'object' || Array.isArray(options) || Object.values(options).some(value => typeof value !== 'string')) throw new Error()
    provider.options = options as Record<string, string>
  } catch { throw new Error('供应商参数必须是值为字符串的 JSON 对象。') }
  if ('thinkingProfile' in provider.options) throw new Error('请在「深度思考接口」选项中设置此参数。')
  if (thinkingProfile.value) provider.options.thinkingProfile = thinkingProfile.value
  if (provider.clearSecret || !provider.secret?.trim()) delete provider.secret
  return provider
}

function applyProvider() {
  if (!draft.value || testing.value) return
  try {
    const provider = editorPayload()
    const index = draft.value.providers.findIndex(item => item.id === provider.id)
    if (index < 0) draft.value.providers.push(provider)
    else draft.value.providers[index] = provider
    editorOpen.value = false
  } catch (cause) { editorError.value = errorMessage(cause) }
}

function removeProvider(id: string) {
  if (!draft.value || saving.value) return
  draft.value.providers = draft.value.providers.filter(provider => provider.id !== id)
  for (const key of ['diagnosisModelId', 'diagnosisFallbackId', 'alarmModelId', 'alarmFallbackId'] as const) {
    if (draft.value.policy[key] === id) draft.value.policy[key] = null
  }
}

async function testProvider() {
  if (testing.value || cloudTestBlock.value) return
  testing.value = true
  editorError.value = ''
  testResult.value = undefined
  const request = testRequest = new AbortController()
  try { testResult.value = await testAiProvider(editorPayload(), request.signal) }
  catch (cause) { if (!request.signal.aborted) editorError.value = errorMessage(cause) }
  finally { if (!request.signal.aborted) testing.value = false }
}

function clearEditor() {
  testRequest?.abort()
  testing.value = false
  editor.value = emptyProvider()
  optionsText.value = ''
  thinkingProfile.value = undefined
  testResult.value = undefined
}

function errorMessage(cause: unknown) { return cause instanceof Error ? cause.message : '请求失败' }
</script>

<style scoped>
.ai-config { display: grid; align-content: start; gap: 12px; min-width: 0; }
.ai-fields { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); column-gap: 16px; }
.ai-provider-fields, .ai-provider-options { display: grid; gap: 0 16px; }
.ai-provider-fields { grid-template-columns: repeat(4, minmax(0, 1fr)); }
.ai-provider-options { grid-template-columns: repeat(2, minmax(0, 1fr)); }
.ai-provider-fields :deep(.ant-form-item), .ai-provider-options :deep(.ant-form-item) { min-width: 0; margin-bottom: 12px; }
.ai-credential-options { margin-top: 6px; }
.ai-provider-actions { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
.ai-policy-note { margin-bottom: 12px; }
.ai-test-result { margin-top: 12px; overflow-wrap: anywhere; }
@media (max-width: 720px) { .ai-fields { grid-template-columns: minmax(0, 1fr); } }
@media (max-width: 880px) { .ai-provider-fields { grid-template-columns: repeat(2, minmax(0, 1fr)); } }
@media (max-width: 600px) { .ai-provider-options { grid-template-columns: minmax(0, 1fr); } }
@media (max-width: 420px) { .ai-provider-fields { grid-template-columns: minmax(0, 1fr); } }
</style>

<style>
.ai-provider-modal .ant-modal-content { display: flex; flex-direction: column; max-height: calc(100dvh - 32px); }
.ai-provider-modal .ant-modal-header, .ai-provider-modal .ant-modal-footer { flex: none; }
.ai-provider-modal .ant-modal-body { min-height: 0; max-height: none; padding-right: 0; overflow: auto; }
</style>
