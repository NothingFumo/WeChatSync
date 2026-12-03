export class ApiError extends Error {
  status: number
  constructor(status: number, message: string) {
    super(message)
    this.status = status
  }
}

export const auth = {
  clear() {
    // 会话保存在 HttpOnly cookie 中，前端不需要也不应该读取 token。
  },
}

async function request<T>(path: string, init: RequestInit = {}): Promise<T> {
  const headers = new Headers(init.headers)
  let body = init.body
  if (body && typeof body !== 'string') {
    headers.set('Content-Type', 'application/json')
    body = JSON.stringify(body)
  }
  const resp = await fetch(path, { ...init, headers, body, credentials: 'same-origin' })
  if (resp.status === 401) {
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
  /** 媒体接口依赖同源 cookie 鉴权（img/video/a 标签会自动携带）。 */
  mediaUrl(path: string) {
    return path
  },
  avatarUrl(wxid: string, user?: string | null, md5?: string | null) {
    if (user) return api.mediaUrl(`/api/web/${wxid}/avatar?user=${encodeURIComponent(user)}`)
    if (md5) return api.mediaUrl(`/api/web/${wxid}/avatar?md5=${encodeURIComponent(md5)}`)
    return undefined
  },
}
