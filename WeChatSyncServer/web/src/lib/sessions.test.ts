import { describe, expect, it } from 'vitest'
import { buildChatRows, HOLDER_SERVICE, HOLDER_SUBSCRIPTION } from './sessions'
import type { Session } from './generated/contract'

function session(partial: Partial<Session> & { username: string }): Session {
  return {
    displayName: partial.username,
    type: 0,
    summary: null,
    lastTimestamp: null,
    sortTimestamp: 0,
    lastMsgType: null,
    unreadCount: 0,
    avatarMd5: null,
    ...partial,
  }
}

describe('buildChatRows', () => {
  it('把公众号按订阅号/服务号折叠，holder 不单独出现', () => {
    const rows = buildChatRows([
      session({ username: HOLDER_SUBSCRIPTION, displayName: '订阅号', sortTimestamp: 300, unreadCount: 9 }),
      session({ username: HOLDER_SERVICE, displayName: '服务号', sortTimestamp: 200, unreadCount: 3 }),
      session({ username: 'gh_sub', displayName: '订阅号A', category: 'subscription', sortTimestamp: 100 }),
      session({ username: 'gh_svc', displayName: '服务号B', category: 'service', sortTimestamp: 150 }),
      session({ username: 'wxid_friend', displayName: '好友', sortTimestamp: 250 }),
    ])

    expect(rows.map((r) => (r.kind === 'group' ? r.key : r.session.username))).toEqual([
      'subscription',
      'wxid_friend',
      'service',
    ])
    const subscription = rows[0]
    expect(subscription.kind).toBe('group')
    if (subscription.kind === 'group') {
      expect(subscription.members.map((m) => m.username)).toEqual(['gh_sub'])
      expect(subscription.unread).toBe(9)
    }
  })

  it('没有 holder 时仍按成员生成组，未读数求和', () => {
    const rows = buildChatRows([
      session({ username: 'gh_a', category: 'subscription', unreadCount: 2, sortTimestamp: 10 }),
      session({ username: 'gh_b', category: 'service', unreadCount: 5, sortTimestamp: 20 }),
    ])
    expect(rows).toHaveLength(2)
    const service = rows[0]
    expect(service.kind).toBe('group')
    if (service.kind === 'group') expect(service.unread).toBe(5)
  })

  it('搜索命中成员时保留组且只保留命中成员', () => {
    const rows = buildChatRows(
      [
        session({ username: HOLDER_SUBSCRIPTION, displayName: '订阅号', sortTimestamp: 30 }),
        session({ username: 'gh_java', displayName: 'Java面试教程', category: 'subscription', sortTimestamp: 20 }),
        session({ username: 'gh_life', displayName: '生活号', category: 'subscription', sortTimestamp: 10 }),
      ],
      'java',
    )
    expect(rows).toHaveLength(1)
    const group = rows[0]
    expect(group.kind).toBe('group')
    if (group.kind === 'group') expect(group.members.map((m) => m.username)).toEqual(['gh_java'])
  })

  it('holder 命中但成员也命中时，成员仍然按搜索词过滤', () => {
    const rows = buildChatRows(
      [
        session({
          username: HOLDER_SUBSCRIPTION,
          displayName: '订阅号',
          summary: 'Hollis: 宇树与中石油联手',
          sortTimestamp: 30,
        }),
        session({ username: 'gh_hollis', displayName: 'Hollis', category: 'subscription', sortTimestamp: 20 }),
        session({ username: 'gh_life', displayName: '生活号', category: 'subscription', sortTimestamp: 10 }),
      ],
      'hollis',
    )
    expect(rows).toHaveLength(1)
    const group = rows[0]
    expect(group.kind).toBe('group')
    if (group.kind === 'group') expect(group.members.map((m) => m.username)).toEqual(['gh_hollis'])
  })

  it('搜索不命中时组被隐藏，普通会话按时间倒序', () => {
    const rows = buildChatRows(
      [
        session({ username: HOLDER_SUBSCRIPTION, displayName: '订阅号', sortTimestamp: 30 }),
        session({ username: 'gh_java', displayName: 'Java面试教程', category: 'subscription', sortTimestamp: 20 }),
        session({ username: 'wxid_b', displayName: '李四', sortTimestamp: 5 }),
        session({ username: 'wxid_a', displayName: '张三', sortTimestamp: 8 }),
      ],
      '张',
    )
    expect(rows.map((r) => (r.kind === 'session' ? r.session.username : r.key))).toEqual(['wxid_a'])
  })
})
