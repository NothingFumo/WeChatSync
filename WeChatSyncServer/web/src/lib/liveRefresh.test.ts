import { afterEach, describe, expect, it, vi } from 'vitest'
import { createWechatClient, type Transport } from './client'
import { createLiveRefresh } from './liveRefresh'
import type { Session } from './generated/contract'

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

describe('createLiveRefresh onTick cadence', () => {
  afterEach(() => {
    vi.useRealTimers()
  })

  it('可见时按 interval 触发 onTick，hidden 暂停，退订后停止', async () => {
    vi.useFakeTimers()
    let hidden = false
    const transport = new ScriptedTransport(() => jsonResponse([]))
    const client = createWechatClient({ transport })
    const live = createLiveRefresh(client, { intervalMs: 2000, isHidden: () => hidden })
    const ticks = vi.fn()
    const unsubscribe = live.onTick(ticks)

    await vi.advanceTimersByTimeAsync(2000)
    expect(ticks).toHaveBeenCalledTimes(1)
    expect(transport.paths).toHaveLength(0)

    hidden = true
    await vi.advanceTimersByTimeAsync(2000)
    expect(ticks).toHaveBeenCalledTimes(1)

    hidden = false
    await vi.advanceTimersByTimeAsync(2000)
    expect(ticks).toHaveBeenCalledTimes(2)

    unsubscribe()
    await vi.advanceTimersByTimeAsync(4000)
    expect(ticks).toHaveBeenCalledTimes(2)
    live.dispose()
  })

  it('sessions 与 onTick 共用单一 interval（一次 tick 同时刷新两者）', async () => {
    vi.useFakeTimers()
    let fetches = 0
    const transport = new ScriptedTransport(() => {
      fetches++
      return jsonResponse([session('wxid_a', 'one')])
    })
    const client = createWechatClient({ transport })
    const live = createLiveRefresh(client, { intervalMs: 2000, isHidden: () => false })
    const sub = live.sessions('wxid_main')
    const unsubscribeSessions = sub.subscribe(() => undefined)
    const ticks = vi.fn()
    const unsubscribeTicks = live.onTick(ticks)

    await vi.advanceTimersByTimeAsync(0)
    expect(fetches).toBe(1) // 首次加载立即触发，不计入 cadence

    await vi.advanceTimersByTimeAsync(2000)
    expect(fetches).toBe(2)
    expect(ticks).toHaveBeenCalledTimes(1)

    unsubscribeSessions()
    unsubscribeTicks()
    await vi.advanceTimersByTimeAsync(4000)
    expect(fetches).toBe(2)
    expect(ticks).toHaveBeenCalledTimes(1)
    live.dispose()
  })
})
