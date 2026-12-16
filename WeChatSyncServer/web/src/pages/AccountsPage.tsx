import { useEffect, useState } from 'react'
import { Link, useNavigate } from 'react-router-dom'
import { ChevronLeft } from 'lucide-react'
import type { Account } from '@/lib/generated/contract'
import { useWechatClient } from '@/lib/clientContext'
import { Avatar } from '@/components/Avatar'

export function AccountsPage() {
  const navigate = useNavigate()
  const client = useWechatClient()
  const [accounts, setAccounts] = useState<Account[]>([])
  const [error, setError] = useState('')

  useEffect(() => {
    client
      .accounts()
      .then(setAccounts)
      .catch((e) => setError(e instanceof Error ? e.message : String(e)))
  }, [client])

  function logout() {
    client.logout().catch(() => undefined)
    navigate('/login', { replace: true })
  }

  return (
    <div className="flex h-full flex-col bg-wx-list">
      <header className="flex h-12 items-center justify-between border-b border-wx-border bg-wx-page px-3">
        <button onClick={logout} className="flex items-center text-sm text-wx-text">
          <ChevronLeft className="mr-0.5 h-5 w-5" />
          退出
        </button>
        <span className="text-[15px] font-medium">选择账号</span>
        <Link to="/clients" className="text-sm text-wx-text">
          客户端
        </Link>
      </header>

      <div className="flex-1 overflow-y-auto">
        {error ? <div className="p-10 text-center text-sm text-wx-hint">{error}</div> : null}
        {!error && accounts.length === 0 ? (
          <div className="p-10 text-center text-sm text-wx-hint">暂无已同步的账号数据</div>
        ) : null}
        {accounts.map((account) => (
          <button
            key={account.wxid}
            onClick={() => navigate(`/main/${encodeURIComponent(account.wxid)}`)}
            className="flex w-full items-center gap-3 border-b border-wx-border bg-white px-4 py-4 text-left hover:bg-wx-hover"
          >
            <Avatar
              name={account.nickname || account.wxid}
              seed={account.wxid}
              src={client.avatarUrl(account.wxid, account.wxid, account.avatarMd5)}
              className="h-12 w-12"
            />
            <div className="min-w-0 flex-1">
              <div className="truncate text-base font-medium">{account.nickname || account.wxid}</div>
              <div className="truncate text-[12px] text-wx-hint">{account.wxid}</div>
              <div className="mt-0.5 text-[13px] text-wx-muted">
                {account.sessionCount} 个会话{account.hasKeys ? '' : ' · 未同步密钥'}
              </div>
            </div>
          </button>
        ))}
      </div>
    </div>
  )
}
