import { afterEach, describe, expect, it, vi } from 'vitest'
import { createWechatClient, type Transport } from './client'
import { canPollLiveMessages, createLiveRefresh, mergeLatestMessages } from './liveRefresh'
import type { Message, Session, TextMessage } from './generated/contract'
import type { RevokeMode } from './types'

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

function session(username: string, summary: string): Session {
  return {
    username,
    displayName: username,
    type: 0,
    summary,
    lastTimestamp: 1,
    sortTimestamp: 1,
    lastMsgType: 0,
    unreadCount: 0,
    avatarMd5: null,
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

describe('mergeLatestMessages', () => {
  it('把新消息放到头部并保留已加载的较早历史', () => {
    const previous = [text(10, '旧2'), text(9, '旧1')]
    const latest = [text(12, '新2'), text(11, '新1'), text(10, '旧2')]
    const merged = mergeLatestMessages(previous, latest)
    expect(merged.map((m) => m.sortSeq)).toEqual([12, 11, 10, 9])
  })

  it('每一条消息发生撤回等变化时采用服务端最新版本', () => {
    const previous = [text(10, '原文')]
    const changed = { ...text(10, '已更新') }
    const merged = mergeLatestMessages(previous, [changed])
    expect(merged[0]).toBe(changed)
    expect(merged[0].kind === 'text' ? merged[0].content : '').toBe('已更新')
  })

  it('没有变化时返回原数组引用', () => {
    const previous = [text(10, '同一条')]
    expect(mergeLatestMessages(previous, [text(10, '同一条')])).toBe(previous)
  })
})

describe('canPollLiveMessages', () => {
  const base = { query: '', kind: 'all', sender: '', fromDate: '', toDate: '', anchor: null }

  it('默认开启，搜索筛选或锚点上下文下暂停', () => {
    expect(canPollLiveMessages(base)).toBe(true)
    expect(canPollLiveMessages({ ...base, query: '转账' })).toBe(false)
    expect(canPollLiveMessages({ ...base, kind: 'file' })).toBe(false)
    expect(canPollLiveMessages({ ...base, sender: 'wxid' })).toBe(false)
    expect(canPollLiveMessages({ ...base, fromDate: '2026-01-01' })).toBe(false)
    expect(canPollLiveMessages({ ...base, anchor: 10 })).toBe(false)
  })
})

describe('createLiveRefresh sessions', () => {
  afterEach(() => {
    vi.useRealTimers()
  })

  it('立即加载 sessions，并在刷新时保持 selected-session 一致性', async () => {
    vi.useFakeTimers()
    let list = [session('wxid_a', 'one'), session('wxid_b', 'two')]
    const transport = new ScriptedTransport(() => jsonResponse(list))
    const client = createWechatClient({ transport })
    const live = createLiveRefresh(client, { intervalMs: 2000, isHidden: () => false })
    const sub = live.sessions('wxid_main')
    sub.subscribe(() => undefined)

    await vi.advanceTimersByTimeAsync(0)
    expect(sub.snapshot().sessions).toHaveLength(2)
    expect(transport.paths).toHaveLength(1)
    expect(transport.paths[0]).toContain('/api/web/wxid_main/sessions')

    sub.select(sub.snapshot().sessions[0])
    list = [session('wxid_a', 'updated'), session('wxid_b', 'two')]
    await vi.advanceTimersByTimeAsync(2000)
    expect(sub.snapshot().selected?.summary).toBe('updated')

    list = [session('wxid_b', 'two')]
    await vi.advanceTimersByTimeAsync(2000)
    expect(sub.snapshot().selected?.username).toBe('wxid_a')
    live.dispose()
  })

  it('首次失败显示错误，之后后台失败静默且保留原有快照', async () => {
    vi.useFakeTimers()
    let fail = true
    const transport = new ScriptedTransport(() =>
      fail ? new Response('unavailable', { status: 500 }) : jsonResponse([session('wxid_a', 'ok')]),
    )
    const client = createWechatClient({ transport })
    const live = createLiveRefresh(client, { intervalMs: 2000, isHidden: () => false })
    const sub = live.sessions('wxid_main')
    sub.subscribe(() => undefined)

    await vi.advanceTimersByTimeAsync(0)
    expect(sub.snapshot().error).toBeTruthy()

    fail = false
    await vi.advanceTimersByTimeAsync(2000)
    expect(sub.snapshot().error).toBeNull()
    expect(sub.snapshot().sessions).toHaveLength(1)

    fail = true
    await vi.advanceTimersByTimeAsync(2000)
    expect(sub.snapshot().error).toBeNull()
    expect(sub.snapshot().sessions).toHaveLength(1)
    live.dispose()
  })
})

describe('createLiveRefresh latest messages', () => {
  afterEach(() => {
    vi.useRealTimers()
  })

  it('单一 cadence 轮询消息、合并更新、支持 visibility 暂停并在退订后停止', async () => {
    vi.useFakeTimers()
    let hidden = false
    let pageMessages: Message[] = [text(1, 'one')]
    const transport = new ScriptedTransport(() =>
      jsonResponse({ messages: pageMessages, nextBefore: null }),
    )
    const client = createWechatClient({ transport })
    const live = createLiveRefresh(client, { intervalMs: 2000, isHidden: () => hidden })
    const sub = live.latestMessages('wxid_main', 'sess_1', 'marker' as RevokeMode)
    const listener = vi.fn()
    const unsubscribe = sub.subscribe(listener)

    expect(transport.paths).toHaveLength(0)
    await vi.advanceTimersByTimeAsync(2000)
    expect(sub.snapshot().messages.map((m) => m.sortSeq)).toEqual([1])
    expect(sub.snapshot().revision).toBe(1)
    expect(transport.paths[0]).toContain('/api/web/wxid_main/messages')

    pageMessages = [text(2, 'two'), text(1, 'one')]
    await vi.advanceTimersByTimeAsync(2000)
    expect(sub.snapshot().messages.map((m) => m.sortSeq)).toEqual([2, 1])
    expect(sub.snapshot().revision).toBe(2)

    const calls = listener.mock.calls.length
    await vi.advanceTimersByTimeAsync(2000)
    expect(sub.snapshot().revision).toBe(2)
    expect(listener.mock.calls.length).toBe(calls)

    hidden = true
    const pathsBeforeHidden = transport.paths.length
    await vi.advanceTimersByTimeAsync(2000)
    expect(transport.paths.length).toBe(pathsBeforeHidden)

    hidden = false
    await vi.advanceTimersByTimeAsync(2000)
    expect(transport.paths.length).toBe(pathsBeforeHidden + 1)

    unsubscribe()
    const pathsAfterUnsubscribe = transport.paths.length
    await vi.advanceTimersByTimeAsync(4000)
    expect(transport.paths.length).toBe(pathsAfterUnsubscribe)
    live.dispose()
  })
})
