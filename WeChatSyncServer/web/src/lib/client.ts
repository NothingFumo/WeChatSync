import { fixMomentUrl } from '@/lib/format'
import { decryptSns, hasImageMagic, hasMp4Magic } from '@/lib/snsDecrypt'
import type {
  Account,
  Contact,
  MessagePage,
  Moment,
  MomentAuthor,
  MomentMedia,
  Profile,
  Session,
} from '@/lib/generated/contract'
import type { ClientInfo, RevokeMode } from '@/lib/types'

export class ApiError extends Error {
  status: number

  constructor(status: number, message: string) {
    super(message)
    this.status = status
  }
}

export interface Transport {
  send(path: string, init?: RequestInit): Promise<Response>
}

export class FetchTransport implements Transport {
  send(path: string, init?: RequestInit): Promise<Response> {
    return fetch(path, { ...init, credentials: 'same-origin' })
  }
}

export interface StatusResponse {
  passwordSet: boolean
  authenticated: boolean
}

export interface MomentQuery {
  before?: number | null
  limit?: number
  q?: string
  author?: string
  from?: number | null
  to?: number | null
  kind?: string
}

export interface MessageQuery {
  session: string
  before?: number | null
  limit?: number
  revokeMode?: RevokeMode
  q?: string
  kind?: string
  sender?: string
  from?: number
  to?: number
  includeRevoked?: boolean
}

export interface LoadedMomentMedia {
  bytes: Uint8Array
  mime: string
}

export interface WechatClient {
  status(): Promise<StatusResponse>
  login(input: { username: string; password: string; remember: boolean }): Promise<void>
  setup(input: { setupToken: string; username: string; password: string }): Promise<void>
  logout(): Promise<void>
  accounts(): Promise<Account[]>
  clients(): Promise<ClientInfo[]>
  deployToken(): Promise<{ command: string }>
  sendClientCommand(machineId: string, name: string): Promise<void>
  profile(wxid: string): Promise<Profile>
  sessions(wxid: string): Promise<Session[]>
  messagePage(wxid: string, query: MessageQuery): Promise<MessagePage>
  contacts(wxid: string): Promise<Contact[]>
  moments(wxid: string, query?: MomentQuery): Promise<Moment[]>
  momentAuthors(wxid: string): Promise<MomentAuthor[]>
  avatarUrl(wxid: string, user?: string | null, md5?: string | null): string | undefined
  imageUrl(wxid: string, session: string, md5: string, createTime: number): string
  videoUrl(wxid: string, md5: string, createTime: number): string
  thumbnailUrl(
    wxid: string,
    session: string,
    md5: string | null | undefined,
    createTime: number,
    directUrl: string | null | undefined,
  ): string | null
  loadMomentMedia(wxid: string, media: MomentMedia): Promise<LoadedMomentMedia>
}

export interface ClientOptions {
  transport?: Transport
  onUnauthorized?: () => void
}

function defaultUnauthorized(): void {
  if (typeof window !== 'undefined' && !window.location.hash.startsWith('#/login')) {
    window.location.hash = '#/login'
  }
}

function queryString(params: URLSearchParams): string {
  const text = params.toString()
  return text ? `?${text}` : ''
}

function signedMediaUrl(url: string, token?: string | null): string {
  const fixed = fixMomentUrl(url)
  if (!token || /[?&]token=/.test(fixed)) return fixed
  return `${fixed}${fixed.includes('?') ? '&' : '?'}token=${encodeURIComponent(token)}&idx=1`
}

/**
 * 前端领域请求 module：所有 `/api/web` 路径、查询参数与媒体引用解析都在这里。
 * Transport 是唯一 seam：生产用 FetchTransport，预览与测试注入 fake adapter。
 */
export function createWechatClient(options: ClientOptions = {}): WechatClient {
  const transport = options.transport ?? new FetchTransport()
  const onUnauthorized = options.onUnauthorized ?? defaultUnauthorized

  async function requestJson<T>(
    path: string,
    init: { method?: string; body?: unknown; headers?: HeadersInit } = {},
  ): Promise<T> {
    const headers = new Headers(init.headers)
    let body: BodyInit | undefined
    if (init.body !== undefined) {
      if (typeof init.body === 'string') {
        body = init.body
      } else {
        headers.set('Content-Type', 'application/json')
        body = JSON.stringify(init.body)
      }
    }
    const resp = await transport.send(path, { method: init.method, headers, body })
    if (resp.status === 401) {
      onUnauthorized()
      throw new ApiError(401, '未登录')
    }
    if (!resp.ok) {
      const text = await resp.text().catch(() => '')
      throw new ApiError(resp.status, text || `HTTP ${resp.status}`)
    }
    if (resp.status === 204) return undefined as T
    return (await resp.json()) as T
  }

  function mediaPath(wxid: string, suffix: string): string {
    return `/api/web/${encodeURIComponent(wxid)}/${suffix}`
  }

  return {
    status: () => requestJson<StatusResponse>('/api/web/status'),
    login: (input) => requestJson<void>('/api/web/login', { method: 'POST', body: input }),
    setup: (input) => requestJson<void>('/api/web/setup', { method: 'POST', body: input }),
    logout: () => requestJson<void>('/api/web/logout', { method: 'POST' }),
    accounts: () => requestJson<Account[]>('/api/web/accounts'),
    clients: () => requestJson<ClientInfo[]>('/api/web/clients'),
    deployToken: () => requestJson<{ command: string }>('/api/web/deploy/token', { method: 'POST' }),
    sendClientCommand: (machineId, name) =>
      requestJson<void>(`/api/web/clients/${encodeURIComponent(machineId)}/command`, {
        method: 'POST',
        body: { name },
      }),

    profile: (wxid) => requestJson<Profile>(mediaPath(wxid, 'profile')),
    sessions: (wxid) => requestJson<Session[]>(mediaPath(wxid, 'sessions')),
    contacts: (wxid) => requestJson<Contact[]>(mediaPath(wxid, 'contacts')),
    momentAuthors: (wxid) => requestJson<MomentAuthor[]>(mediaPath(wxid, 'moments/authors')),

    messagePage: (wxid, query) => {
      const params = new URLSearchParams()
      params.set('session', query.session)
      params.set('limit', String(query.limit ?? 50))
      const keyword = query.q?.trim()
      if (keyword) {
        if (query.kind && query.kind !== 'all') params.set('kind', query.kind)
        if (query.sender?.trim()) params.set('sender', query.sender.trim())
        if (query.from != null) params.set('from', String(query.from))
        if (query.to != null) params.set('to', String(query.to))
        if (query.includeRevoked) params.set('includeRevoked', 'true')
        params.set('q', keyword)
        return requestJson<MessagePage>(`${mediaPath(wxid, 'search')}${queryString(params)}`)
      }
      if (query.before != null) params.set('before', String(query.before))
      params.set('revoke', query.revokeMode ?? 'marker')
      return requestJson<MessagePage>(`${mediaPath(wxid, 'messages')}${queryString(params)}`)
    },

    moments: (wxid, query = {}) => {
      const params = new URLSearchParams({ limit: String(query.limit ?? 20) })
      if (query.before != null) params.set('before', String(query.before))
      if (query.q?.trim()) params.set('q', query.q.trim())
      if (query.author) params.set('author', query.author)
      if (query.kind && query.kind !== 'all') params.set('kind', query.kind)
      if (query.from != null) params.set('from', String(query.from))
      if (query.to != null) params.set('to', String(query.to))
      return requestJson<Moment[]>(`${mediaPath(wxid, 'moments')}?${params}`)
    },

    avatarUrl: (wxid, user, md5) => {
      if (user) return mediaPath(wxid, `avatar?user=${encodeURIComponent(user)}`)
      if (md5) return mediaPath(wxid, `avatar?md5=${encodeURIComponent(md5)}`)
      return undefined
    },

    imageUrl: (wxid, session, md5, createTime) =>
      mediaPath(
        wxid,
        `image?session=${encodeURIComponent(session)}&md5=${encodeURIComponent(md5)}&t=${createTime}`,
      ),

    videoUrl: (wxid, md5, createTime) =>
      mediaPath(wxid, `video?md5=${encodeURIComponent(md5)}&t=${createTime}`),

    thumbnailUrl: (wxid, session, md5, createTime, directUrl) => {
      if (md5) return mediaPath(wxid, `image?session=${encodeURIComponent(session)}&md5=${encodeURIComponent(md5)}&t=${createTime}`)
      return directUrl || null
    },

    loadMomentMedia: async (wxid, media) => {
      const signed = signedMediaUrl(media.url, media.token)
      const proxyPath = mediaPath(wxid, `sns-media?url=${encodeURIComponent(signed)}`)
      const resp = await transport.send(proxyPath)
      if (resp.status === 401) {
        onUnauthorized()
        throw new ApiError(401, '未登录')
      }
      if (!resp.ok) {
        const text = await resp.text().catch(() => '')
        throw new ApiError(resp.status, text || `HTTP ${resp.status}`)
      }
      const buffer = await resp.arrayBuffer()
      if (media.kind === 'video') {
        const all = new Uint8Array(buffer)
        if (!hasMp4Magic(all) && media.key) {
          try {
            const head = await decryptSns(buffer, media.key, 131072)
            all.set(head, 0)
          } catch {
            // 解密失败时保留原始字节，由 video 元素暴露真实错误
          }
        }
        return { bytes: all, mime: 'video/mp4' }
      }
      let bytes: Uint8Array<ArrayBufferLike> = new Uint8Array(buffer)
      if (!hasImageMagic(bytes) && media.key) {
        try {
          bytes = await decryptSns(buffer, media.key)
        } catch {
          bytes = new Uint8Array(buffer)
        }
      }
      return { bytes, mime: 'application/octet-stream' }
    },
  }
}
