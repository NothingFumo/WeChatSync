import { useEffect, useState } from 'react'
import { BadgeCheck, ChevronDown, Newspaper, Plus, Search } from 'lucide-react'
import type { Session } from '@/lib/generated/contract'
import { buildChatRows, type GroupRow } from '@/lib/sessions'
import { fmtTime } from '@/lib/format'
import { useWechatClient } from '@/lib/clientContext'
import { cn } from '@/lib/utils'
import { Avatar } from '@/components/Avatar'
import { Input } from '@/components/ui/input'
import { Collapsible, CollapsibleContent, CollapsibleTrigger } from '@/components/ui/collapsible'

interface SessionListProps {
  wxid: string
  sessions: Session[]
  error?: string
  selected?: string | null
  onSelect: (session: Session) => void
  onOpenContacts: () => void
}

function groupStorageKey(wxid: string) {
  return `wcs:groups:${wxid}`
}

function loadExpanded(wxid: string): Record<string, boolean> {
  try {
    return JSON.parse(localStorage.getItem(groupStorageKey(wxid)) ?? '{}') as Record<string, boolean>
  } catch {
    return {}
  }
}

export function SessionList({ wxid, sessions, error, selected, onSelect, onOpenContacts }: SessionListProps) {
  const client = useWechatClient()
  const [query, setQuery] = useState('')
  const [expanded, setExpanded] = useState<Record<string, boolean>>(() => loadExpanded(wxid))

  useEffect(() => {
    setExpanded(loadExpanded(wxid))
  }, [wxid])

  useEffect(() => {
    localStorage.setItem(groupStorageKey(wxid), JSON.stringify(expanded))
  }, [wxid, expanded])

  const rows = buildChatRows(sessions, query)

  function toggleGroup(row: GroupRow, open: boolean) {
    if (query) return
    setExpanded((prev) => ({ ...prev, [row.key]: open }))
  }

  return (
    <div className="flex h-full min-w-0 flex-col bg-wx-list">
      <div className="flex items-center justify-between px-4 pb-1 pt-2 md:hidden">
        <span className="w-8" />
        <span className="text-[17px] font-medium">微信</span>
        <button
          onClick={onOpenContacts}
          className="flex h-8 w-8 items-center justify-center text-wx-text"
          aria-label="通讯录"
        >
          <Plus className="h-5 w-5" />
        </button>
      </div>
      <div className="flex items-center gap-2 px-3 pb-2 pt-1 md:pt-3">
        <div className="relative flex-1">
          <Search className="pointer-events-none absolute left-2.5 top-2.5 h-4 w-4 text-wx-hint" />
          <Input
            value={query}
            onChange={(e) => setQuery(e.target.value)}
            placeholder="搜索"
            className="h-8 bg-wx-page pl-8"
          />
        </div>
        <button
          onClick={onOpenContacts}
          className="flex h-8 w-8 items-center justify-center rounded-md bg-wx-page text-wx-text hover:bg-[#eeeeee]"
          aria-label="通讯录"
        >
          <Plus className="h-4 w-4" />
        </button>
      </div>

      <div className="flex-1 overflow-y-auto">
        {error ? <div className="p-10 text-center text-sm text-wx-hint">{error}</div> : null}
        {!error && rows.length === 0 ? (
          <div className="p-10 text-center text-sm text-wx-hint">
            {query ? '无匹配会话' : '暂无会话'}
          </div>
        ) : null}

        {!error && rows.map((row) =>
          row.kind === 'session' ? (
            <button
              key={row.session.username}
              onClick={() => onSelect(row.session)}
              className={cn(
                'flex w-full items-center gap-3 px-3 py-2.5 text-left hover:bg-[#eeeeee]',
                selected === row.session.username && 'bg-[#e3e3e3]',
              )}
            >
              <Avatar
                name={row.session.displayName}
                seed={row.session.username}
                src={client.avatarUrl(wxid, row.session.username, row.session.avatarMd5)}
                unread={row.session.unreadCount}
                className="h-10 w-10"
              />
              <div className="min-w-0 flex-1">
                <div className="truncate text-[15px]">{row.session.displayName}</div>
                <div className="mt-0.5 truncate text-[13px] text-wx-muted">
                  {row.session.draft
                    ? `[草稿] ${row.session.draft}`
                    : `${
                        (row.session.username.endsWith('@chatroom') || row.session.type === 2) &&
                        row.session.lastSenderDisplayName
                          ? row.session.lastSenderDisplayName + '：'
                          : ''
                      }${row.session.summary ?? ''}`}
                </div>
              </div>
              <div className="shrink-0 self-start pt-0.5 text-[11px] text-wx-hint">
                {fmtTime(row.session.lastTimestamp)}
              </div>
            </button>
          ) : (
            <FolderRow
              key={row.key}
              row={row}
              open={query ? true : !!expanded[row.key]}
              onOpenChange={(open) => toggleGroup(row, open)}
              onSelect={onSelect}
              selected={selected}
              wxid={wxid}
            />
          ),
        )}
      </div>
    </div>
  )
}

interface FolderRowProps {
  row: GroupRow
  open: boolean
  wxid: string
  onOpenChange: (open: boolean) => void
  onSelect: (session: Session) => void
  selected?: string | null
}

function FolderRow({ row, open, wxid, onOpenChange, onSelect, selected }: FolderRowProps) {
  const client = useWechatClient()
  const Icon = row.key === 'subscription' ? Newspaper : BadgeCheck
  const holderSummary = row.holder?.summary ?? row.members[0]?.summary ?? ''
  const lastSeen = row.holder?.lastTimestamp ?? row.members[0]?.lastTimestamp ?? null

  return (
    <Collapsible open={open} onOpenChange={onOpenChange}>
      <CollapsibleTrigger asChild>
        <button className="flex w-full items-center gap-3 px-3 py-2.5 text-left hover:bg-[#eeeeee]">
          <div
            className={cn(
              'relative flex h-10 w-10 shrink-0 items-center justify-center rounded-[5px] text-white',
              row.key === 'subscription' ? 'bg-[#6f9f8d]' : 'bg-[#6f86c0]',
            )}
          >
            <Icon className="h-5 w-5" />
            {row.unread > 0 ? (
              <span className="absolute -right-1.5 -top-1 min-w-4 rounded-full bg-wx-danger px-1 text-center text-[10px] leading-4 text-white">
                {row.unread > 99 ? '99+' : row.unread}
              </span>
            ) : null}
          </div>
          <div className="min-w-0 flex-1">
            <div className="flex items-baseline justify-between gap-2">
              <span className="truncate text-[15px]">{row.title}</span>
              <span className="shrink-0 text-[11px] text-wx-hint">{fmtTime(lastSeen)}</span>
            </div>
            <div className="mt-0.5 flex items-center gap-1 truncate text-[13px] text-wx-muted">
              <span className="truncate">
                {row.members.length} 个账号{holderSummary ? ` · ${holderSummary}` : ''}
              </span>
              <ChevronDown
                className={cn('ml-auto h-4 w-4 shrink-0 transition-transform', open && 'rotate-180')}
              />
            </div>
          </div>
        </button>
      </CollapsibleTrigger>
      <CollapsibleContent>
        {row.members.length === 0 ? (
          <div className="px-14 py-3 text-[13px] text-wx-hint">暂无账号</div>
        ) : null}
        {row.members.map((member) => (
          <button
            key={member.username}
            onClick={() => onSelect(member)}
            className={cn(
              'flex w-full items-center gap-3 py-2 pl-14 pr-3 text-left hover:bg-[#eeeeee]',
              selected === member.username && 'bg-[#e3e3e3]',
            )}
          >
            <Avatar
              name={member.displayName}
              seed={member.username}
              src={client.avatarUrl(wxid, member.username, member.avatarMd5)}
              unread={member.unreadCount}
              className="h-8 w-8 text-sm"
            />
            <div className="min-w-0 flex-1">
              <div className="truncate text-[14px]">{member.displayName}</div>
              <div className="mt-0.5 truncate text-[12px] text-wx-muted">{member.summary ?? ''}</div>
            </div>
            <div className="shrink-0 self-start pt-0.5 text-[11px] text-wx-hint">
              {fmtTime(member.lastTimestamp)}
            </div>
          </button>
        ))}
      </CollapsibleContent>
    </Collapsible>
  )
}
