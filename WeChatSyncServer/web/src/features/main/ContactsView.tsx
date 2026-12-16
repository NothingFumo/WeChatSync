import { useEffect, useState } from 'react'
import { Search } from 'lucide-react'
import { useWechatClient } from '@/lib/clientContext'
import type { Contact } from '@/lib/generated/contract'
import { Avatar } from '@/components/Avatar'
import { Input } from '@/components/ui/input'

export function ContactsView({ wxid }: { wxid: string }) {
  const client = useWechatClient()
  const [contacts, setContacts] = useState<Contact[]>([])
  const [query, setQuery] = useState('')
  const [error, setError] = useState('')

  useEffect(() => {
    setContacts([])
    setError('')
    client
      .contacts(wxid)
      .then(setContacts)
      .catch((e) => setError(e instanceof Error ? e.message : String(e)))
  }, [client, wxid])

  const keyword = query.trim().toLowerCase()
  // 拼音列形如 "zhangsan zs"，输入带空格时按去空格比较，做到 "zhang san" / "zs" 都能命中
  const compact = keyword.replace(/\s+/g, '')
  const matches = (value?: string | null) => {
    if (!value) return false
    const text = value.toLowerCase()
    return text.includes(keyword) || text.replace(/\s+/g, '').includes(compact)
  }
  const filtered = keyword
    ? contacts.filter((contact) =>
        [contact.displayName, contact.alias, contact.username, contact.remark, contact.nickname, contact.description, contact.pinyin]
          .some(matches),
      )
    : contacts

  return (
    <div className="flex h-full flex-col bg-wx-list">
      <div className="flex h-11 shrink-0 items-center justify-center border-b border-wx-border text-[17px] font-medium md:hidden">
        通讯录
      </div>
      <div className="shrink-0 px-3 pb-1 pt-2">
        <div className="relative">
          <Search className="pointer-events-none absolute left-2.5 top-2 h-4 w-4 text-wx-hint" />
          <Input
            value={query}
            onChange={(e) => setQuery(e.target.value)}
            placeholder="搜索联系人/备注/微信号/拼音"
            className="h-8 bg-white pl-8"
          />
        </div>
        <div className="px-1 pt-1 text-[12px] text-wx-hint">
          共 {contacts.length} 位联系人
          {query ? ` · 匹配 ${filtered.length}` : ''}
        </div>
      </div>
      <div className="flex-1 overflow-y-auto">
        {error ? <div className="p-10 text-center text-sm text-wx-hint">{error}</div> : null}
        {!error && contacts.length === 0 ? (
          <div className="p-10 text-center text-sm text-wx-hint">暂无联系人</div>
        ) : null}
        {filtered.map((contact) => (
          <div
            key={contact.username}
            className="flex items-center gap-3 border-b border-wx-border bg-white px-4 py-2.5"
          >
            <Avatar
              name={contact.displayName}
              seed={contact.username}
              src={client.avatarUrl(wxid, contact.username, contact.avatarMd5)}
              className="h-9 w-9"
            />
            <div className="min-w-0">
              <div className="truncate text-[15px]">{contact.displayName}</div>
              {contact.alias ? (
                <div className="truncate text-[12px] text-wx-hint">微信号：{contact.alias}</div>
              ) : !contact.username.endsWith('@chatroom') ? (
                <div className="truncate text-[12px] text-wx-hint">{contact.username}</div>
              ) : null}
              {contact.description ? (
                <div className="truncate text-[12px] text-wx-muted">{contact.description}</div>
              ) : null}
            </div>
          </div>
        ))}
      </div>
    </div>
  )
}
