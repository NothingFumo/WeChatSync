import type { Session } from './generated/contract'
import type { WechatClient } from './client'

export interface SessionsSnapshot {
  sessions: Session[]
  selected: Session | null
  error: string | null
}

export interface SessionsSubscription {
  snapshot(): SessionsSnapshot
  subscribe(listener: (snapshot: SessionsSnapshot) => void): () => void
  select(session: Session | null): void
}

export interface LiveRefreshOptions {
  intervalMs?: number
  isHidden?: () => boolean
}

export interface LiveRefreshModule {
  sessions(wxid: string): SessionsSubscription
  /** 共享 polling cadence：可见时按 intervalMs 触发；chat feed 等消费者注册回调。 */
  onTick(listener: () => void): () => void
  dispose(): void
}

interface SessionsState {
  wxid: string
  snapshot: SessionsSnapshot
  listeners: Set<(snapshot: SessionsSnapshot) => void>
  inFlight: boolean
  initialAttempted: boolean
}

function defaultHidden(): boolean {
  return typeof document !== 'undefined' && document.visibilityState === 'hidden'
}

function errorMessage(reason: unknown): string {
  return reason instanceof Error ? reason.message : String(reason)
}

function notify<T>(listeners: Set<(snapshot: T) => void>, snapshot: T): void {
  for (const listener of Array.from(listeners)) {
    listener(snapshot)
  }
}

/**
 * Live-refresh module：拥有单一 polling cadence、visibility 暂停与会话列表快照/选中一致性；
 * 消息轮询与列表状态归 chat feed module，经 onTick 消费同一 cadence。
 * 依赖 WechatClient interface；生产 FetchTransport，测试注入 fake adapter。
 */
export function createLiveRefresh(
  client: WechatClient,
  options: LiveRefreshOptions = {},
): LiveRefreshModule {
  const intervalMs = options.intervalMs ?? 2000
  const isHidden = options.isHidden ?? defaultHidden
  const sessionsStates = new Map<string, SessionsState>()
  const tickListeners = new Set<() => void>()
  let timer: ReturnType<typeof setInterval> | null = null
  let disposed = false

  function activeStateCount(): number {
    let count = 0
    for (const state of sessionsStates.values()) {
      if (state.listeners.size > 0) count++
    }
    return count
  }

  function syncTimer(): void {
    if (disposed) return
    if (activeStateCount() > 0 || tickListeners.size > 0) {
      if (!timer) {
        timer = setInterval(tick, intervalMs)
      }
    } else if (timer) {
      clearInterval(timer)
      timer = null
    }
  }

  function refreshSessions(state: SessionsState): void {
    if (state.inFlight || state.listeners.size === 0) return
    state.inFlight = true
    client
      .sessions(state.wxid)
      .then((next) => {
        if (sessionsStates.get(state.wxid) !== state) return
        const previousSelected = state.snapshot.selected
        const selected = previousSelected
          ? (next.find((item) => item.username === previousSelected.username) ?? previousSelected)
          : null
        state.snapshot = { sessions: next, selected, error: null }
        state.initialAttempted = true
        notify(state.listeners, state.snapshot)
      })
      .catch((reason) => {
        if (sessionsStates.get(state.wxid) !== state) return
        if (!state.initialAttempted) {
          state.snapshot = { ...state.snapshot, error: errorMessage(reason) }
          state.initialAttempted = true
          notify(state.listeners, state.snapshot)
        }
      })
      .finally(() => {
        state.inFlight = false
      })
  }

  function tick(): void {
    if (disposed || isHidden()) return
    for (const state of sessionsStates.values()) {
      refreshSessions(state)
    }
    for (const listener of Array.from(tickListeners)) {
      listener()
    }
  }

  function sessions(wxid: string): SessionsSubscription {
    let state = sessionsStates.get(wxid)
    if (!state) {
      state = {
        wxid,
        snapshot: { sessions: [], selected: null, error: null },
        listeners: new Set(),
        inFlight: false,
        initialAttempted: false,
      }
      sessionsStates.set(wxid, state)
    }
    const current = state
    return {
      snapshot: () => current.snapshot,
      select: (session) => {
        if (current.snapshot.selected === session) return
        current.snapshot = { ...current.snapshot, selected: session }
        notify(current.listeners, current.snapshot)
      },
      subscribe: (listener) => {
        current.listeners.add(listener)
        const first = current.listeners.size === 1
        syncTimer()
        if (first && !current.initialAttempted && !current.inFlight) {
          refreshSessions(current)
        }
        return () => {
          current.listeners.delete(listener)
          syncTimer()
        }
      },
    }
  }

  function onTick(listener: () => void): () => void {
    tickListeners.add(listener)
    syncTimer()
    return () => {
      tickListeners.delete(listener)
      syncTimer()
    }
  }

  return {
    sessions,
    onTick,
    dispose: () => {
      disposed = true
      if (timer) {
        clearInterval(timer)
        timer = null
      }
      sessionsStates.clear()
      tickListeners.clear()
    },
  }
}
