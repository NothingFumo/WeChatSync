import { useCallback, useEffect, useMemo, useState } from 'react'
import type { Session } from '@/lib/generated/contract'
import { useLiveRefresh } from '@/lib/clientContext'
import type { SessionsSnapshot } from '@/lib/liveRefresh'

const EMPTY_SESSIONS: SessionsSnapshot = { sessions: [], selected: null, error: null }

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
