import { useCallback, useEffect, useRef, useState } from 'react'
import { ChevronLeft, ImageOff, MapPin, MessagesSquare, Mic, Search } from 'lucide-react'
import { api } from '@/lib/api'
import { extractXmlValue, fmtDay } from '@/lib/format'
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
  const [lightbox, setLightbox] = useState<string | null>(null)
  const listRef = useRef<HTMLDivElement>(null)

  const sessionUsername = session?.username ?? null

  const fetchPage = useCallback(
    (before?: number | null): Promise<MessagePage> => {
      const params = new URLSearchParams({ session: sessionUsername ?? '', limit: '50' })
      if (query) {
        params.set('q', query)
        if (revokeMode === 'original') params.set('includeRevoked', 'true')
      } else {
        params.set('revoke', revokeMode)
      }
      if (before) params.set('before', String(before))
      const path = query ? 'search' : 'messages'
      return api.get<MessagePage>(`/api/web/${wxid}/${path}?${params}`)
    },
    [wxid, sessionUsername, query, revokeMode],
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
    fetchPage(null)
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
  }, [sessionUsername, fetchPage])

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
}

function MessageRow({ message, session, wxid, onImage, showTime }: MessageRowProps) {
  const mine = message.isSend
  const sender = message.sender ?? '?'
  const senderName = message.senderDisplayName || sender

  return (
    <div className={cn('mb-3.5 flex items-start gap-2', mine && 'flex-row-reverse')}>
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
        <MessageBody message={message} session={session} wxid={wxid} mine={mine} onImage={onImage} />
        {showTime ? (
          <div className="mt-1 px-1 text-[11px] text-wx-hint">{fmtDay(message.createTime)}</div>
        ) : null}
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
}

function MessageBody({ message, session, wxid, mine, onImage }: MessageBodyProps) {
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
    return <div className={bubble}>{message.content ?? ''}</div>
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
