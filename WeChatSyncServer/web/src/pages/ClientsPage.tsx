import { useCallback, useEffect, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { ChevronLeft, Copy, Download, Pause, Play, RefreshCw, Square, Trash2 } from 'lucide-react'
import { api } from '@/lib/api'
import { fmtTime } from '@/lib/format'
import type { ClientInfo } from '@/lib/types'
import { Button } from '@/components/ui/button'
import { cn } from '@/lib/utils'

const COMMANDS = [
  { name: 'pause', label: '暂停', icon: Pause },
  { name: 'resume', label: '恢复', icon: Play },
  { name: 'redeploy', label: '重新部署', icon: RefreshCw },
  { name: 'stop', label: '停止', icon: Square },
  { name: 'uninstall', label: '卸载', icon: Trash2 },
] as const

const REFRESH_MS = 30_000
const ONLINE_WINDOW_MS = 120_000

function isOnline(client: ClientInfo): boolean {
  return (client.receivedAt ?? 0) > 0 && Date.now() - (client.receivedAt ?? 0) < ONLINE_WINDOW_MS
}

export function ClientsPage() {
  const navigate = useNavigate()
  const [clients, setClients] = useState<ClientInfo[]>([])
  const [command, setCommand] = useState('')
  const [error, setError] = useState('')
  const [status, setStatus] = useState('')

  const load = useCallback(() => {
    api
      .get<ClientInfo[]>('/api/web/clients')
      .then(setClients)
      .catch((e) => setError(e instanceof Error ? e.message : String(e)))
  }, [])

  useEffect(() => {
    load()
    const timer = setInterval(load, REFRESH_MS)
    return () => clearInterval(timer)
  }, [load])

  async function generateInstallCommand() {
    setError('')
    try {
      const result = await api.post<{ command: string }>('/api/web/deploy/token')
      setCommand(result.command)
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e))
    }
  }

  async function sendCommand(machineId: string, name: string) {
    try {
      await api.post(`/api/web/clients/${machineId}/command`, { name })
      setStatus(`已发送指令：${name}`)
    } catch {
      setStatus('指令发送失败')
    }
  }

  return (
    <div className="flex h-full flex-col bg-wx-list">
      <header className="flex h-12 items-center border-b border-wx-border bg-wx-page px-3">
        <button onClick={() => navigate('/accounts')} className="flex items-center text-sm">
          <ChevronLeft className="mr-0.5 h-5 w-5" />
          返回
        </button>
        <span className="flex-1 text-center text-[15px] font-medium">客户端</span>
        <span className="w-10" />
      </header>

      <div className="flex-1 overflow-y-auto p-3">
        <Button variant="outline" className="w-full justify-start" onClick={generateInstallCommand}>
          <Download className="h-4 w-4" />
          生成安装命令
        </Button>
        {command ? (
          <div className="mt-3 rounded-lg border border-wx-border bg-white p-3">
            <pre className="select-all whitespace-pre-wrap break-all text-[12px] leading-relaxed text-wx-text">
              {command}
            </pre>
            <Button
              variant="ghost"
              size="sm"
              className="mt-2"
              onClick={() => void navigator.clipboard?.writeText(command)}
            >
              <Copy className="h-3.5 w-3.5" />
              复制
            </Button>
          </div>
        ) : null}

        {status ? <div className="mt-3 text-center text-[13px] text-wx-muted">{status}</div> : null}
        {error ? <div className="p-6 text-center text-sm text-wx-danger">{error}</div> : null}
        {!error && clients.length === 0 ? (
          <div className="p-10 text-center text-sm text-wx-hint">暂无客户端心跳</div>
        ) : null}

        {clients.map((client) => (
          <div key={client.machineId} className="mt-3 rounded-lg border border-wx-border bg-white p-3">
            <div className="flex items-center gap-2">
              <span
                className={cn(
                  'h-2 w-2 shrink-0 rounded-full',
                  isOnline(client) ? 'bg-wx-green' : 'bg-gray-300',
                )}
              />
              <div className="min-w-0 flex-1 truncate text-sm font-medium">{client.machineId}</div>
              <button
                title="复制机器标识"
                className="text-wx-hint"
                onClick={() => void navigator.clipboard?.writeText(client.machineId)}
              >
                <Copy className="h-3.5 w-3.5" />
              </button>
            </div>
            <div className="mt-1 text-[13px] text-wx-muted">
              {isOnline(client) ? '在线' : '离线'} · {client.version || '未知版本'} ·{' '}
              {client.paused ? '已暂停' : '运行中'}
            </div>
            <div className="mt-0.5 text-[12px] text-wx-hint">
              待传 {client.pending ?? 0} · 最后心跳{' '}
              {client.receivedAt ? fmtTime(Math.floor(client.receivedAt / 1000)) : '—'}
            </div>
            {client.fatal ? (
              <div className="mt-1 text-[12px] text-wx-danger">故障：{client.fatal}</div>
            ) : null}
            <div className="mt-2 flex flex-wrap gap-1.5">
              {COMMANDS.map(({ name, label, icon: Icon }) => (
                <Button
                  key={name}
                  variant="outline"
                  size="sm"
                  onClick={() => void sendCommand(client.machineId, name)}
                >
                  <Icon className="h-3.5 w-3.5" />
                  {label}
                </Button>
              ))}
            </div>
          </div>
        ))}
      </div>
    </div>
  )
}
