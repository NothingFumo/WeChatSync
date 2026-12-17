// @vitest-environment jsdom
import { afterEach, describe, expect, it } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { WechatClientProvider } from './clientContext'
import { useChatFeed } from './chatFeedReact'
import { createWechatClient, type Transport } from './client'
import type { MessagePage, TextMessage } from './generated/contract'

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

class StaticTransport implements Transport {
  paths: string[] = []
  send(path: string): Promise<Response> {
    this.paths.push(path)
    const page: MessagePage = path.includes('/search')
      ? { messages: [text(20, '命中')], nextBefore: null }
      : { messages: [text(10, '首屏')], nextBefore: null }
    return Promise.resolve(
      new Response(JSON.stringify(page), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      }),
    )
  }
}

function Probe() {
  const feed = useChatFeed('wxid_main', 'sess_1')
  const first = feed.messages[0]
  return (
    <div>
      <span data-testid="count">{feed.messages.length}</span>
      <span data-testid="first">{first?.kind === 'text' ? first.content : ''}</span>
      <button type="button" onClick={() => feed.setQuery('hello')}>
        搜索
      </button>
    </div>
  )
}

describe('chat feed React adapter', () => {
  afterEach(() => {
    cleanup()
  })

  it('为会话加载消息并经 module 执行搜索', async () => {
    const transport = new StaticTransport()
    const client = createWechatClient({ transport })
    render(
      <WechatClientProvider client={client}>
        <Probe />
      </WechatClientProvider>,
    )
    await waitFor(() => expect(screen.getByTestId('count').textContent).toBe('1'))
    expect(screen.getByTestId('first').textContent).toBe('首屏')
    expect(transport.paths[0]).toContain('/api/web/wxid_main/messages')

    fireEvent.click(screen.getByRole('button', { name: '搜索' }))
    await waitFor(() => expect(screen.getByTestId('first').textContent).toBe('命中'))
    expect(transport.paths.at(-1)).toContain('/api/web/wxid_main/search?')
  })
})
