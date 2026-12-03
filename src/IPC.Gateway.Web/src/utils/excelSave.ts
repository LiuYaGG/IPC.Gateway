// File System Access is available in Chrome/Edge on HTTPS and loopback origins.
// Invoke the native picker before awaiting the export request to preserve user activation.
interface BrowserFileHandle {
  createWritable(): Promise<{ write(data: Blob): Promise<void>; close(): Promise<void>; abort(): Promise<void> }>
}
type SavePicker = (options: {
  suggestedName: string
  types: { description: string; accept: Record<string, string[]> }[]
  excludeAcceptAllOption: boolean
}) => Promise<BrowserFileHandle>

export function localExportFileName(prefix: string, page: number) {
  const now = new Date()
  const local = new Date(+now - now.getTimezoneOffset() * 60000).toISOString().slice(0, 19).replace(/[:T]/g, '-')
  return `${prefix}-${local}-p${page}.xlsx`
}

export function saveExcelAs(name: string, getBlob: () => Promise<Blob>, signal: AbortSignal) {
  return saveGeneratedFile(name, 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet', getBlob, signal, true)
}

export async function saveGeneratedFile(name: string, mimeType: string, getBlob: () => Promise<Blob>, signal: AbortSignal, requirePicker = false) {
  const picker = (window as unknown as { showSaveFilePicker?: SavePicker }).showSaveFilePicker
  if (requirePicker && !picker) throw new Error('当前浏览器环境不支持选择保存路径。请使用 Chrome 或 Edge，通过 HTTPS 或本机 localhost、127.0.0.1 访问。')
  const extension = name.match(/\.[a-z0-9]{1,12}$/i)?.[0]
  let handle: BrowserFileHandle | undefined
  try {
    if (picker) {
      try {
        handle = await picker.call(window, {
          suggestedName: name,
          types: extension ? [{ description: extension.slice(1).toUpperCase(), accept: { [mimeType.split(';')[0]]: [extension] } }] : [],
          excludeAcceptAllOption: !!extension
        })
      } catch (cause) {
        if (requirePicker || !(cause instanceof DOMException && cause.name === 'SecurityError')) throw cause
      }
    }
    signal.throwIfAborted()
    const blob = await getBlob()
    signal.throwIfAborted()
    if (!handle) {
      const link = document.createElement('a')
      const url = URL.createObjectURL(blob)
      link.href = url
      link.download = name
      document.body.append(link)
      try { link.click() }
      finally {
        link.remove()
        window.setTimeout(() => URL.revokeObjectURL(url), 30000)
      }
      return
    }
    const output = await handle.createWritable()
    try {
      signal.throwIfAborted()
      await output.write(blob)
      signal.throwIfAborted()
      await output.close()
    } catch (cause) {
      await output.abort().catch(() => undefined)
      throw cause
    }
  } catch (cause) {
    if (cause instanceof DOMException && cause.name === 'AbortError') return
    throw cause
  }
}
