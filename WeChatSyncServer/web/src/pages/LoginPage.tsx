import { useEffect, useState } from 'react'
import type { FormEvent } from 'react'
import { useNavigate } from 'react-router-dom'
import { api } from '@/lib/api'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'

interface StatusResponse {
  passwordSet: boolean
  authenticated: boolean
}

export function LoginPage() {
  const navigate = useNavigate()
  const [passwordSet, setPasswordSet] = useState<boolean | null>(null)
  const [username, setUsername] = useState('admin')
  const [setupToken, setSetupToken] = useState('')
  const [password, setPassword] = useState('')
  const [remember, setRemember] = useState(true)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)

  useEffect(() => {
    api
      .get<StatusResponse>('/api/web/status')
      .then((s) => {
        setPasswordSet(s.passwordSet)
        if (s.authenticated) navigate('/accounts', { replace: true })
      })
      .catch(() => setPasswordSet(true))
  }, [navigate])

  async function submit(event: FormEvent) {
    event.preventDefault()
    if (busy) return
    setBusy(true)
    setError('')
    try {
      if (!passwordSet) {
        await api.post('/api/web/setup', { setupToken: setupToken.trim(), username: username.trim(), password })
        setPasswordSet(true)
        setPassword('')
        setSetupToken('')
        return
      }
      await api.post('/api/web/login', { username: username.trim(), password, remember })
      navigate('/accounts', { replace: true })
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e))
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className="flex h-full flex-col items-center justify-center bg-wx-page px-6">
      <div className="mb-4 flex h-20 w-20 items-center justify-center rounded-2xl bg-wx-green text-4xl font-semibold text-white">
        微
      </div>
      <div className="mb-8 text-xl font-semibold">微信数据查看</div>
      <form onSubmit={submit} className="w-full max-w-sm rounded-xl bg-white p-6 shadow-sm">
        <Input
          value={username}
          onChange={(e) => setUsername(e.target.value)}
          placeholder="账户"
          autoComplete="username"
          className="mb-3"
        />
        {passwordSet === false ? (
          <>
            <p className="mb-3 text-[13px] leading-relaxed text-wx-muted">
              首次使用：输入服务端日志中的初始化 token，并设置至少 8 位管理密码。
            </p>
            <Input
              value={setupToken}
              onChange={(e) => setSetupToken(e.target.value)}
              placeholder="初始化 token"
              autoComplete="off"
              className="mb-3"
            />
            <Input
              type="password"
              value={password}
              onChange={(e) => setPassword(e.target.value)}
              placeholder="设置管理密码（≥8 位）"
              autoComplete="new-password"
            />
          </>
        ) : (
          <Input
            type="password"
            value={password}
            onChange={(e) => setPassword(e.target.value)}
            placeholder="管理密码"
            autoComplete="current-password"
          />
        )}
        {passwordSet !== false ? (
          <label className="mt-3 flex items-center gap-2 text-[13px] text-wx-muted">
            <input
              type="checkbox"
              checked={remember}
              onChange={(e) => setRemember(e.target.checked)}
            />
            记住此设备 30 天
          </label>
        ) : null}
        <div className="min-h-[18px] pt-2 text-[13px] text-wx-danger">{error}</div>
        <Button type="submit" className="mt-3 w-full" disabled={busy}>
          {passwordSet === false ? '初始化' : '登录'}
        </Button>
      </form>
    </div>
  )
}
