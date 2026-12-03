import { useEffect, useState } from 'react'
import { api } from '@/lib/api'
import type { Contact } from '@/lib/types'
import { Avatar } from '@/components/Avatar'

export function ContactsView({ wxid }: { wxid: string }) {
  const [contacts, setContacts] = useState<Contact[]>([])
  const [error, setError] = useState('')

  useEffect(() => {
    setContacts([])
    setError('')
    api
      .get<Contact[]>(`/api/web/${wxid}/contacts`)
      .then(setContacts)
      .catch((e) => setError(e instanceof Error ? e.message : String(e)))
  }, [wxid])

  return (
    <div className="flex h-full flex-col bg-wx-list">
      <div className="flex h-11 shrink-0 items-center justify-center border-b border-wx-border text-[17px] font-medium md:hidden">
        通讯录
      </div>
      <div className="shrink-0 px-4 pb-1 pt-3 text-[13px] text-wx-hint">
        共 {contacts.length} 位联系人
      </div>
      <div className="flex-1 overflow-y-auto">
        {error ? <div className="p-10 text-center text-sm text-wx-hint">{error}</div> : null}
        {!error && contacts.length === 0 ? (
          <div className="p-10 text-center text-sm text-wx-hint">暂无联系人</div>
        ) : null}
        {contacts.map((contact) => (
          <div
            key={contact.username}
            className="flex items-center gap-3 border-b border-wx-border bg-white px-4 py-2.5"
          >
            <Avatar
              name={contact.displayName}
              seed={contact.username}
              src={api.avatarUrl(wxid, contact.username, contact.avatarMd5)}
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
