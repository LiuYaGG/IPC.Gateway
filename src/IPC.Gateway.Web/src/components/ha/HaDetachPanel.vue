<template>
  <section class="ha-detach">
    <div class="ha-toolbar ha-heading">
      <h3>{{ tx('恢复普通单机运行') }}</h3>
      <a-button danger :disabled="!!blocked || sending" @click="openDialog">{{ tx('解除组网') }}</a-button>
    </div>
    <p>{{ tx('解除后保留本机业务配置和数据，归档旧组网身份。手动重启本机网关服务后生效。') }}</p>
    <p v-if="blocked" class="ha-note">{{ blocked }}</p>
    <p v-else class="ha-note">{{ formatMessage('请使用本机网关管理地址直连节点 {0}。',[state?.nodeId]) }}</p>
    <a-alert v-if="actionError" type="warning" show-icon :message="haLabel(actionError)" />
    <a-modal centered :open="!!dialog" :title="tx('确认解除组网')" :ok-text="tx('确认解除组网')" :cancel-text="tx('取消')"
      :ok-button-props="{danger:true,disabled:!canSubmit}" :confirm-loading="sending" :cancel-button-props="{disabled:sending}"
      :closable="!sending" :mask-closable="false" @cancel="closeDialog" @ok="submit">
      <div v-if="dialog" class="ha-detach-confirm">
        <strong>{{ tx('单机业务节点') }} {{ dialog.nodeId }}</strong>
        <a-alert type="warning" show-icon :message="formatMessage('请保持网关 {0} 停机并隔离，避免两台网关同时采集或写入 PLC。',[peer])"
          :description="tx('解除后保留本机业务配置和数据，归档旧组网身份。手动重启本机网关服务后生效。')" />
        <span>{{ tx('重新组网时，本机将作为新集群的 A。请为 B 和 C 创建全新身份，不要复用旧组网目录。') }}</span>
        <a-checkbox v-model:checked="peerIsolated" :disabled="sending || stale">
          {{ formatMessage('我已停止并隔离网关 {0}，不会再以旧组网身份启动它。',[peer]) }}
        </a-checkbox>
        <label>{{ tx('请输入本机节点 ID 确认') }}
          <a-input v-model:value="confirmNodeId" :maxlength="8" :disabled="sending || stale" autocomplete="off"
            :placeholder="formatMessage('必须与当前节点 {0} 完全一致。',[dialog.nodeId])" />
        </label>
        <a-alert v-if="stale" type="warning" show-icon :message="tx('状态已变化，请关闭窗口并重新确认。')" />
      </div>
    </a-modal>
  </section>
</template>
<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { formatMessage, tx } from '../../i18n'
import { HttpRequestError, NetworkRequestError } from '../../api'
import { haLabel, haSend, newHaId, type HaClusterSwitch, type HaDetachRequest, type HaDetachStatus, type HaStatus } from '../../haApi'

const props=defineProps<{
  state?:HaDetachStatus
  error:string
  status:HaStatus|null
  switchState?:HaClusterSwitch
  locked:boolean
  active:boolean
  scope:string
}>()
const emit=defineEmits<{changed:[state?:HaDetachStatus]}>()
const dialog=ref<{nodeId:string;generation:string;scope:string;operationId:string}>()
const peer=computed(()=>dialog.value?.nodeId==='A'?'B':'A')
const confirmNodeId=ref(''),peerIsolated=ref(false),sending=ref(false),actionError=ref(''),awaitingRefresh=ref(false)
const controller=new AbortController()
const blocked=computed(()=>{
  if(props.error)return props.error
  const state=props.state, mode=props.switchState
  if(state?.state!=='Available')return haLabel(state?.reasonCode || 'HA_DETACH_REQUIRE_STANDALONE')
  if(!props.active || props.locked || awaitingRefresh.value)return tx('请等待当前请求完成。')
  if(props.status?.disaster?.active)return haLabel('HA_UPDATE_DISASTER_ACTIVE')
  // Only the detach endpoint can verify the persisted standalone grant when quorum is offline.
  if(!state.generation || !['A','B'].includes(state.nodeId) || (props.status && props.status.connectedNode!==state.nodeId) ||
    (mode && mode.phase!=='Unknown' && (mode.phase!=='Disabled' || mode.standaloneNode!==state.nodeId || mode.generation!==state.generation)))
    return haLabel('HA_DETACH_CLUSTER_CHANGED')
  return ''
})
const stale=computed(()=>!!dialog.value && (!!blocked.value || dialog.value.nodeId!==props.state?.nodeId ||
  dialog.value.generation!==props.state?.generation || dialog.value.scope!==props.scope))
const canSubmit=computed(()=>!!dialog.value && !stale.value && !sending.value && peerIsolated.value && confirmNodeId.value===dialog.value.nodeId)
function openDialog(){
  if(blocked.value || sending.value || !props.state)return
  confirmNodeId.value='';peerIsolated.value=false;actionError.value=''
  dialog.value={nodeId:props.state.nodeId,generation:props.state.generation,scope:props.scope,operationId:newHaId()}
}
function closeDialog(){if(!sending.value)dialog.value=undefined}
watch(()=>props.active,active=>{if(!active)closeDialog()})
watch(stale,value=>{if(value){confirmNodeId.value='';peerIsolated.value=false}})
watch(()=>props.state,()=>{awaitingRefresh.value=false})
async function submit(){
  const pending=dialog.value
  if(!pending || !canSubmit.value)return
  sending.value=true
  try{
    const request:HaDetachRequest={operationId:pending.operationId,confirmNodeId:confirmNodeId.value,generation:pending.generation,peerIsolated:true}
    const next=await haSend<HaDetachStatus>('detach',request,'POST',controller.signal)
    if(!controller.signal.aborted)emit('changed',next)
  }catch(e){
    if(controller.signal.aborted)return
    awaitingRefresh.value=true
    actionError.value=e instanceof NetworkRequestError ? '解除组网请求的结果尚未确认，请刷新并核对当前状态。' :
      e instanceof HttpRequestError && e.code?.startsWith('HA_') ? e.code : e instanceof Error?e.message:String(e)
    emit('changed')
  }finally{sending.value=false;dialog.value=undefined}
}
onBeforeUnmount(()=>controller.abort())
</script>
<style scoped>
.ha-detach{padding-top:14px;border-top:1px solid #dde6ee;overflow-wrap:anywhere}
.ha-detach h3,.ha-detach p{margin:0}
.ha-detach p{margin-top:6px}
.ha-detach-confirm{display:flex;flex-direction:column;gap:12px;overflow-wrap:anywhere}
.ha-detach-confirm .ant-input{margin-top:6px}
</style>
