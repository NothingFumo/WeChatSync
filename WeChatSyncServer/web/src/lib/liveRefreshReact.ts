import { useCallback, useEffect, useMemo, useState } from 'react'
import type { Session } from '@/lib/generated/contract'
import type { RevokeMode } from '@/lib/types'
import { useLiveRefresh } from '@/lib/clientContext'
import type { MessagesSnapshot, SessionsSnapshot } from '@/lib/liveRefresh'

const EMPTY_SESSIONS: SessionsSnapshot = { sessions: [], selected: null, error: null }
const EMPTY_MESSAGES: MessagesSnapshot = { messages: [], revision: 0 }

export function useLiveSessions(wxid: string): SessionsSnapshot & {
  select: (session: Session | null) => void
} {
  const live = useLiveRefresh()
  const subscription = useMemo(() => (wxid ? live.sessions(wxid) : null), [live, wxid])
  const [snapshot, setSnapshot] = useState<SessionsSnapshot>(EMPTY_SESSIONS)

  useEffect(() => {
    if (!subscription) {
      setSnapshot(EMPTY_SESSIONS)
      return
    }
    setSnapshot(subscription.snapshot())
    return subscription.subscribe(setSnapshot)
  }, [subscription])

  const select = useCallback(
    (session: Session | null) => {
      subscription?.select(session)
    },
    [subscription],
  )

  return { ...(subscription ? snapshot : EMPTY_SESSIONS), select }
}

export function useLiveLatestMessages(
  wxid: string,
  session: string | null,
  revokeMode: RevokeMode,
  enabled: boolean,
): MessagesSnapshot {
  const live = useLiveRefresh()
  const subscription = useMemo(
    () =>
      enabled && wxid && session ? live.latestMessages(wxid, session, revokeMode) : null,
    [live, wxid, session, revokeMode, enabled],
  )
  const [snapshot, setSnapshot] = useState<MessagesSnapshot>(EMPTY_MESSAGES)

  useEffect(() => {
    if (!subscription) {
      setSnapshot(EMPTY_MESSAGES)
      return
    }
    setSnapshot(subscription.snapshot())
    return subscription.subscribe(setSnapshot)
  }, [subscription])

  return subscription ? snapshot : EMPTY_MESSAGES
}
