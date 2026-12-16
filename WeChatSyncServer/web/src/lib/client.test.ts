import { describe, expect, it } from 'vitest'
import { ApiError, createWechatClient, type Transport } from './client'

class FakeTransport implements Transport {
  paths: string[] = []
  requests: Array<{ path: string; init?: RequestInit }> = []
  private handlers: Array<(path: string, init?: RequestInit) => Promise<Response> | Response>

  constructor(...handlers: Array<(path: string, init?: RequestInit) => Promise<Response> | Response>) {
    this.handlers = handlers
  }

  async send(path: string, init?: RequestInit): Promise<Response> {
    this.paths.push(path)
    this.requests.push({ path, init })
    const handler = this.handlers[Math.min(this.paths.length - 1, this.handlers.length - 1)]
    return handler(path, init)
  }
}

function jsonResponse(value: unknown, status = 200): Response {
  return new Response(JSON.stringify(value), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

describe('WechatClient 领域请求 module', () => {
  it('messagePage 非搜索走 /messages 并保留 revoke/before 参数', async () => {
    const transport = new FakeTransport(() => jsonResponse({ messages: [], nextBefore: null }))
    const client = createWechatClient({ transport })

    await client.messagePage('wxid_a', {
      session: 'sess_1',
      before: 100,
      limit: 5,
      revokeMode: 'original',
    })
    const url = new URL(transport.paths[0], 'http://localhost')
    expect(url.pathname).toBe('/api/web/wxid_a/messages')
    expect(url.searchParams.get('session')).toBe('sess_1')
    expect(url.searchParams.get('limit')).toBe('5')
    expect(url.searchParams.get('before')).toBe('100')
    expect(url.searchParams.get('revoke')).toBe('original')
  })

  it('messagePage 搜索走 /search 并映射过滤参数', async () => {
    const transport = new FakeTransport(() => jsonResponse({ messages: [], nextBefore: null }))
    const client = createWechatClient({ transport })

    await client.messagePage('wxid_a', {
      session: 'sess_1',
      q: ' 转账 ',
      kind: 'transfer',
      sender: 'wxid_sender',
      from: 1000,
      to: 2000,
      includeRevoked: true,
    })
    const url = new URL(transport.paths[0], 'http://localhost')
    expect(url.pathname).toBe('/api/web/wxid_a/search')
    expect(url.searchParams.get('q')).toBe('转账')
    expect(url.searchParams.get('kind')).toBe('transfer')
    expect(url.searchParams.get('sender')).toBe('wxid_sender')
    expect(url.searchParams.get('from')).toBe('1000')
    expect(url.searchParams.get('to')).toBe('2000')
    expect(url.searchParams.get('includeRevoked')).toBe('true')
  })

  it('401 调用 onUnauthorized 并抛出 ApiError', async () => {
    const transport = new FakeTransport(() => new Response('未登录', { status: 401 }))
    let hit = 0
    const client = createWechatClient({ transport, onUnauthorized: () => { hit += 1 } })
    const error = await client.sessions('wxid_a').catch((reason: unknown) => reason)
    expect(error).toBeInstanceOf(ApiError)
    expect(error).toMatchObject({ status: 401 })
    expect(hit).toBe(1)
  })

  it('媒体引用与朋友圈媒体请求走同一 module', async () => {
    const png = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 0])
    const transport = new FakeTransport(
      () => new Response(png, { status: 200 }),
      () => new Response('not found', { status: 404 }),
    )
    const client = createWechatClient({ transport })
    expect(client.thumbnailUrl('wxid_a', 'sess', 'abc', 42, 'https://fallback'))
      .toBe('/api/web/wxid_a/image?session=sess&md5=abc&t=42')
    expect(client.thumbnailUrl('wxid_a', 'sess', null, 42, 'https://fallback')).toBe('https://fallback')

    const loaded = await client.loadMomentMedia('wxid_a', {
      url: 'http://example.com/a.jpg',
      thumb: null,
      key: null,
      token: 'tok',
      kind: 'image',
    })
    const path = transport.paths[0]
    expect(path).toContain('/api/web/wxid_a/sns-media?url=')
    expect(decodeURIComponent(path)).toContain('https://example.com/a.jpg?token=tok&idx=1')
    expect(Array.from(loaded.bytes.slice(0, 4))).toEqual([0x89, 0x50, 0x4e, 0x47])
  })
})
