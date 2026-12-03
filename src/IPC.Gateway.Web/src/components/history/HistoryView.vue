<template>
  <section class="history-view">
    <a-tabs v-model:active-key="tab" class="history-tabs" :animated="false">
      <a-tab-pane key="settings" :tab="tx('历史库配置')">
        <div class="history-settings">
          <HistoryStatusBar :config="draft" :status="status" />
          <div class="history-toolbar">
            <div>
              <h3>{{ tx('历史库与边缘处理配置') }}</h3>
              <span>{{ dirty ? tx('有未保存修改') : tx('配置已同步') }}</span>
            </div>
            <div class="history-toolbar__actions">
              <a-button :disabled="saving || !dirty" @click="resetDraft">{{ tx('重置') }}</a-button>
              <a-button type="primary" :loading="saving" :disabled="!canSave" @click="submit">{{ tx('保存配置') }}</a-button>
            </div>
          </div>
          <HistoryBaseForm :config="draft" :disabled="!canSave" />
          <HistoryProcessingTabs :config="draft" :disabled="!canSave" />
          <HistoryStoragePane :config="draft" :disabled="!canSave" />
        </div>
      </a-tab-pane>
      <a-tab-pane key="records" :tab="tx('点位历史')">
        <HistoryRecordsView :active="tab === 'records'" :enabled="history?.enabled" :project="project"
          :ai-evidence="aiEvidence?.kind === 'history' ? aiEvidence : undefined" />
      </a-tab-pane>
      <a-tab-pane key="trend" :tab="trendText('点位曲线')">
        <HistoryTrendView :active="tab === 'trend'" :enabled="history?.enabled" />
      </a-tab-pane>
      <a-tab-pane key="alarms" :tab="tx('报警记录')">
        <AlarmHistoryPanel :active="tab === 'alarms'" :ai-evidence="aiEvidence?.kind === 'alarm' ? aiEvidence : undefined"
          @ask-assistant="emit('askAssistant', $event)" />
      </a-tab-pane>
    </a-tabs>
  </section>
</template>

<script setup lang="ts">
import { notify } from '../../utils/ui'
import { tx } from '../../i18n'
import { nextTick, reactive, ref, watch } from 'vue'

import type { HistoryConfig, HistoryRuntimeStatus, ProjectConfig } from '../../api'
import type { AiContext, AiEvidence } from '../../aiApi'
import HistoryBaseForm from './HistoryBaseForm.vue'
import AlarmHistoryPanel from './AlarmHistoryPanel.vue'
import HistoryRecordsView from './HistoryRecordsView.vue'
import HistoryTrendView from './HistoryTrendView.vue'
import { trendText } from './historyTrendText'
import HistoryProcessingTabs from './HistoryProcessingTabs.vue'
import HistoryStoragePane from './HistoryStoragePane.vue'
import HistoryStatusBar from './HistoryStatusBar.vue'
import {
  cloneHistoryConfig,
  createDefaultHistoryConfig,
  normalizeHistoryConfig,
  parseAggregationMethods
} from './historyModel'

const props = withDefaults(
  defineProps<{
    history: HistoryConfig | null
    status?: HistoryRuntimeStatus
    saving?: boolean
    canSave?: boolean
    project?: ProjectConfig | null
    aiEvidence?: AiEvidence
  }>(),
  {
    saving: false,
    canSave: true
  }
)

const emit = defineEmits<{
  'persist-history': [config: HistoryConfig]
  askAssistant: [context: AiContext]
}>()

const draft = reactive(createDefaultHistoryConfig())
const dirty = ref(false)
const tab = ref('settings')
watch(() => props.aiEvidence, item => {
  if (item) tab.value = item.kind === 'alarm' ? 'alarms' : 'records'
}, { immediate: true })
let syncing = false

watch(
  () => props.history,
  (value) => {
    if (!dirty.value) syncDraft(value)
  },
  { immediate: true, deep: true }
)

watch(
  draft,
  () => {
    if (!syncing) dirty.value = true
  },
  { deep: true }
)

function syncDraft(value: HistoryConfig | null) {
  syncing = true
  const next = normalizeHistoryConfig(value)
  draft.enabled = next.enabled
  draft.directory = next.directory
  draft.retentionDays = next.retentionDays
  draft.maxViewRecords = next.maxViewRecords
  draft.dataProcessing = next.dataProcessing
  draft.storage = next.storage
  dirty.value = false
  nextTick(() => {
    syncing = false
  })
}

function resetDraft() {
  syncDraft(props.history)
}

function submit() {
  if (!props.canSave) {
    notify.warning('当前用户没有保存历史库配置权限')
    return
  }

  const error = validateDraft()
  if (error) {
    notify.warning(error)
    return
  }

  dirty.value = false
  emit('persist-history', cloneHistoryConfig(draft))
}

function validateDraft() {
  const directory = draft.directory.trim()
  if (!directory) return '请填写历史库保存目录'
  if (draft.retentionDays < 1 || draft.retentionDays > 3650) return '保留天数必须在 1 到 3650 之间'
  if (draft.maxViewRecords < 50 || draft.maxViewRecords > 10000) return '最大查询条数必须在 50 到 10000 之间'
  if (draft.storage.hotRetentionDays < 1 || draft.storage.hotRetentionDays > 3650)
    return '热数据保留天数必须在 1 到 3650 之间'
  if (draft.storage.coldRetentionDays < draft.storage.hotRetentionDays || draft.storage.coldRetentionDays > 3650)
    return '冷数据保留天数必须大于等于热数据保留天数，且不超过 3650'
  if (draft.storage.tieringEnabled && !draft.storage.coldDirectory.trim()) return '启用冷热分层时必须填写冷数据目录'
  if (draft.storage.compressionEnabled && draft.storage.compressAfterDays < 0) return '压缩等待天数不能小于 0'
  if (
    draft.storage.autoCleanupEnabled &&
    (draft.storage.cleanupIntervalHours < 1 || draft.storage.cleanupIntervalHours > 720)
  )
    return '自动清理间隔必须在 1 到 720 小时之间'
  const { valueFileSegmentMegabytes, maxStorageMegabytes } = draft.storage
  if (!Number.isInteger(valueFileSegmentMegabytes) || valueFileSegmentMegabytes < 1 || valueFileSegmentMegabytes > 1048576)
    return '点位历史单文件分卷大小必须是 1 到 1048576 之间的整数（MiB）'
  if (!Number.isInteger(maxStorageMegabytes) || maxStorageMegabytes < 0 || maxStorageMegabytes > 1048576)
    return '历史文件总容量上限必须是 0 到 1048576 之间的整数（MiB）'

  const processing = draft.dataProcessing
  if (!processing.enabled) return ''
  if (processing.compressionEnabled && processing.compressionTolerance < 0) return '压缩容差不能小于 0'
  if (processing.downsamplingEnabled && processing.downsamplingIntervalMs <= 0)
    return '启用降采样时必须填写大于 0 的采样间隔'
  if (processing.alignmentEnabled && processing.alignmentIntervalMs <= 0)
    return '启用时间对齐时必须填写大于 0 的对齐间隔'
  if (processing.fillEnabled && resolveFillIntervalMs() <= 0)
    return '启用补点时必须填写补点间隔，或启用对齐/降采样/聚合间隔'
  if (processing.fillMaxGapSeconds < 0 || processing.fillMaxGapSeconds > 86400)
    return '最大补点间隔必须在 0 到 86400 秒之间'
  if (processing.maxSyntheticPointsPerInput < 1 || processing.maxSyntheticPointsPerInput > 10000)
    return '单次最大生成点数必须在 1 到 10000 之间'
  if (processing.aggregationEnabled && processing.aggregationIntervalSeconds <= 0)
    return '启用聚合时必须填写大于 0 的聚合窗口'
  if (processing.aggregationEnabled && parseAggregationMethods(processing.aggregationMethods).length === 0)
    return '请至少选择一种聚合方法'
  return ''
}

function resolveFillIntervalMs() {
  const processing = draft.dataProcessing
  if (processing.fillIntervalMs > 0) return processing.fillIntervalMs
  if (processing.alignmentEnabled && processing.alignmentIntervalMs > 0) return processing.alignmentIntervalMs
  if (processing.downsamplingEnabled && processing.downsamplingIntervalMs > 0) return processing.downsamplingIntervalMs
  if (processing.aggregationEnabled && processing.aggregationIntervalSeconds > 0)
    return processing.aggregationIntervalSeconds * 1000
  return 0
}
</script>

<style scoped>
.history-view {
  height: 100%;
  min-height: 340px;
}

.history-tabs {
  height: 100%;
}
.history-tabs > :deep(.ant-tabs-nav) {
  margin-bottom: 10px;
}
.history-tabs > :deep(.ant-tabs-content-holder) {
  min-height: 0;
}
.history-tabs > :deep(.ant-tabs-content-holder > .ant-tabs-content),
.history-tabs > :deep(.ant-tabs-content-holder > .ant-tabs-content > .ant-tabs-tabpane-active) {
  height: 100%;
}
.history-settings {
  display: grid;
  gap: 16px;
  height: 100%;
  overflow: auto;
  align-content: start;
}

.history-toolbar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 14px;
  padding: 16px 18px;
  border: 1px solid #e2e8f0;
  border-radius: 8px;
  background: #ffffff;
}

.history-toolbar h3 {
  margin: 0 0 4px;
  color: #172033;
  font-size: calc(16px + 1pt);
}

.history-toolbar span {
  color: #64748b;
  font-size: calc(13px + 1pt);
}

.history-toolbar__actions {
  display: flex;
  flex-wrap: nowrap;
  gap: 8px;
}

@media (max-width: 720px) {
  .history-toolbar {
    align-items: stretch;
    flex-direction: column;
  }

  .history-toolbar__actions {
    justify-content: flex-end;
  }
}
</style>
