export function fmtTime(ts?: number | null): string {
  if (!ts) return ''
  const d = new Date(ts * 1000)
  const now = new Date()
  const pad = (n: number) => String(n).padStart(2, '0')
  if (d.toDateString() === now.toDateString()) return `${pad(d.getHours())}:${pad(d.getMinutes())}`
  if (d.getFullYear() === now.getFullYear()) return `${d.getMonth() + 1}月${d.getDate()}日`
  return `${d.getFullYear()}/${d.getMonth() + 1}/${d.getDate()}`
}

export function fmtDay(ts?: number | null): string {
  if (!ts) return ''
  const d = new Date(ts * 1000)
  const pad = (n: number) => String(n).padStart(2, '0')
  return `${d.getFullYear()}年${d.getMonth() + 1}月${d.getDate()}日 ${pad(d.getHours())}:${pad(d.getMinutes())}`
}

/** 朋友圈相对时间：刚刚 / N分钟前 / N小时前 / 昨天 / 日期。 */
export function fmtMomentTime(ts?: number | null): string {
  if (!ts) return ''
  const d = new Date(ts * 1000)
  const diffMin = Math.floor((Date.now() - d.getTime()) / 60000)
  if (diffMin < 1) return '刚刚'
  if (diffMin < 60) return `${diffMin}分钟前`
  const now = new Date()
  const yesterday = new Date()
  yesterday.setDate(yesterday.getDate() - 1)
  if (d.toDateString() === now.toDateString()) return `${Math.floor(diffMin / 60)}小时前`
  if (d.toDateString() === yesterday.toDateString()) return '昨天'
  return fmtTime(ts)
}

export function initial(text?: string | null): string {
  return (text || '?').trim().slice(0, 1).toUpperCase()
}

const PALETTE = ['#8FB3A6', '#C2A878', '#9AA3C2', '#C28F8F', '#9CBF9C', '#B39BC8', '#8FAFC2']

export function avatarColor(seed: string): string {
  let hash = 0
  for (const ch of seed) hash = (hash * 31 + ch.charCodeAt(0)) >>> 0
  return PALETTE[hash % PALETTE.length]
}

export function extractXmlValue(xml: string | null | undefined, tag: string): string | null {
  if (!xml) return null
  const match = new RegExp(`<${tag}>([\\s\\S]*?)</${tag}>`, 'i').exec(xml)
  return match ? match[1].trim() : null
}

/**
 * 朋友圈媒体 URL：解 HTML 实体、升级 https，并把缩略图尺寸段（/150、/200、/480）换成 /0 取原图。
 * 与 WeFlow `fixSnsUrl` 的图片处理一致。
 */
export function fixMomentUrl(raw: string): string {
  const unescaped = raw.replace(/&amp;/g, '&').replace(/^http:\/\//, 'https://')
  const [path, query] = unescaped.split('?')
  const fixedPath = path.replace(/\/(?:150|200|480)$/, '/0')
  return query ? `${fixedPath}?${query}` : fixedPath
}
