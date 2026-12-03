import { useEffect, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { ChevronLeft, Copy, Download, Pause, Play, RefreshCw, Square, Trash2 } from 'lucide-react'
import { api } from '@/lib/api'
import type { ClientInfo } from '@/lib/types'
import { Button } from '@/components/ui/button'

const COMMANDS = [
  { name: 'pause', label: '暂停', icon: Pause },
  { name: 'resume', label: '恢复', icon: Play },
  { name: 'redeploy', label: '重新部署', icon: RefreshCw },
  { name: 'stop', label: '停止', icon: Square },
  { name: 'uninstall', label: '卸载', icon: Trash2 },
] as const

export function ClientsPage() {
  const navigate = useNavigate()
  const [clients, setClients] = useState<ClientInfo[]>([])
  const [command, setCommand] = useState('')
  const [error, setError] = useState('')

  useEffect(() => {
    api
      .get<ClientInfo[]>('/api/web/clients')
      .then(setClients)
      .catch((e) => setError(e instanceof Error ? e.message : String(e)))
  }, [])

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
    await api.post(`/api/web/clients/${machineId}/command`, { name }).catch(() => undefined)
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

        {error ? <div className="p-6 text-center text-sm text-wx-danger">{error}</div> : null}
        {!error && clients.length === 0 ? (
          <div className="p-10 text-center text-sm text-wx-hint">暂无客户端心跳</div>
        ) : null}

        {clients.map((client) => (
          <div key={client.machineId} className="mt-3 rounded-lg border border-wx-border bg-white p-3">
            <div className="text-sm font-medium">{client.machineId.slice(0, 8)}</div>
            <div className="mt-1 text-[13px] text-wx-muted">
              {client.version} · {client.paused ? '已暂停' : '运行中'} · 待传 {client.pending ?? 0}
              {client.fatal ? ` · 故障 ${client.fatal}` : ''}
            </div>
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
