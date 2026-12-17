import { useState } from 'react'
import { useParams } from 'react-router-dom'
import { useIsDesktop } from '@/lib/use-is-desktop'
import { useLiveSessions } from '@/lib/liveRefreshReact'
import { ChatView } from '@/features/main/ChatView'
import { ContactsView } from '@/features/main/ContactsView'
import { MeView } from '@/features/main/MeView'
import { MobileTabBar, Rail, type MainTab } from '@/features/main/Rail'
import { MomentsView } from '@/features/main/MomentsView'
import { SessionList } from '@/features/main/SessionList'

export function MainPage() {
  const { wxid = '' } = useParams()
  const desktop = useIsDesktop()
  const [tab, setTab] = useState<MainTab>('chat')
  const { sessions, selected, error, select } = useLiveSessions(wxid)

  const list = (
    <SessionList
      wxid={wxid}
      sessions={sessions}
      error={error ?? undefined}
      selected={selected?.username}
      onSelect={select}
      onOpenContacts={() => setTab('contacts')}
    />
  )


  if (!desktop) {
    const chatting = tab === 'chat' && selected !== null
    return (
      <div className="flex h-full flex-col">
        <div className="min-h-0 flex-1">
          {chatting ? (
            <ChatView wxid={wxid} session={selected} onBack={() => select(null)} />
          ) : tab === 'chat' ? (
            list
          ) : tab === 'contacts' ? (
            <ContactsView wxid={wxid} />
          ) : tab === 'moments' ? (
            <MomentsView wxid={wxid} />
          ) : (
            <MeView wxid={wxid} />
          )}
        </div>
        {!chatting ? (
          <MobileTabBar
            active={tab}
            onChange={(next) => {
              setTab(next)
              if (next !== 'chat') select(null)
            }}
          />
        ) : null}
      </div>
    )
  }

  return (
    <div className="flex h-full">
      <Rail wxid={wxid} active={tab} onChange={setTab} />
      {tab === 'chat' ? (
        <>
          <aside className="w-[300px] shrink-0 border-r border-wx-border">{list}</aside>
          <ChatView wxid={wxid} session={selected} onBack={() => select(null)} />
        </>
      ) : tab === 'contacts' ? (
        <div className="min-w-0 flex-1">
          <ContactsView wxid={wxid} />
        </div>
      ) : tab === 'moments' ? (
        <div className="min-w-0 flex-1">
          <MomentsView wxid={wxid} />
        </div>
      ) : (
        <div className="min-w-0 flex-1">
          <MeView wxid={wxid} />
        </div>
      )}
    </div>
  )
}
