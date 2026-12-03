import { computed, onScopeDispose, ref, shallowRef, watchEffect } from 'vue'
import { loadAiSessions } from '../aiApi'
import { tx } from '../i18n'

export interface AiClarificationAttention {
  sessionId: string
  clarificationId: string
  pending: boolean
  announce: boolean
}

export function useAiClarificationAttention(openSession: (sessionId: string) => void, showMessage: () => void) {
  const pending = shallowRef(new Map<string, string>())
  const count = computed(() => pending.value.size)
  const latestSession = computed(() => [...pending.value.keys()].at(-1))
  const supported = window.isSecureContext && typeof window.Notification === 'function'
  const permission = ref<NotificationPermission | undefined>(supported ? Notification.permission : undefined)
  const displayed = new Map<string, Notification>()
  const announced = new Map<string, string>()
  const favicon = document.querySelector<HTMLLinkElement>('link[rel="icon"]')
  const originalIcon = favicon?.getAttribute('href')
  const originalTitle = document.title
  const attentionIcon = ref<string>()
  let revision = 0
  let syncRequest: AbortController | undefined
  let iconLoading = false

  function loadAttentionIcon() {
    if (iconLoading || !originalIcon) return
    iconLoading = true
    const logo = new Image()
    logo.onload = () => {
      const surface = document.createElement('canvas')
      surface.width = surface.height = 64
      const context = surface.getContext('2d')
      if (!context) return
      context.drawImage(logo, 0, 0, 64, 64)
      context.beginPath()
      context.arc(49, 15, 13, 0, Math.PI * 2)
      context.fillStyle = '#cf1322'
      context.fill()
      context.lineWidth = 4
      context.strokeStyle = '#fff'
      context.stroke()
      attentionIcon.value = surface.toDataURL('image/png')
    }
    logo.src = originalIcon
  }

  watchEffect(() => {
    document.title = count.value ? `(${count.value}) ${tx('待回复')} · ${originalTitle}` : originalTitle
    if (count.value) loadAttentionIcon()
    const icon = count.value && attentionIcon.value ? attentionIcon.value : originalIcon
    if (icon && favicon) favicon.setAttribute('href', icon)
  })

  function syncBadge() {
    const update = count.value ? navigator.setAppBadge?.(count.value) : navigator.clearAppBadge?.()
    void update?.catch(() => {})
  }

  function replace(next: Map<string, string>) {
    for (const [sessionId, notification] of displayed) {
      if (next.get(sessionId) === pending.value.get(sessionId)) continue
      notification.close()
      displayed.delete(sessionId)
    }
    for (const [sessionId, clarificationId] of announced)
      if (next.get(sessionId) !== clarificationId) announced.delete(sessionId)
    pending.value = next
    revision++
    syncBadge()
  }

  function receive(event: AiClarificationAttention) {
    const known = pending.value.get(event.sessionId)
    if (event.pending ? known !== event.clarificationId : known === event.clarificationId) {
      const next = new Map(pending.value)
      next.delete(event.sessionId)
      if (event.pending) next.set(event.sessionId, event.clarificationId)
      replace(next)
    }
    if (!event.pending || !event.announce || announced.get(event.sessionId) === event.clarificationId) return
    announced.set(event.sessionId, event.clarificationId)

    if (supported && Notification.permission === 'granted' && (document.hidden || !document.hasFocus())) {
      try {
        const notification = new Notification(tx('智能助手等待回复'), {
          body: tx('点击返回智能助手回复。'),
          tag: `ipc-gateway-assistant-${event.sessionId}`,
          icon: originalIcon ?? undefined
        })
        displayed.set(event.sessionId, notification)
        notification.onclick = () => { window.focus(); openSession(event.sessionId); notification.close() }
        notification.onclose = () => {
          if (displayed.get(event.sessionId) === notification) displayed.delete(event.sessionId)
        }
        return
      } catch { /* The title and in-app reminder also work without system notifications. */ }
    }
    showMessage()
  }

  async function refresh() {
    if (supported) permission.value = Notification.permission
    if (syncRequest) return
    const request = syncRequest = new AbortController()
    const startedAtRevision = revision
    try {
      const sessions = await loadAiSessions(request.signal)
      if (request.signal.aborted || revision !== startedAtRevision) return
      const next = new Map<string, string>()
      for (const session of [...sessions].reverse())
        if (session.pendingClarificationId) next.set(session.id, session.pendingClarificationId)
      replace(next)
    } catch { /* Keep current reminders during a temporary connection interruption. */ }
    finally { if (syncRequest === request) syncRequest = undefined }
  }

  async function enableNotifications() {
    if (supported && Notification.permission === 'default') {
      try { permission.value = await Notification.requestPermission() }
      catch { /* The browser may block the request. */ }
    }
  }

  function clear() {
    syncRequest?.abort()
    syncRequest = undefined
    replace(new Map())
  }

  onScopeDispose(() => {
    clear()
    document.title = originalTitle
    if (originalIcon && favicon) favicon.setAttribute('href', originalIcon)
  })
  return { count, latestSession, permission, receive, refresh, enableNotifications, clear }
}
