import { createContext, useContext, useMemo } from 'react'
import type { ReactNode } from 'react'
import type { WechatClient } from '@/lib/client'
import { createLiveRefresh, type LiveRefreshModule } from '@/lib/liveRefresh'

const WechatClientContext = createContext<WechatClient | null>(null)
const LiveRefreshContext = createContext<LiveRefreshModule | null>(null)

export function WechatClientProvider({
  client,
  children,
}: {
  client: WechatClient
  children: ReactNode
}) {
  const liveRefresh = useMemo(() => createLiveRefresh(client), [client])
  return (
    <WechatClientContext.Provider value={client}>
      <LiveRefreshContext.Provider value={liveRefresh}>{children}</LiveRefreshContext.Provider>
    </WechatClientContext.Provider>
  )
}

export function useWechatClient(): WechatClient {
  const client = useContext(WechatClientContext)
  if (!client) throw new Error('WechatClientProvider 未挂载')
  return client
}

export function useLiveRefresh(): LiveRefreshModule {
  const liveRefresh = useContext(LiveRefreshContext)
  if (!liveRefresh) throw new Error('LiveRefreshContext 未挂载')
  return liveRefresh
}
