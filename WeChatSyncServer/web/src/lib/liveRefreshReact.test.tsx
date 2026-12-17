// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { WechatClientProvider } from './clientContext'
import { useLiveSessions } from './liveRefreshReact'
import { createWechatClient, type Transport } from './client'
import type { Session } from './generated/contract'

class StaticTransport implements Transport {
  paths: string[] = []
  send(path: string): Promise<Response> {
    this.paths.push(path)
    const sessions: Session[] = [
      {
        username: 'wxid_peer',
        displayName: 'Peer',
        type: 0,
        summary: 'hello',
        lastTimestamp: 1,
        sortTimestamp: 1,
        lastMsgType: 0,
        unreadCount: 0,
        avatarMd5: null,
      },
    ]
    return Promise.resolve(
      new Response(JSON.stringify(sessions), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      }),
    )
  }
}

function Probe() {
  const { sessions, selected, select } = useLiveSessions('wxid_main')
  return (
    <div>
      <span data-testid="count">{sessions.length}</span>
      <span data-testid="summary">{selected?.summary ?? ''}</span>
      <button type="button" onClick={() => select(sessions[0] ?? null)}>
        选择
      </button>
    </div>
  )
}

describe('live-refresh React context module', () => {
  afterEach(() => {
    cleanup()
    vi.useRealTimers()
  })

  it('MainPage 通过共享 client context module 消费 sessions 快照并选择会话', async () => {
    vi.useFakeTimers()
    const transport = new StaticTransport()
    const client = createWechatClient({ transport })
    render(
      <WechatClientProvider client={client}>
        <Probe />
      </WechatClientProvider>,
    )
    await act(async () => {
      await vi.advanceTimersByTimeAsync(0)
    })
    expect(screen.getByTestId('count').textContent).toBe('1')
    fireEvent.click(screen.getByRole('button', { name: '选择' }))
    expect(screen.getByTestId('summary').textContent).toBe('hello')
  })
})
