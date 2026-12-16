import type { Session } from './generated/contract'

export const HOLDER_SUBSCRIPTION = 'brandsessionholder'
export const HOLDER_SERVICE = 'brandservicesessionholder'

export interface SessionRow {
  kind: 'session'
  session: Session
  sortTimestamp: number
}

export interface GroupRow {
  kind: 'group'
  key: 'subscription' | 'service'
  title: string
  holder: Session | null
  members: Session[]
  unread: number
  sortTimestamp: number
}

export type ChatRow = SessionRow | GroupRow

function timestampOf(session: Session): number {
  return session.sortTimestamp ?? session.lastTimestamp ?? 0
}

function matchesQuery(session: Session, query: string): boolean {
  if (!query) return true
  return (
    session.displayName.toLowerCase().includes(query) ||
    (session.summary ?? '').toLowerCase().includes(query) ||
    session.username.toLowerCase().includes(query)
  )
}

function buildGroup(
  key: 'subscription' | 'service',
  sessions: Session[],
  query: string,
): GroupRow | null {
  const holderName = key === 'subscription' ? HOLDER_SUBSCRIPTION : HOLDER_SERVICE
  const holder = sessions.find((s) => s.username === holderName) ?? null
  const allMembers = sessions
    .filter((s) => s.username !== holderName && s.username.startsWith('gh_'))
    .filter((s) => (s.category ?? 'subscription') === key)
    .sort((a, b) => timestampOf(b) - timestampOf(a))

  if (!holder && allMembers.length === 0) return null

  const holderMatches = holder ? matchesQuery(holder, query) : false
  const matchingMembers = query ? allMembers.filter((s) => matchesQuery(s, query)) : allMembers
  // 组名/summary 命中但成员都不命中时，展示全部成员；否则只展示命中的成员
  const members = !query ? allMembers : matchingMembers.length > 0 ? matchingMembers : allMembers
  if (query && !holderMatches && matchingMembers.length === 0) return null

  const unread = holder?.unreadCount ?? allMembers.reduce((sum, s) => sum + (s.unreadCount ?? 0), 0)
  const sortTimestamp = Math.max(
    holder ? timestampOf(holder) : 0,
    ...allMembers.map(timestampOf),
  )

  return {
    kind: 'group',
    key,
    title: key === 'subscription' ? '订阅号' : '服务号',
    holder,
    members,
    unread,
    sortTimestamp,
  }
}

/**
 * 会话列表投影：普通会话 + 公众号折叠组。
 * 公众号/服务号（`gh_*`）不再作为顶层会话，按 biz_info 分类收进两组；
 * holder 会话（brandsessionholder 等）没有消息表，只作为组元信息，不单独展示。
 */
export function buildChatRows(sessions: Session[], query = ''): ChatRow[] {
  const q = query.trim().toLowerCase()
  const rows: ChatRow[] = []

  const groups = [
    buildGroup('subscription', sessions, q),
    buildGroup('service', sessions, q),
  ].filter((g): g is GroupRow => g !== null)

  for (const session of sessions) {
    if (session.username === HOLDER_SUBSCRIPTION || session.username === HOLDER_SERVICE) continue
    if (session.username.startsWith('gh_')) continue
    if (session.category) continue
    if (!matchesQuery(session, q)) continue
    rows.push({ kind: 'session', session, sortTimestamp: timestampOf(session) })
  }

  return [...rows, ...groups].sort((a, b) => b.sortTimestamp - a.sortTimestamp)
}
