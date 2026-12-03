import { Compass, MessageSquare, UserRound, Users } from 'lucide-react'
import { useNavigate } from 'react-router-dom'
import { cn } from '@/lib/utils'

export type MainTab = 'chat' | 'contacts' | 'moments' | 'me'

const TABS: Array<{ key: MainTab; icon: typeof MessageSquare; label: string }> = [
  { key: 'chat', icon: MessageSquare, label: '聊天' },
  { key: 'contacts', icon: Users, label: '通讯录' },
  { key: 'moments', icon: Compass, label: '发现' },
  { key: 'me', icon: UserRound, label: '我' },
]

export function Rail({ wxid, active, onChange }: { wxid: string; active: MainTab; onChange: (tab: MainTab) => void }) {
  const navigate = useNavigate()
  return (
    <div className="flex w-14 shrink-0 flex-col items-center bg-[#2e2e2e] py-4">
      <button
        onClick={() => navigate('/accounts')}
        className="flex h-9 w-9 items-center justify-center rounded bg-wx-green text-sm font-medium text-white"
      >
        {(wxid || '?').slice(0, 1).toUpperCase()}
      </button>
      <nav className="mt-8 flex flex-col gap-6">
        {TABS.map(({ key, icon: Icon, label }) => (
          <button
            key={key}
            title={label}
            onClick={() => onChange(key)}
            className={cn('text-[#9a9a9a] hover:text-white', active === key && 'text-wx-green')}
          >
            <Icon className="h-[23px] w-[23px]" />
          </button>
        ))}
      </nav>
    </div>
  )
}

export function MobileTabBar({ active, onChange }: { active: MainTab; onChange: (tab: MainTab) => void }) {
  return (
    <nav className="flex h-14 shrink-0 border-t border-wx-border bg-wx-list">
      {TABS.map(({ key, icon: Icon, label }) => (
        <button
          key={key}
          onClick={() => onChange(key)}
          className={cn(
            'flex flex-1 flex-col items-center justify-center gap-0.5 text-[11px] text-wx-muted',
            active === key && 'text-wx-green',
          )}
        >
          <Icon className="h-5 w-5" />
          {label}
        </button>
      ))}
    </nav>
  )
}
