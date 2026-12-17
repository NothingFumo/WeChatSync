import type { Message, MessagePage, Session } from './generated/contract'
import type { WechatClient } from './client'
import type { RevokeMode } from './types'

/**
 * 合并实时轮询到的最新一页与本地已加载的较早消息。
 * 列表始终按 sortSeq 倒序排列；同一 sortSeq 以服务端最新版本为准，
 * 无变化时返回原数组引用避免无谓渲染。
 */
export function mergeLatestMessages(previous: Message[], latest: Message[]): Message[] {
  if (latest.length === 0) return previous
  const bySeq = new Map<number, Message>()
  for (const message of previous) bySeq.set(message.sortSeq, message)
  let changed = false
  for (const message of latest) {
    const existing = bySeq.get(message.sortSeq)
    if (!existing || JSON.stringify(existing) !== JSON.stringify(message)) {
      bySeq.set(message.sortSeq, message)
      changed = true
    }
  }
  if (!changed) return previous
  return Array.from(bySeq.values()).sort((a, b) => b.sortSeq - a.sortSeq)
}

export interface LiveMessageGate {
  query: string
  kind: string
  sender: string
  fromDate: string
  toDate: string
  anchor: number | null
}

/** 聊天实时轮询的暂停规则归 live-refresh module 所有。 */
export function canPollLiveMessages(gate: LiveMessageGate): boolean {
  return (
    !gate.query &&
    gate.kind === 'all' &&
    !gate.sender &&
    !gate.fromDate &&
    !gate.toDate &&
    gate.anchor === null
  )
}

export interface SessionsSnapshot {
  sessions: Session[]
  selected: Session | null
  error: string | null
}

export interface MessagesSnapshot {
  messages: Message[]
  revision: number
}

export interface SessionsSubscription {
  snapshot(): SessionsSnapshot
  subscribe(listener: (snapshot: SessionsSnapshot) => void): () => void
  select(session: Session | null): void
}

export interface MessagesSubscription {
  snapshot(): MessagesSnapshot
  subscribe(listener: (snapshot: MessagesSnapshot) => void): () => void
}

export interface LiveRefreshOptions {
  intervalMs?: number
  isHidden?: () => boolean
}

export interface LiveRefreshModule {
  sessions(wxid: string): SessionsSubscription
  latestMessages(wxid: string, session: string, revokeMode: RevokeMode): MessagesSubscription
  dispose(): void
}

interface SessionsState {
  wxid: string
  snapshot: SessionsSnapshot
  listeners: Set<(snapshot: SessionsSnapshot) => void>
  inFlight: boolean
  initialAttempted: boolean
}

interface MessagesState {
  key: string
  wxid: string
  session: string
  revokeMode: RevokeMode
  snapshot: MessagesSnapshot
  listeners: Set<(snapshot: MessagesSnapshot) => void>
  inFlight: boolean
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
 * Live-refresh module：一个共享实例，拥有单一 polling cadence、visibility 暂停、
 * 最新消息 merge、会话列表与 selected-session 一致性、以及初始/后台错误语义。
 * 依赖 WechatClient interface；生产使用 FetchTransport，测试注入 fake adapter。
 */
export function createLiveRefresh(
  client: WechatClient,
  options: LiveRefreshOptions = {},
): LiveRefreshModule {
  const intervalMs = options.intervalMs ?? 2000
  const isHidden = options.isHidden ?? defaultHidden
  const sessionsStates = new Map<string, SessionsState>()
  const messageStates = new Map<string, MessagesState>()
  let timer: ReturnType<typeof setInterval> | null = null
  let disposed = false

  function activeStateCount(): number {
    let count = 0
    for (const state of sessionsStates.values()) {
      if (state.listeners.size > 0) count++
    }
    for (const state of messageStates.values()) {
      if (state.listeners.size > 0) count++
    }
    return count
  }

  function syncTimer(): void {
    if (disposed) return
    if (activeStateCount() > 0) {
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

  function refreshMessages(state: MessagesState): void {
    if (state.inFlight || state.listeners.size === 0) return
    state.inFlight = true
    client
      .messagePage(state.wxid, {
        session: state.session,
        limit: 50,
        revokeMode: state.revokeMode,
      })
      .then((page: MessagePage) => {
        if (messageStates.get(state.key) !== state) return
        const merged = mergeLatestMessages(state.snapshot.messages, page.messages)
        if (merged === state.snapshot.messages) return
        state.snapshot = { messages: merged, revision: state.snapshot.revision + 1 }
        notify(state.listeners, state.snapshot)
      })
      .catch(() => undefined)
      .finally(() => {
        state.inFlight = false
      })
  }

  function tick(): void {
    if (disposed || isHidden()) return
    for (const state of sessionsStates.values()) {
      refreshSessions(state)
    }
    for (const state of messageStates.values()) {
      refreshMessages(state)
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

  function latestMessages(
    wxid: string,
    session: string,
    revokeMode: RevokeMode,
  ): MessagesSubscription {
    const key = `${wxid}|${session}|${revokeMode}`
    let state = messageStates.get(key)
    if (!state) {
      state = {
        key,
        wxid,
        session,
        revokeMode,
        snapshot: { messages: [], revision: 0 },
        listeners: new Set(),
        inFlight: false,
      }
      messageStates.set(key, state)
    }
    const current = state
    return {
      snapshot: () => current.snapshot,
      subscribe: (listener) => {
        current.listeners.add(listener)
        syncTimer()
        return () => {
          current.listeners.delete(listener)
          syncTimer()
        }
      },
    }
  }

  return {
    sessions,
    latestMessages,
    dispose: () => {
      disposed = true
      if (timer) {
        clearInterval(timer)
        timer = null
      }
      sessionsStates.clear()
      messageStates.clear()
    },
  }
}
