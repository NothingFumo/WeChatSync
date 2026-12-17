import type { Message, MessagePage } from './generated/contract'
import type { WechatClient, MessageQuery } from './client'
import type { RevokeMode } from './types'
import { dateRangeToEpoch } from './dateRange'

export interface ChatCriteria {
  query: string
  kind: string
  sender: string
  fromDate: string
  toDate: string
}

export interface ChatFeedSnapshot {
  criteria: ChatCriteria
  revokeMode: RevokeMode
  anchor: number | null
  hitIndex: number
  messages: Message[]
  nextBefore: number | null
  loading: boolean
  liveEnabled: boolean
  revision: number
  replyRevision: number
}

/** 共享 polling cadence seam：生产为 liveRefresh.onTick，测试可注入手动 tick 源。 */
export interface TickSource {
  onTick(listener: () => void): () => void
}

export interface ChatFeedModule {
  snapshot(): ChatFeedSnapshot
  subscribe(listener: (snapshot: ChatFeedSnapshot) => void): () => void
  setQuery(query: string): void
  setFilter<K extends keyof ChatCriteria>(key: K, value: ChatCriteria[K]): void
  clearFilters(): void
  setRevokeMode(mode: RevokeMode): void
  openContext(anchor: number): void
  clearAnchor(): void
  stepHit(delta: number): void
  loadOlder(): Promise<void>
}

export const DEFAULT_CHAT_CRITERIA: ChatCriteria = {
  query: '',
  kind: 'all',
  sender: '',
  fromDate: '',
  toDate: '',
}

const PAGE_LIMIT = 50

/**
 * 合并实时轮询到的最新一页与本地已加载的较早消息。
 * 列表始终按 sortSeq 倒序排列；同一 sortSeq 以服务端最新版本为准，
 * 无变化时返回原数组引用避免无谓渲染。
 */
export function mergeMessages(previous: Message[], latest: Message[]): Message[] {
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

/** 搜索筛选/锚点上下文下暂停实时轮询；无筛选时开启。 */
export function canPollLive(criteria: ChatCriteria, anchor: number | null): boolean {
  return (
    !criteria.query &&
    criteria.kind === 'all' &&
    !criteria.sender &&
    !criteria.fromDate &&
    !criteria.toDate &&
    anchor === null
  )
}

export function buildMessageQuery(
  session: string,
  criteria: ChatCriteria,
  revokeMode: RevokeMode,
  before: number | null,
): MessageQuery {
  const { from, to } = dateRangeToEpoch(criteria.fromDate, criteria.toDate)
  const keyword = criteria.query.trim()
  return {
    session,
    before: keyword ? undefined : (before ?? undefined),
    limit: PAGE_LIMIT,
    revokeMode,
    q: keyword || undefined,
    kind: criteria.kind,
    sender: criteria.sender,
    from,
    to,
    includeRevoked: keyword ? revokeMode === 'original' : undefined,
  }
}

/**
 * chat feed module：一个会话消息流的唯一状态源。
 * 拥有分页、搜索条件到 MessageQuery 的映射、日期转换、anchor/hit、live merge 与 polling gate；
 * 经 TickSource 消费 live-refresh 的共享 cadence（不再持有第二份消息列表）。
 */
export function createChatFeed(
  client: WechatClient,
  ticks: TickSource,
  wxid: string,
  session: string,
): ChatFeedModule {
  let criteria: ChatCriteria = { ...DEFAULT_CHAT_CRITERIA }
  let revokeMode: RevokeMode = 'marker'
  let anchor: number | null = null
  let hitIndex = 0
  let messages: Message[] = []
  let nextBefore: number | null = null
  let loading = false
  let revision = 0
  let replyRevision = 0
  let generation = 0
  let started = false
  let inFlightLive = false
  const listeners = new Set<(snapshot: ChatFeedSnapshot) => void>()
  let unsubscribeTick: (() => void) | null = null

  function snapshot(): ChatFeedSnapshot {
    return {
      criteria: { ...criteria },
      revokeMode,
      anchor,
      hitIndex,
      messages,
      nextBefore,
      loading,
      liveEnabled: canPollLive(criteria, anchor),
      revision,
      replyRevision,
    }
  }

  function publish(): void {
    syncTick()
    const current = snapshot()
    for (const listener of Array.from(listeners)) {
      listener(current)
    }
  }

  function syncTick(): void {
    const shouldTick = started && canPollLive(criteria, anchor) && listeners.size > 0
    if (shouldTick && !unsubscribeTick) {
      unsubscribeTick = ticks.onTick(() => {
        void pollLatest()
      })
    } else if (!shouldTick && unsubscribeTick) {
      unsubscribeTick()
      unsubscribeTick = null
    }
  }

  async function reload(): Promise<void> {
    const currentGeneration = ++generation
    messages = []
    nextBefore = null
    loading = true
    publish()
    try {
      const page: MessagePage = await client.messagePage(
        wxid,
        buildMessageQuery(session, criteria, revokeMode, criteria.query ? null : anchor),
      )
      if (currentGeneration !== generation) return
      messages = page.messages
      nextBefore = page.nextBefore
      replyRevision++
    } catch {
      // 静默：保持与既有视图一致（loading 结束后显示空态）
    } finally {
      if (currentGeneration === generation) {
        loading = false
        publish()
      }
    }
  }

  async function pollLatest(): Promise<void> {
    if (inFlightLive || !canPollLive(criteria, anchor) || listeners.size === 0) return
    inFlightLive = true
    const currentGeneration = generation
    try {
      const page = await client.messagePage(wxid, {
        session,
        limit: PAGE_LIMIT,
        revokeMode,
      })
      if (currentGeneration !== generation) return
      const merged = mergeMessages(messages, page.messages)
      if (merged === messages) return
      messages = merged
      revision++
      publish()
    } catch {
      // 后台轮询失败静默，保留原有快照
    } finally {
      inFlightLive = false
    }
  }

  function subscribe(listener: (snapshot: ChatFeedSnapshot) => void): () => void {
    listeners.add(listener)
    if (!started) {
      started = true
      void reload()
    } else {
      syncTick()
    }
    return () => {
      listeners.delete(listener)
      syncTick()
    }
  }

  function applyChange(): void {
    if (started) {
      void reload()
    } else {
      publish()
    }
  }

  function setQuery(raw: string): void {
    const next = raw.trim()
    if (criteria.query === next) return
    criteria = { ...criteria, query: next }
    hitIndex = 0
    applyChange()
  }

  function setFilter<K extends keyof ChatCriteria>(key: K, value: ChatCriteria[K]): void {
    if (criteria[key] === value) return
    criteria = { ...criteria, [key]: value }
    applyChange()
  }

  function clearFilters(): void {
    if (criteria.kind === 'all' && !criteria.sender && !criteria.fromDate && !criteria.toDate) return
    criteria = { ...criteria, kind: 'all', sender: '', fromDate: '', toDate: '' }
    applyChange()
  }

  function setRevokeMode(mode: RevokeMode): void {
    if (revokeMode === mode) return
    revokeMode = mode
    applyChange()
  }

  function openContext(anchorSeq: number): void {
    criteria = { ...criteria, query: '' }
    anchor = anchorSeq
    hitIndex = 0
    applyChange()
  }

  function clearAnchor(): void {
    if (anchor === null) return
    anchor = null
    applyChange()
  }

  function stepHit(delta: number): void {
    if (messages.length === 0) return
    const next = Math.min(messages.length - 1, Math.max(0, hitIndex + delta))
    if (next === hitIndex) return
    hitIndex = next
    revision++
    publish()
  }

  async function loadOlder(): Promise<void> {
    if (!started || loading || nextBefore === null) return
    const currentGeneration = generation
    loading = true
    publish()
    try {
      const page = await client.messagePage(
        wxid,
        buildMessageQuery(session, criteria, revokeMode, nextBefore),
      )
      if (currentGeneration !== generation) return
      messages = [...messages, ...page.messages]
      nextBefore = page.nextBefore
    } catch {
      // 静默：滚动重试即可
    } finally {
      if (currentGeneration === generation) {
        loading = false
        publish()
      }
    }
  }

  return {
    snapshot,
    subscribe,
    setQuery,
    setFilter,
    clearFilters,
    setRevokeMode,
    openContext,
    clearAnchor,
    stepHit,
    loadOlder,
  }
}
