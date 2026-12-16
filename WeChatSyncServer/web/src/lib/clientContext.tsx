import { createContext, useContext } from 'react'
import type { ReactNode } from 'react'
import type { WechatClient } from '@/lib/client'

const WechatClientContext = createContext<WechatClient | null>(null)

export function WechatClientProvider({
  client,
  children,
}: {
  client: WechatClient
  children: ReactNode
}) {
  return <WechatClientContext.Provider value={client}>{children}</WechatClientContext.Provider>
}

export function useWechatClient(): WechatClient {
  const client = useContext(WechatClientContext)
  if (!client) throw new Error('WechatClientProvider 未挂载')
  return client
}
