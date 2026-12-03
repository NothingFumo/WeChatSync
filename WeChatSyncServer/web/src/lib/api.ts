const TOKEN_KEY = 'wcss_token'

export class ApiError extends Error {
  status: number
  constructor(status: number, message: string) {
    super(message)
    this.status = status
  }
}

export const auth = {
  get token(): string {
    return localStorage.getItem(TOKEN_KEY) ?? ''
  },
  set(token: string) {
    localStorage.setItem(TOKEN_KEY, token)
  },
  clear() {
    localStorage.removeItem(TOKEN_KEY)
  },
}

async function request<T>(path: string, init: RequestInit = {}): Promise<T> {
  const headers = new Headers(init.headers)
  const token = auth.token
  if (token) headers.set('Authorization', `Bearer ${token}`)
  let body = init.body
  if (body && typeof body !== 'string') {
    headers.set('Content-Type', 'application/json')
    body = JSON.stringify(body)
  }
  const resp = await fetch(path, { ...init, headers, body })
  if (resp.status === 401) {
    auth.clear()
    if (!location.hash.startsWith('#/login')) location.hash = '#/login'
    throw new ApiError(401, '未登录')
  }
  if (!resp.ok) {
    const text = await resp.text().catch(() => '')
    throw new ApiError(resp.status, text || `HTTP ${resp.status}`)
  }
  if (resp.status === 204) return undefined as T
  return (await resp.json()) as T
}

export const api = {
  get: <T>(path: string) => request<T>(path),
  post: <T>(path: string, body?: unknown) =>
    request<T>(path, { method: 'POST', body: body as BodyInit | undefined }),
  /** 媒体接口用 query token 鉴权（img/video/a 标签无法带 Header）。 */
  mediaUrl(path: string) {
    const sep = path.includes('?') ? '&' : '?'
    return `${path}${sep}token=${encodeURIComponent(auth.token)}`
  },
  avatarUrl(wxid: string, user?: string | null, md5?: string | null) {
    if (user) return api.mediaUrl(`/api/web/${wxid}/avatar?user=${encodeURIComponent(user)}`)
    if (md5) return api.mediaUrl(`/api/web/${wxid}/avatar?md5=${encodeURIComponent(md5)}`)
    return undefined
  },
}
