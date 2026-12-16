import { WECHAT_EMOJI_ALIASES } from './wechat-emoji-data'

export interface WechatToken {
  kind: 'text' | 'emoji'
  text: string
  src?: string
}

const BASE = import.meta.env?.BASE_URL ?? '/'
const EMOJI_SRC: Record<string, string> = {}

for (const [file, aliases] of WECHAT_EMOJI_ALIASES) {
  for (const alias of aliases) EMOJI_SRC[alias] = `${BASE}wxemoji/${file}`
}

const PATTERN = new RegExp(
  Object.keys(EMOJI_SRC)
    .sort((left, right) => right.length - left.length)
    .map((key) => key.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'))
    .join('|'),
  'gu',
)

/** 把正文拆成文本 / 微信表情别名（最长别名优先，保留未命中文本的原始顺序）。 */
export function splitWechatEmoji(text: string): WechatToken[] {
  if (!text) return []
  const tokens: WechatToken[] = []
  let offset = 0
  for (const match of text.matchAll(PATTERN)) {
    const index = match.index ?? 0
    if (index > offset) tokens.push({ kind: 'text', text: text.slice(offset, index) })
    tokens.push({ kind: 'emoji', text: match[0], src: EMOJI_SRC[match[0]] })
    offset = index + match[0].length
  }
  if (offset < text.length) tokens.push({ kind: 'text', text: text.slice(offset) })
  return tokens
}
