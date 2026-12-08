/** 高亮切分后的一段：`hit` 为 true 表示这段是搜索命中的词。 */
export interface HighlightSegment {
  text: string
  hit: boolean
}

const escapeRegExp = (value: string) => value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')

/**
 * 把文本按搜索词切成"命中/未命中"的片段。
 *
 * 服务端 FTS 的 `MATCH` 在中英文上都等价于子串匹配（`MMFtsTokenizer` 逐字分词），
 * 所以这里直接按词切即可，不需要协议里额外传一份带标记的高亮串。
 * 多个词按空格拆开、长的优先，避免 "a" 抢先吃掉 "aa"。
 */
export function splitHighlight(text: string, query?: string): HighlightSegment[] {
  if (!text) return []
  const terms = (query ?? '')
    .split(/\s+/)
    .map((term) => term.trim())
    .filter((term) => term.length > 0)
    .sort((left, right) => right.length - left.length)
  if (terms.length === 0) return [{ text, hit: false }]

  const pattern = new RegExp(terms.map(escapeRegExp).join('|'), 'gi')
  const segments: HighlightSegment[] = []
  let last = 0
  let match: RegExpExecArray | null
  while ((match = pattern.exec(text)) !== null) {
    if (match.index > last) segments.push({ text: text.slice(last, match.index), hit: false })
    segments.push({ text: match[0], hit: true })
    last = match.index + match[0].length
    // 空匹配保护：正则都能匹配空串时防止死循环
    if (match[0].length === 0) pattern.lastIndex += 1
  }
  if (last < text.length) segments.push({ text: text.slice(last), hit: false })
  return segments
}
