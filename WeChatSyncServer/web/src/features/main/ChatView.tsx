import { useCallback, useEffect, useRef, useState } from 'react'
import { ChevronLeft, Copy, ImageOff, MapPin, MessagesSquare, Mic, Search } from 'lucide-react'
import { api } from '@/lib/api'
import { extractXmlValue, fmtDay } from '@/lib/format'
import { splitHighlight } from '@/lib/highlight'
import type { Message, MessagePage, RevokeMode, Session } from '@/lib/types'
import { cn } from '@/lib/utils'
import { Avatar } from '@/components/Avatar'
import { Lightbox } from '@/components/Lightbox'
import { Input } from '@/components/ui/input'

interface ChatViewProps {
  wxid: string
  session: Session | null
  onBack: () => void
}

const SEARCH_KINDS: Array<[string, string]> = [
  ['all', '全部类型'],
  ['text', '文本'],
  ['image', '图片'],
  ['voice', '语音'],
  ['video', '视频'],
  ['emoji', '表情'],
  ['location', '位置'],
  ['card', '名片'],
  ['link', '链接'],
  ['file', '文件'],
  ['quote', '引用'],
  ['system', '系统'],
]

const REVOKE_LABELS: Array<[RevokeMode, string]> = [
  ['marker', '原样'],
  ['original', '原文+标记'],
  ['hide', '隐藏撤回'],
]

export function ChatView({ wxid, session, onBack }: ChatViewProps) {
  const [messages, setMessages] = useState<Message[]>([])
  const [nextBefore, setNextBefore] = useState<number | null>(null)
  const [loading, setLoading] = useState(false)
  const [revokeMode, setRevokeMode] = useState<RevokeMode>('marker')
  const [searchInput, setSearchInput] = useState('')
  const [query, setQuery] = useState('')
  const [kind, setKind] = useState('all')
  const [sender, setSender] = useState('')
  const [fromDate, setFromDate] = useState('')
  const [toDate, setToDate] = useState('')
  const [anchor, setAnchor] = useState<number | null>(null)
  const [hitIndex, setHitIndex] = useState(0)
  const [lightbox, setLightbox] = useState<string | null>(null)
  const listRef = useRef<HTMLDivElement>(null)

  const sessionUsername = session?.username ?? null

  const fetchPage = useCallback(
    (before?: number | null): Promise<MessagePage> => {
      const params = new URLSearchParams({ session: sessionUsername ?? '', limit: '50' })
      if (query) {
        params.set('q', query)
        if (kind !== 'all') params.set('kind', kind)
        if (sender.trim()) params.set('sender', sender.trim())
        if (fromDate) {
          const ts = Math.floor(new Date(`${fromDate}T00:00:00`).getTime() / 1000)
          if (Number.isFinite(ts)) params.set('from', String(ts))
        }
        if (toDate) {
          const ts = Math.floor(new Date(`${toDate}T23:59:59`).getTime() / 1000)
          if (Number.isFinite(ts)) params.set('to', String(ts))
        }
        if (revokeMode === 'original') params.set('includeRevoked', 'true')
      } else {
        params.set('revoke', revokeMode)
      }
      if (before) params.set('before', String(before))
      const path = query ? 'search' : 'messages'
      return api.get<MessagePage>(`/api/web/${wxid}/${path}?${params}`)
    },
    [wxid, sessionUsername, query, kind, sender, fromDate, toDate, revokeMode],
  )

  useEffect(() => {
    if (!sessionUsername) {
      setMessages([])
      setNextBefore(null)
      return
    }
    let cancelled = false
    setMessages([])
    setNextBefore(null)
    setLoading(true)
    fetchPage(query ? null : anchor)
      .then((page) => {
        if (cancelled) return
        setMessages(page.messages)
        setNextBefore(page.nextBefore)
        requestAnimationFrame(() => {
          const el = listRef.current
          if (el) el.scrollTop = el.scrollHeight
        })
      })
      .catch(() => undefined)
      .finally(() => {
        if (!cancelled) setLoading(false)
      })
    return () => {
      cancelled = true
    }
  }, [sessionUsername, fetchPage, anchor, query])

  useEffect(() => {
    setHitIndex(0)
  }, [query])

  useEffect(() => {
    if (!query) return
    const el = document.querySelector('[data-hit="true"]')
    if (el) (el as HTMLElement).scrollIntoView({ block: 'center' })
  }, [query, hitIndex])

  function openContext(message: Message) {
    setAnchor(message.sortSeq)
    setQuery('')
    setSearchInput('')
  }

  async function loadOlder() {
    if (!sessionUsername || loading || nextBefore === null) return
    const el = listRef.current
    const previousHeight = el?.scrollHeight ?? 0
    setLoading(true)
    try {
      const page = await fetchPage(nextBefore)
      setMessages((prev) => [...prev, ...page.messages])
      setNextBefore(page.nextBefore)
      requestAnimationFrame(() => {
        if (el) el.scrollTop += el.scrollHeight - previousHeight
      })
    } catch {
      // 静默：滚动重试即可
    } finally {
      setLoading(false)
    }
  }

  if (!session) {
    return (
      <div className="flex h-full flex-1 items-center justify-center bg-[#f5f5f5]">
        <div className="flex flex-col items-center gap-4 text-wx-hint">
          <MessagesSquare className="h-20 w-20" strokeWidth={1.2} />
          <span className="text-sm">选择一个会话开始查看</span>
        </div>
      </div>
    )
  }

  return (
    <div className="flex h-full min-w-0 flex-1 flex-col bg-[#f5f5f5]">
      <header className="flex h-12 shrink-0 items-center gap-1 border-b border-wx-border bg-[#f5f5f5] px-3">
        <button onClick={onBack} className="flex items-center md:hidden" aria-label="返回">
          <ChevronLeft className="h-6 w-6" />
        </button>
        <div className="min-w-0 flex-1 truncate text-center text-[15px] font-medium">
          {session.displayName}
        </div>
        <span className="w-6 md:hidden" />
      </header>

      <div className="flex shrink-0 items-center gap-2 bg-[#f5f5f5] px-3 py-2">
        <div className="relative flex-1">
          <Search className="pointer-events-none absolute left-2.5 top-2.5 h-4 w-4 text-wx-hint" />
          <Input
            value={searchInput}
            onChange={(e) => setSearchInput(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === 'Enter') setQuery(searchInput.trim())
              if (e.key === 'Escape') {
                setSearchInput('')
                setQuery('')
              }
            }}
            placeholder="搜索聊天记录，回车确认"
            className="h-8 bg-white pl-8"
          />
        </div>
        {anchor !== null ? (
          <button
            onClick={() => setAnchor(null)}
            className="shrink-0 rounded-md border border-wx-border bg-white px-2 py-1 text-[12px] text-wx-link"
          >
            回到最新
          </button>
        ) : null}
        <select
          value={revokeMode}
          onChange={(e) => setRevokeMode(e.target.value as RevokeMode)}
          className="h-8 rounded-md border border-wx-border bg-white px-2 text-[13px] outline-none"
        >
          {REVOKE_LABELS.map(([value, label]) => (
            <option key={value} value={value}>
              {label}
            </option>
          ))}
        </select>
      </div>

      {query ? (
        <div className="flex shrink-0 flex-wrap items-center gap-1.5 border-b border-wx-border bg-[#f5f5f5] px-3 py-2">
          <span className="text-[12px] text-wx-hint">{messages.length} 条结果</span>
          {messages.length > 0 ? (
            <span className="flex items-center gap-0.5 text-[12px] text-wx-hint">
              <button
                className="px-1 hover:text-wx-text"
                onClick={() => setHitIndex((i) => Math.max(0, i - 1))}
                title="上一处"
              >
                ↑
              </button>
              <span>
                {hitIndex + 1}/{messages.length}
              </span>
              <button
                className="px-1 hover:text-wx-text"
                onClick={() => setHitIndex((i) => Math.min(messages.length - 1, i + 1))}
                title="下一处"
              >
                ↓
              </button>
            </span>
          ) : null}
          <select
            value={kind}
            onChange={(e) => setKind(e.target.value)}
            className="h-7 rounded-md border border-wx-border bg-white px-2 text-[12px] outline-none"
          >
            {SEARCH_KINDS.map(([value, label]) => (
              <option key={value} value={value}>
                {label}
              </option>
            ))}
          </select>
          <Input
            value={sender}
            onChange={(e) => setSender(e.target.value)}
            placeholder="发送者 wxid"
            className="h-7 w-32 bg-white text-[12px]"
          />
          <input
            type="date"
            value={fromDate}
            onChange={(e) => setFromDate(e.target.value)}
            className="h-7 rounded-md border border-wx-border bg-white px-1.5 text-[12px] text-wx-text outline-none"
          />
          <span className="text-[11px] text-wx-hint">至</span>
          <input
            type="date"
            value={toDate}
            onChange={(e) => setToDate(e.target.value)}
            className="h-7 rounded-md border border-wx-border bg-white px-1.5 text-[12px] text-wx-text outline-none"
          />
          <button
            onClick={() => {
              setKind('all')
              setSender('')
              setFromDate('')
              setToDate('')
            }}
            className="text-[12px] text-wx-link"
          >
            清除筛选
          </button>
        </div>
      ) : null}

      <div
        ref={listRef}
        onScroll={(e) => {
          if (e.currentTarget.scrollTop < 40) void loadOlder()
        }}
        className="flex-1 overflow-y-auto px-3 pb-5 pt-2"
      >
        {!loading && messages.length === 0 ? (
          <div className="py-16 text-center text-sm text-wx-hint">
            {query ? '无匹配消息' : '暂无消息'}
          </div>
        ) : null}
        {loading && messages.length === 0 ? (
          <div className="py-16 text-center text-sm text-wx-hint">加载中…</div>
        ) : null}
        {messages
          .slice()
          .reverse()
          .map((message, index, list) => {
            const prev = index > 0 ? list[index - 1] : null
            const dayKey = (ts: number) => new Date(ts * 1000).toDateString()
            const showTime =
              !prev ||
              message.createTime - prev.createTime >= 5 * 60 ||
              dayKey(message.createTime) !== dayKey(prev.createTime)
            return (
              <MessageRow
                key={`${message.localId}-${message.serverId ?? ''}`}
                message={message}
                session={session}
                wxid={wxid}
                onImage={setLightbox}
                showTime={showTime}
                onOpen={query ? () => openContext(message) : undefined}
                query={query}
                highlight={!!query && index === hitIndex}
              />
            )
          })}
      </div>

      <Lightbox src={lightbox} onClose={() => setLightbox(null)} />
    </div>
  )
}

interface MessageRowProps {
  message: Message
  session: Session
  wxid: string
  onImage: (src: string) => void
  showTime?: boolean
  onOpen?: () => void
  query?: string
  highlight?: boolean
}

function MessageRow({ message, session, wxid, onImage, showTime, onOpen, query, highlight }: MessageRowProps) {
  const mine = message.isSend
  const sender = message.sender ?? '?'
  const senderName = message.senderDisplayName || sender

  return (
    <div
      onClick={onOpen}
      className={cn(
        'mb-3.5 flex items-start gap-2',
        mine && 'flex-row-reverse',
        onOpen && 'cursor-pointer rounded hover:bg-black/[0.03]',
        highlight && 'bg-[#fff8d6]',
      )}
      data-hit={highlight ? 'true' : undefined}
    >
      <Avatar
        name={senderName}
        seed={sender}
        src={api.avatarUrl(wxid, mine ? wxid : sender)}
        className="h-[38px] w-[38px] text-[15px]"
      />
      <div className={cn('min-w-0 max-w-[66%]', mine && 'items-end text-right')}>
        {!mine && senderName !== session.username ? (
          <div className="mb-1 px-1 text-left text-xs text-wx-muted">{senderName}</div>
        ) : null}
        <MessageBody message={message} session={session} wxid={wxid} mine={mine} onImage={onImage} query={query} />
        <div className={cn('mt-1 flex items-center gap-2 px-1 text-[11px] text-wx-hint', mine && 'justify-end')}>
          {showTime ? <span>{fmtDay(message.createTime)}</span> : null}
          <button
            title="复制消息"
            className="opacity-60 hover:opacity-100"
            onClick={() => void navigator.clipboard?.writeText(message.content ?? '')}
          >
            <Copy className="h-3 w-3" />
          </button>
        </div>
      </div>
    </div>
  )
}

interface MessageBodyProps {
  message: Message
  session: Session
  wxid: string
  mine: boolean
  onImage: (src: string) => void
  /** 搜索词；非空时把正文里的命中片段标出来。 */
  query?: string
}

function MessageBody({ message, session, wxid, mine, onImage, query }: MessageBodyProps) {
  const bubble = cn(
    'relative inline-block max-w-full whitespace-pre-wrap break-words rounded px-3 py-2 text-left text-[15px] leading-[1.45]',
    mine
      ? "bg-wx-bubble after:absolute after:right-[-6px] after:top-3 after:border-y-[5px] after:border-l-[6px] after:border-y-transparent after:border-l-wx-bubble after:content-['']"
      : "bg-white before:absolute before:left-[-6px] before:top-3 before:border-y-[5px] before:border-r-[6px] before:border-y-transparent before:border-r-white before:content-['']",
  )

  if (message.isRevoke) {
    return (
      <div className="rounded-md bg-white px-3 py-2 text-left text-[15px]">
        {message.revokeOriginal ? (
          <div className="whitespace-pre-wrap break-words text-[#a9a9a9]">{message.revokeOriginal}</div>
        ) : null}
        <div className="mt-0.5 text-xs text-wx-hint">已撤回</div>
      </div>
    )
  }

  const kind = message.kind ?? inferKind(message)

  if (kind === 'text') {
    return (
      <div className={bubble}>
        {splitHighlight(message.content ?? '', query).map((segment, index) =>
          segment.hit ? (
            <mark key={index} className="rounded-[2px] bg-[#ffe08a] px-[1px] text-inherit">
              {segment.text}
            </mark>
          ) : (
            <span key={index}>{segment.text}</span>
          ),
        )}
      </div>
    )
  }

  if (kind === 'image' && message.imageMd5) {
    const src = api.mediaUrl(
      `/api/web/${wxid}/image?session=${encodeURIComponent(session.username)}&md5=${message.imageMd5}&t=${message.createTime}`,
    )
    return (
      <button
        onClick={() => onImage(src)}
        className={cn('block overflow-hidden rounded-md p-1', mine ? 'bg-wx-bubble' : 'bg-white')}
      >
        <img src={src} alt="" className="max-h-[300px] max-w-full rounded" loading="lazy" />
      </button>
    )
  }

  if (kind === 'video' && message.videoMd5) {
    const src = api.mediaUrl(
      `/api/web/${wxid}/video?md5=${message.videoMd5}&t=${message.createTime}`,
    )
    return (
      <div className={cn('overflow-hidden rounded-md p-1', mine ? 'bg-wx-bubble' : 'bg-white')}>
        <video src={src} controls preload="metadata" className="max-h-[300px] max-w-full rounded" />
      </div>
    )
  }

  if (kind === 'voice') {
    return (
      <div className={bubble}>
        <Mic className="mr-1 inline h-4 w-4" />
        语音{message.voiceSeconds ? ` ${message.voiceSeconds}″` : ''}
      </div>
    )
  }

  if (kind === 'emoji') {
    return <div className={bubble}>[表情]</div>
  }

  if (kind === 'location') {
    return (
      <div className={bubble}>
        <MapPin className="mr-1 inline h-4 w-4 text-wx-link" />
        <span className="text-wx-link">{message.locationName || '位置'}</span>
        {typeof message.locationLat === 'number' && typeof message.locationLng === 'number' ? (
          <div className="mt-0.5 text-[11px] text-wx-hint">
            {message.locationLat.toFixed(5)}, {message.locationLng.toFixed(5)}
          </div>
        ) : null}
      </div>
    )
  }

  if (kind === 'card') {
    return (
      <div className={bubble}>
        <div className="font-medium text-wx-link">{message.cardNickname || '名片'}</div>
        {message.cardUsername ? (
          <div className="mt-0.5 text-[12px] text-wx-hint">{message.cardUsername}</div>
        ) : null}
      </div>
    )
  }

  if (kind === 'quote') {
    return (
      <div className={bubble}>
        <div className="mb-1 border-l-2 border-wx-border pl-2 text-[13px] text-wx-muted">
          {message.quoteSender ? (
            <span className="text-wx-link">{message.quoteSender}：</span>
          ) : null}
          {message.quoteText ?? '[消息]'}
        </div>
        <div className="whitespace-pre-wrap break-words">
          {message.linkTitle ?? (message.content && !message.content.includes('<') ? message.content : '')}
        </div>
      </div>
    )
  }

  if (kind === 'link') {
    const title = message.linkTitle ?? ''
    return (
      <div className={bubble}>
        {title ? <div className="mb-1 font-medium text-wx-link">{title}</div> : null}
        {message.linkDesc ? <div className="text-[13px] text-wx-muted">{message.linkDesc}</div> : null}
        {!title && !message.linkDesc ? <span>[链接]</span> : null}
      </div>
    )
  }

  if (kind === 'file') {
    return (
      <div className={bubble}>
        <div className="font-medium text-wx-link">{message.linkTitle ?? '文件'}</div>
        <div className="mt-0.5 text-[11px] text-wx-hint">[文件]</div>
      </div>
    )
  }

  if (kind === 'system') {
    return (
      <div className="my-2 whitespace-pre-wrap break-words rounded bg-black/5 px-2 py-1 text-center text-[13px] text-wx-muted">
        {extractXmlValue(message.content, 'replacemsg') ?? message.content ?? ''}
      </div>
    )
  }

  return (
    <div className={bubble}>
      <ImageOff className="mr-1 inline h-4 w-4" />[暂不支持的消息类型]
    </div>
  )
}

function inferKind(message: Message): string {
  if (message.kind) return message.kind
  switch (message.localType) {
    case 1:
      return 'text'
    case 3:
      return 'image'
    case 34:
      return 'voice'
    case 42:
      return 'card'
    case 43:
      return 'video'
    case 47:
      return 'emoji'
    case 48:
      return 'location'
    case 49:
      return 'link'
    case 10000:
    case 10002:
      return 'system'
    default:
      return 'other'
  }
}
