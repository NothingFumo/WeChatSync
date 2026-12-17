import { useEffect, useMemo, useState } from 'react'
import { useLiveRefresh, useWechatClient } from '@/lib/clientContext'
import {
  createChatFeed,
  DEFAULT_CHAT_CRITERIA,
  type ChatFeedModule,
  type ChatFeedSnapshot,
} from '@/lib/chatFeed'

export type ChatFeedBinding = ChatFeedSnapshot & Omit<ChatFeedModule, 'snapshot' | 'subscribe'>

const EMPTY_SNAPSHOT: ChatFeedSnapshot = {
  criteria: { ...DEFAULT_CHAT_CRITERIA },
  revokeMode: 'marker',
  anchor: null,
  hitIndex: 0,
  messages: [],
  nextBefore: null,
  loading: false,
  liveEnabled: false,
  revision: 0,
  replyRevision: 0,
}

const EMPTY_BINDING: ChatFeedBinding = {
  ...EMPTY_SNAPSHOT,
  setQuery: () => undefined,
  setFilter: () => undefined,
  clearFilters: () => undefined,
  setRevokeMode: () => undefined,
  openContext: () => undefined,
  clearAnchor: () => undefined,
  stepHit: () => undefined,
  loadOlder: () => Promise.resolve(),
}

/** React adapter：为当前会话创建 chat feed module 并绑定快照与操作。 */
export function useChatFeed(wxid: string, session: string | null): ChatFeedBinding {
  const client = useWechatClient()
  const live = useLiveRefresh()
  const feed = useMemo(
    () => (wxid && session ? createChatFeed(client, live, wxid, session) : null),
    [client, live, wxid, session],
  )
  const [state, setState] = useState<{ feed: ChatFeedModule | null; snapshot: ChatFeedSnapshot }>(
    () => ({ feed, snapshot: feed ? feed.snapshot() : EMPTY_SNAPSHOT }),
  )

  useEffect(() => {
    if (!feed) {
      setState({ feed: null, snapshot: EMPTY_SNAPSHOT })
      return
    }
    setState({ feed, snapshot: feed.snapshot() })
    return feed.subscribe((next) => setState({ feed, snapshot: next }))
  }, [feed])

  const snapshot = state.feed === feed ? state.snapshot : feed ? feed.snapshot() : EMPTY_SNAPSHOT

  return useMemo(() => {
    if (!feed) return EMPTY_BINDING
    return {
      ...snapshot,
      setQuery: feed.setQuery,
      setFilter: feed.setFilter,
      clearFilters: feed.clearFilters,
      setRevokeMode: feed.setRevokeMode,
      openContext: feed.openContext,
      clearAnchor: feed.clearAnchor,
      stepHit: feed.stepHit,
      loadOlder: feed.loadOlder,
    }
  }, [feed, snapshot])
}
