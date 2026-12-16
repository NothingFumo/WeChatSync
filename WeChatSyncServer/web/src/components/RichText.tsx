import { splitHighlight } from '@/lib/highlight'
import { splitWechatEmoji } from '@/lib/wechat-emoji'

interface RichTextProps {
  text?: string | null
  query?: string
}

/**
 * 微信正文渲染：命中表情别名时替换为微信内置表情图（[微笑] → 表情图片），
 * 其余文本按搜索词高亮。换行由外部 whitespace-pre-wrap 处理。
 */
export function RichText({ text, query }: RichTextProps) {
  const tokens = splitWechatEmoji(text ?? '')
  return (
    <>
      {tokens.map((token, tokenIndex) => {
        if (token.kind === 'emoji' && token.src) {
          return (
            <img
              key={tokenIndex}
              src={token.src}
              alt={token.text}
              title={token.text}
              draggable={false}
              className="mx-[1px] inline-block h-[22px] w-[22px] align-[-4px]"
            />
          )
        }
        if (!query) return <span key={tokenIndex}>{token.text}</span>
        return (
          <span key={tokenIndex}>
            {splitHighlight(token.text, query).map((segment, segmentIndex) =>
              segment.hit ? (
                <mark key={segmentIndex} className="rounded-[2px] bg-[#ffe08a] px-[1px] text-inherit">
                  {segment.text}
                </mark>
              ) : (
                <span key={segmentIndex}>{segment.text}</span>
              ),
            )}
          </span>
        )
      })}
    </>
  )
}
