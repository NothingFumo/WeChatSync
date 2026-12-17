import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { createWechatClient, type Transport } from './client'
import {
  canPollLive,
  createChatFeed,
  DEFAULT_CHAT_CRITERIA,
  mergeMessages,
  type TickSource,
} from './chatFeed'
import type { Message, TextMessage } from './generated/contract'

function jsonResponse(value: unknown, status = 200): Response {
  return new Response(JSON.stringify(value), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

class ScriptedTransport implements Transport {
  paths: string[] = []
  handler: (path: string, init?: RequestInit) => Promise<Response> | Response

  constructor(handler: (path: string, init?: RequestInit) => Promise<Response> | Response) {
    this.handler = handler
  }

  send(path: string, init?: RequestInit): Promise<Response> {
    this.paths.push(path)
    return Promise.resolve(this.handler(path, init))
  }
}

function text(sortSeq: number, content: string): TextMessage {
  return {
    kind: 'text',
    localId: sortSeq,
    serverId: sortSeq,
    createTime: 1_700_000_000 + sortSeq,
    sortSeq,
    isSend: false,
    sender: 'wxid_peer',
    content,
  }
}

function manualTicks(): {
  source: TickSource
  listenerCount: () => number
  emit: () => void
} {
  const listeners = new Set<() => void>()
  return {
    source: {
      onTick(listener) {
        listeners.add(listener)
        return () => {
          listeners.delete(listener)
        }
      },
    },
    listenerCount: () => listeners.size,
    emit: () => {
      for (const listener of Array.from(listeners)) listener()
    },
  }
}

beforeEach(() => {
  vi.useFakeTimers()
})

afterEach(() => {
  vi.useRealTimers()
})

async function settle(): Promise<void> {
  await vi.advanceTimersByTimeAsync(0)
}

function lastPath(transport: ScriptedTransport): string {
  return transport.paths[transport.paths.length - 1] ?? ''
}

describe('mergeMessages', () => {
  it('把新消息放到头部并保留已加载的较早历史', () => {
    const previous = [text(10, '旧2'), text(9, '旧1')]
    const latest = [text(12, '新2'), text(11, '新1'), text(10, '旧2')]
    const merged = mergeMessages(previous, latest)
    expect(merged.map((m) => m.sortSeq)).toEqual([12, 11, 10, 9])
  })

  it('每一条消息发生撤回等变化时采用服务端最新版本', () => {
    const previous = [text(10, '原文')]
    const changed = { ...text(10, '已更新') }
    const merged = mergeMessages(previous, [changed])
    expect(merged[0]).toBe(changed)
    expect(merged[0].kind === 'text' ? merged[0].content : '').toBe('已更新')
  })

  it('没有变化时返回原数组引用', () => {
    const previous = [text(10, '同一条')]
    expect(mergeMessages(previous, [text(10, '同一条')])).toBe(previous)
  })
})

describe('canPollLive', () => {
  it('默认开启，搜索筛选或锚点上下文下暂停', () => {
    expect(canPollLive(DEFAULT_CHAT_CRITERIA, null)).toBe(true)
    expect(canPollLive({ ...DEFAULT_CHAT_CRITERIA, query: '转账' }, null)).toBe(false)
    expect(canPollLive({ ...DEFAULT_CHAT_CRITERIA, kind: 'file' }, null)).toBe(false)
    expect(canPollLive({ ...DEFAULT_CHAT_CRITERIA, sender: 'wxid' }, null)).toBe(false)
    expect(canPollLive({ ...DEFAULT_CHAT_CRITERIA, fromDate: '2026-01-01' }, null)).toBe(false)
    expect(canPollLive(DEFAULT_CHAT_CRITERIA, 10)).toBe(false)
  })
})

describe('chat feed module', () => {
  it('首屏加载、搜索条件映射（日期/revoke/includeRevoked）与锚点清理', async () => {
    const transport = new ScriptedTransport((path) => {
      if (path.includes('/search')) {
        return jsonResponse({ messages: [text(20, '搜索命中')], nextBefore: null })
      }
      return jsonResponse({ messages: [text(10, '首屏')], nextBefore: 5 })
    })
    const client = createWechatClient({ transport })
    const ticks = manualTicks()
    const feed = createChatFeed(client, ticks.source, 'wxid_a', 'sess_1')
    const listener = vi.fn()
    const unsubscribe = feed.subscribe(listener)

    expect(feed.snapshot().loading).toBe(true)
    await settle()
    expect(feed.snapshot().messages.map((m) => m.sortSeq)).toEqual([10])
    expect(feed.snapshot().nextBefore).toBe(5)
    expect(feed.snapshot().replyRevision).toBe(1)
    expect(feed.snapshot().loading).toBe(false)
    expect(transport.paths[0]).toBe('/api/web/wxid_a/messages?session=sess_1&limit=50&revoke=marker')
    expect(listener).toHaveBeenCalled()

    feed.setQuery('转账')
    feed.setFilter('kind', 'file')
    feed.setFilter('sender', 'wxid_x')
    feed.setFilter('fromDate', '2026-01-01')
    feed.setFilter('toDate', '2026-01-02')
    feed.setRevokeMode('original')
    await settle()

    const searchPath = lastPath(transport)
    expect(searchPath).toContain('/api/web/wxid_a/search?')
    const params = new URLSearchParams(searchPath.split('?')[1])
    expect(params.get('q')).toBe('转账')
    expect(params.get('kind')).toBe('file')
    expect(params.get('sender')).toBe('wxid_x')
    expect(params.get('includeRevoked')).toBe('true')
    expect(params.get('from')).toBe(String(Math.floor(new Date('2026-01-01T00:00:00').getTime() / 1000)))
    expect(params.get('to')).toBe(String(Math.floor(new Date('2026-01-02T23:59:59').getTime() / 1000)))
    expect(feed.snapshot().messages.map((m) => m.sortSeq)).toEqual([20])

    feed.clearFilters()
    await settle()
    const cleared = new URLSearchParams(lastPath(transport).split('?')[1])
    expect(cleared.get('kind')).toBeNull()
    expect(cleared.get('sender')).toBeNull()
    expect(cleared.get('from')).toBeNull()
    expect(cleared.get('to')).toBeNull()
    expect(cleared.get('q')).toBe('转账')

    feed.openContext(10)
    await settle()
    expect(feed.snapshot().criteria.query).toBe('')
    expect(feed.snapshot().anchor).toBe(10)
    expect(lastPath(transport)).toContain('before=10')
    expect(lastPath(transport)).toContain('revoke=original')

    feed.clearAnchor()
    await settle()
    expect(feed.snapshot().anchor).toBeNull()
    expect(lastPath(transport)).not.toContain('before=10')
    unsubscribe()
  })

  it('loadOlder 追加较早消息、末页停止，stepHit 在结果内夹取', async () => {
    let calls = 0
    const transport = new ScriptedTransport(() => {
      calls++
      return calls === 1
        ? jsonResponse({ messages: [text(10, '十'), text(9, '九')], nextBefore: 8 })
        : jsonResponse({ messages: [text(8, '八'), text(7, '七')], nextBefore: null })
    })
    const client = createWechatClient({ transport })
    const feed = createChatFeed(client, manualTicks().source, 'wxid_a', 'sess_1')
    const unsubscribe = feed.subscribe(() => undefined)
    await settle()

    feed.stepHit(1)
    expect(feed.snapshot().hitIndex).toBe(1)
    feed.stepHit(1)
    expect(feed.snapshot().hitIndex).toBe(1)
    feed.stepHit(-5)
    expect(feed.snapshot().hitIndex).toBe(0)

    await feed.loadOlder()
    expect(feed.snapshot().messages.map((m) => m.sortSeq)).toEqual([10, 9, 8, 7])
    expect(feed.snapshot().nextBefore).toBeNull()
    expect(transport.paths[1]).toContain('before=8')

    await feed.loadOlder()
    expect(transport.paths).toHaveLength(2)
    unsubscribe()
  })

  it('live 轮询经共享 cadence 合并进单一列表；搜索/筛选暂停并在恢复后继续', async () => {
    let messagesCalls = 0
    let livePage: Message[] = [text(11, '新'), text(10, '旧')]
    const transport = new ScriptedTransport((path) => {
      if (path.includes('/search')) {
        return jsonResponse({ messages: [text(20, '搜索命中')], nextBefore: null })
      }
      messagesCalls++
      if (messagesCalls === 1) {
        return jsonResponse({ messages: [text(10, '旧'), text(8, '更旧')], nextBefore: 7 })
      }
      return jsonResponse({ messages: livePage, nextBefore: null })
    })
    const client = createWechatClient({ transport })
    const ticks = manualTicks()
    const feed = createChatFeed(client, ticks.source, 'wxid_a', 'sess_1')
    const unsubscribe = feed.subscribe(() => undefined)
    await settle()
    expect(feed.snapshot().messages.map((m) => m.sortSeq)).toEqual([10, 8])
    expect(ticks.listenerCount()).toBe(1)
    expect(feed.snapshot().liveEnabled).toBe(true)

    // 共享 cadence tick → 拉最新页并 merge 进同一条列表，保留较早历史
    ticks.emit()
    await settle()
    expect(feed.snapshot().messages.map((m) => m.sortSeq)).toEqual([11, 10, 8])
    expect(feed.snapshot().revision).toBe(1)
    expect(feed.snapshot().replyRevision).toBe(1)

    // 撤回等变化采用最新版本
    livePage = [text(11, '新'), { ...text(10, '旧'), content: '已更新' }]
    ticks.emit()
    await settle()
    const updated = feed.snapshot().messages.find((m) => m.sortSeq === 10)
    expect(updated?.kind === 'text' ? updated.content : '').toBe('已更新')
    expect(feed.snapshot().messages.map((m) => m.sortSeq)).toEqual([11, 10, 8])
    expect(feed.snapshot().revision).toBe(2)

    // 搜索下暂停：不再注册 tick listener
    feed.setQuery('搜索')
    await settle()
    expect(feed.snapshot().messages.map((m) => m.sortSeq)).toEqual([20])
    expect(feed.snapshot().liveEnabled).toBe(false)
    expect(ticks.listenerCount()).toBe(0)
    const pathsWhilePaused = transport.paths.length
    ticks.emit()
    await settle()
    expect(transport.paths.length).toBe(pathsWhilePaused)

    // 清空搜索恢复 live；reload 后 tick merge 保留列表中的较早消息
    feed.setQuery('')
    await settle()
    expect(feed.snapshot().liveEnabled).toBe(true)
    expect(ticks.listenerCount()).toBe(1)
    livePage = [text(12, '最新'), text(11, '新')]
    ticks.emit()
    await settle()
    expect(feed.snapshot().messages.map((m) => m.sortSeq)).toEqual([12, 11, 10])

    // 切换撤回视图：reload 与后续 tick 都用新 revoke 参数
    feed.setRevokeMode('hide')
    await settle()
    expect(lastPath(transport)).toContain('revoke=hide')
    livePage = [text(13, '再来')]
    ticks.emit()
    await settle()
    expect(lastPath(transport)).toContain('revoke=hide')
    expect(feed.snapshot().messages.map((m) => m.sortSeq)).toEqual([13, 12, 11])

    // 退订后停止轮询
    unsubscribe()
    expect(ticks.listenerCount()).toBe(0)
    const pathsAfterUnsubscribe = transport.paths.length
    ticks.emit()
    await settle()
    expect(transport.paths.length).toBe(pathsAfterUnsubscribe)
  })
})
