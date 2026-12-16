import { Fragment, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { ChevronLeft, Copy, Download, ImageOff, MapPin, MessagesSquare, Mic, MoreHorizontal, Play, Search } from 'lucide-react'
import { toPng } from 'html-to-image'
import { api } from '@/lib/api'
import { extractXmlValue } from '@/lib/format'
import type { Message, MessagePage, RevokeMode, Session } from '@/lib/types'
import { cn } from '@/lib/utils'
import { Avatar } from '@/components/Avatar'
import { RichText } from '@/components/RichText'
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
  ['transfer', '转账'],
  ['redpacket', '红包'],
  ['miniprogram', '小程序'],
  ['channels', '视频号'],
  ['chatrecord', '聊天记录'],
  ['solitaire', '接龙'],
  ['channelslive', '直播'],
  ['pat', '拍一拍'],
  ['sticker', '表情图片'],
  ['voip', '通话'],
  ['system', '系统'],
]

const REVOKE_LABELS: Array<[RevokeMode, string]> = [
  ['marker', '原样'],
  ['original', '原文+标记'],
  ['hide', '隐藏撤回'],
]

const FIVE_MINUTES = 5 * 60

type ChatVariant = 'mobile' | 'pc'

function useIsDesktop(): boolean {
  const [isDesktop, setIsDesktop] = useState(
    () => typeof window !== 'undefined' && window.matchMedia('(min-width: 768px)').matches,
  )
  useEffect(() => {
    const media = window.matchMedia('(min-width: 768px)')
    const onChange = () => setIsDesktop(media.matches)
    onChange()
    media.addEventListener('change', onChange)
    return () => media.removeEventListener('change', onChange)
  }, [])
  return isDesktop
}

function formatSeparator(ts: number) {
  const d = new Date(ts * 1000)
  const now = new Date()
  const pad = (n: number) => String(n).padStart(2, '0')
  const hm = `${pad(d.getHours())}:${pad(d.getMinutes())}`
  if (d.toDateString() === now.toDateString()) return hm
  const yesterday = new Date()
  yesterday.setDate(now.getDate() - 1)
  if (d.toDateString() === yesterday.toDateString()) return `昨天 ${hm}`
  if (d.getFullYear() === now.getFullYear()) return `${d.getMonth() + 1}月${d.getDate()}日 ${hm}`
  return `${d.getFullYear()}年${d.getMonth() + 1}月${d.getDate()}日 ${hm}`
}

interface AnnotatedRow {
  message: Message
  showTime: boolean
  continued: boolean
}

/** 把服务端返回的消息按时间倒序转成正序，并标记时间分隔与连续消息。 */
function annotateRows(messages: Message[]): AnnotatedRow[] {
  const ascending = messages.slice().reverse()
  return ascending.map((message, index) => {
    const prev = index > 0 ? ascending[index - 1] : null
    const showTime =
      !prev ||
      message.createTime - prev.createTime >= FIVE_MINUTES ||
      new Date(message.createTime * 1000).toDateString() !== new Date(prev.createTime * 1000).toDateString()
    const continued =
      !!prev &&
      !showTime &&
      prev.isSend === message.isSend &&
      (prev.sender ?? '') === (message.sender ?? '') &&
      !message.isRevoke &&
      !prev.isRevoke
    return { message, showTime, continued }
  })
}

function TimeSeparator({ ts }: { ts: number }) {
  return <div className="my-2 text-center text-[12px] leading-4 text-wx-hint">{formatSeparator(ts)}</div>
}

export function ChatView({ wxid, session, onBack }: ChatViewProps) {
  const isDesktop = useIsDesktop()
  const variant: ChatVariant = isDesktop ? 'pc' : 'mobile'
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
  const [exporting, setExporting] = useState(false)
  const listRef = useRef<HTMLDivElement>(null)
  const exportRef = useRef<HTMLDivElement>(null)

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

  async function exportImage() {
    if (!session || exporting || !exportRef.current) return
    setExporting(true)
    try {
      const dataUrl = await toPng(exportRef.current, {
        pixelRatio: 2,
        backgroundColor: '#ededed',
        // 头像/媒体 404 或未加载时回退透明占位，避免整张长图导出失败
        imagePlaceholder: 'data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==',
      })
      const link = document.createElement('a')
      const safeName = (session.displayName || 'chat').replace(/[\\/:*?"<>|]/g, '_')
      link.download = `${safeName}-${Date.now()}.png`
      link.href = dataUrl
      link.click()
    } catch (error) {
      console.error('导出长图失败', error)
    } finally {
      setExporting(false)
    }
  }

  const rows = useMemo(() => annotateRows(messages), [messages])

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
    <div className="flex h-full min-w-0 flex-1 flex-col bg-wx-page md:bg-[#fafafa]">
      <header className="flex h-11 shrink-0 items-center gap-1 border-b border-wx-border bg-wx-page px-3 md:h-12 md:bg-[#fafafa]">
        <button onClick={onBack} className="flex items-center md:hidden" aria-label="返回">
          <ChevronLeft className="h-6 w-6" />
        </button>
        <div className="min-w-0 flex-1 truncate text-center text-[17px] font-medium md:text-[15px]">
          {session.displayName}
        </div>
        <button
          onClick={() => void exportImage()}
          className="flex h-8 items-center gap-1 rounded px-1.5 text-[13px] text-wx-link hover:bg-black/[0.04]"
          title="导出微信风格长图"
          aria-label="导出长图"
          disabled={exporting}
        >
          <Download className="h-4 w-4" />
          <span className="hidden md:inline">{exporting ? '导出中…' : '导出'}</span>
        </button>
        <button className="flex h-8 w-7 items-center justify-center md:hidden" aria-label="更多">
          <MoreHorizontal className="h-5 w-5" />
        </button>
      </header>

      <div className="flex shrink-0 items-center gap-2 bg-wx-page px-3 py-2 md:bg-[#fafafa]">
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
        <div className="flex shrink-0 flex-wrap items-center gap-1.5 border-b border-wx-border bg-wx-page px-3 py-2 md:bg-[#fafafa]">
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
        {rows.map((row, index) => {
          const { message } = row
          const kind = message.kind ?? inferKind(message)
          const centered = centeredMessageText(message, kind)
          const highlight = !!query && index === hitIndex
          return (
            <Fragment key={`${message.localId}-${message.serverId ?? ''}`}>
              {row.showTime ? <TimeSeparator ts={message.createTime} /> : null}
              {centered !== null ? (
                centered.trim() ? (
                  <div
                    className={cn(
                      'my-1 whitespace-pre-wrap break-words text-center text-[12px] leading-5 text-wx-hint',
                      highlight && 'bg-[#fff8d6]',
                    )}
                    data-hit={highlight ? 'true' : undefined}
                  >
                    <RichText text={centered} query={query} />
                  </div>
                ) : null
              ) : (
                <MessageRow
                  message={message}
                  session={session}
                  wxid={wxid}
                  continued={row.continued}
                  interactive
                  highlight={highlight}
                  onOpen={query ? () => openContext(message) : undefined}
                  query={query}
                  onImage={setLightbox}
                  variant={variant}
                />
              )}
            </Fragment>
          )
        })}
      </div>

      {/* 导出用离屏容器：390px 手机竖屏样式，仅会话顶栏 + 消息区 */}
      <div aria-hidden className="pointer-events-none fixed left-[-10000px] top-0">
        <div ref={exportRef} className="w-[390px] bg-wx-page">
        <div className="flex h-11 shrink-0 items-center bg-wx-page px-2">
          <ChevronLeft className="h-6 w-6" />
          <div className="flex-1 truncate text-center text-[17px] font-medium">{session.displayName}</div>
          <MoreHorizontal className="h-6 w-6" />
        </div>
        <div className="px-3 pb-6 pt-2">
          {rows.map((row) => {
            const { message } = row
            const kind = message.kind ?? inferKind(message)
            const centered = centeredMessageText(message, kind)
            return (
              <Fragment key={`${message.localId}-${message.serverId ?? ''}`}>
                {row.showTime ? <TimeSeparator ts={message.createTime} /> : null}
                {centered !== null ? (
                  centered.trim() ? (
                    <div className="my-1 whitespace-pre-wrap break-words text-center text-[12px] leading-5 text-wx-hint">
                      <RichText text={centered} />
                    </div>
                  ) : null
                ) : (
                  <MessageRow
                    message={message}
                    session={session}
                    wxid={wxid}
                    continued={row.continued}
                    eagerImages
                    query={query}
                    variant="mobile"
                  />
                )}
              </Fragment>
            )
          })}
        </div>
        </div>
      </div>

      <Lightbox src={lightbox} onClose={() => setLightbox(null)} />
    </div>
  )
}

interface MessageRowProps {
  message: Message
  session: Session
  wxid: string
  continued?: boolean
  interactive?: boolean
  eagerImages?: boolean
  onImage?: (src: string) => void
  onOpen?: () => void
  query?: string
  highlight?: boolean
  variant?: ChatVariant
}

function MessageRow({
  message,
  session,
  wxid,
  continued,
  interactive,
  eagerImages,
  onImage,
  onOpen,
  query,
  highlight,
  variant = 'mobile',
}: MessageRowProps) {
  const mine = message.isSend
  const sender = message.sender ?? '?'
  const senderName = message.senderDisplayName || sender
  const showSender = !mine && senderName !== session.username && !continued

  return (
    <div
      onClick={onOpen}
      className={cn(
        'group flex items-start gap-2',
        mine && 'flex-row-reverse',
        continued ? 'mt-1' : 'mt-3.5',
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
        eager={eagerImages}
      />
      <div className={cn('flex min-w-0 max-w-[68%] flex-col', mine ? 'items-end' : 'items-start')}>
        {showSender ? <div className="mb-1 px-1 text-left text-xs text-wx-muted">{senderName}</div> : null}
        <MessageBody
          message={message}
          session={session}
          wxid={wxid}
          mine={mine}
          onImage={onImage}
          query={query}
          variant={variant}
        />
        {interactive ? (
          <div
            className={cn(
              'mt-0.5 flex items-center gap-2 px-1 text-[11px] text-wx-hint opacity-0 transition-opacity group-hover:opacity-100',
              mine && 'justify-end',
            )}
          >
            <button
              title="复制消息"
              onClick={(e) => {
                e.stopPropagation()
                void navigator.clipboard?.writeText(message.content ?? '')
              }}
            >
              <Copy className="h-3 w-3" />
            </button>
          </div>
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
  onImage?: (src: string) => void
  /** 搜索词；非空时把正文里的命中片段标出来。 */
  query?: string
  variant?: ChatVariant
}

function MessageBody({ message, session, wxid, mine, onImage, query, variant = 'mobile' }: MessageBodyProps) {
  const isPc = variant === 'pc'
  const [miniCoverFailed, setMiniCoverFailed] = useState(false)
  useEffect(() => setMiniCoverFailed(false), [message.appThumbMd5, message.appThumbUrl])
  const miniCoverSrc = message.appThumbMd5
    ? api.mediaUrl(
        `/api/web/${wxid}/image?session=${encodeURIComponent(session.username)}&md5=${message.appThumbMd5}&t=${message.createTime}`,
      )
    : message.appThumbUrl || null
  const showMiniCover = !!miniCoverSrc && !miniCoverFailed
  const bubble = cn(
    'relative inline-block max-w-full whitespace-pre-wrap break-words px-3 py-2 text-left text-[15px] leading-[1.45]',
    isPc ? 'rounded-[6px]' : 'rounded-[4px]',
    mine
      ? `bg-wx-bubble after:absolute after:right-[-5px] ${isPc ? 'after:top-[12px] after:border-y-[4px]' : 'after:top-[15px] after:border-y-[5px]'} after:border-l-[5px] after:border-y-transparent after:border-l-wx-bubble after:content-['']`
      : `bg-white before:absolute before:left-[-5px] ${isPc ? 'before:top-[12px] before:border-y-[4px]' : 'before:top-[15px] before:border-y-[5px]'} before:border-r-[5px] before:border-y-transparent before:border-r-white before:content-['']`,
  )
  const orangeCard = cn(
    'relative max-w-full whitespace-pre-wrap break-words bg-[#FA9D3B] text-left text-white',
    isPc ? 'rounded-[6px]' : 'rounded-[4px]',
    mine
      ? `after:absolute after:right-[-5px] ${isPc ? 'after:top-[12px] after:border-y-[4px]' : 'after:top-[15px] after:border-y-[5px]'} after:border-l-[5px] after:border-y-transparent after:border-l-[#FA9D3B] after:content-['']`
      : `before:absolute before:left-[-5px] ${isPc ? 'before:top-[12px] before:border-y-[4px]' : 'before:top-[15px] before:border-y-[5px]'} before:border-r-[5px] before:border-y-transparent before:border-r-[#FA9D3B] before:content-['']`,
  )
  const whiteCard = cn(
    'relative max-w-full whitespace-pre-wrap break-words text-left',
    isPc ? 'rounded-[6px] bg-[#EEEEF0]' : 'rounded-[4px] bg-white',
    isPc
      ? mine
        ? "after:absolute after:right-[-5px] after:top-[12px] after:border-y-[4px] after:border-l-[5px] after:border-y-transparent after:border-l-[#EEEEF0] after:content-['']"
        : "before:absolute before:left-[-5px] before:top-[12px] before:border-y-[4px] before:border-r-[5px] before:border-y-transparent before:border-r-[#EEEEF0] before:content-['']"
      : mine
        ? "after:absolute after:right-[-5px] after:top-[15px] after:border-y-[5px] after:border-l-[5px] after:border-y-transparent after:border-l-white after:content-['']"
        : "before:absolute before:left-[-5px] before:top-[15px] before:border-y-[5px] before:border-r-[5px] before:border-y-transparent before:border-r-white before:content-['']",
  )

  if (message.isRevoke) {
    return (
      <div className="rounded-[6px] bg-white px-3 py-2 text-left text-[15px]">
        {message.revokeOriginal ? (
          <div className="whitespace-pre-wrap break-words text-[#a9a9a9]">
            <RichText text={message.revokeOriginal} query={query} />
          </div>
        ) : null}
        <div className="mt-0.5 text-xs text-wx-hint">已撤回</div>
      </div>
    )
  }

  const kind = message.kind ?? inferKind(message)

  if (kind === 'text') {
    return (
      <div className={bubble}>
        <RichText text={message.content ?? ''} query={query} />
      </div>
    )
  }

  if (kind === 'image' && message.imageMd5) {
    const src = api.mediaUrl(
      `/api/web/${wxid}/image?session=${encodeURIComponent(session.username)}&md5=${message.imageMd5}&t=${message.createTime}`,
    )
    return (
      <button onClick={() => onImage?.(src)} className="block overflow-hidden rounded-[6px]">
        <img src={src} alt="" className="max-h-[300px] max-w-full object-cover" loading="lazy" />
      </button>
    )
  }

  if (kind === 'video' && message.videoMd5) {
    const src = api.mediaUrl(`/api/web/${wxid}/video?md5=${message.videoMd5}&t=${message.createTime}`)
    return (
      <div className="overflow-hidden rounded-[6px]">
        <video src={src} controls preload="metadata" className="max-h-[300px] max-w-full" />
      </div>
    )
  }

  if (kind === 'voice') {
    const seconds = message.voiceSeconds ?? 0
    const width = Math.min(240, 68 + seconds * 6)
    return (
      <div className={bubble} style={{ width }}>
        <Mic className="mr-1 inline h-4 w-4" />
        语音{seconds ? ` ${seconds}″` : ''}
      </div>
    )
  }

  if (kind === 'emoji') {
    const content = message.content ?? ''
    return (
      <div className={bubble}>
        {content && !content.includes('<') ? <RichText text={content} query={query} /> : '[表情]'}
      </div>
    )
  }

  if (kind === 'transfer' && isPc) {
    return (
      <div className={cn(orangeCard, 'w-[245px]')}>
        <div className="p-3">
          <div className="flex items-start gap-2.5">
            <img
              src={`${import.meta.env.BASE_URL}wx-card/transfer-icon.png`}
              alt=""
              draggable={false}
              className="ml-0.5 h-10 w-10 shrink-0 object-contain"
            />
            <div className="min-w-0 flex-1 pt-0.5">
              <div className="truncate text-[17px] font-medium leading-6">{message.payAmount || '¥0.00'}</div>
              {message.payStatus ? (
                <div className="truncate text-[13px] leading-5 text-white/95">{message.payStatus}</div>
              ) : null}
            </div>
          </div>
          <div className="mt-2 text-[12px] leading-4 text-white/95">微信转账</div>
        </div>
      </div>
    )
  }

  if (kind === 'transfer') {
    return (
      <div className={cn(orangeCard, 'w-[236px]')}>
        <div className={cn('flex items-center pt-3 pb-3', mine ? 'pl-[12px] pr-[17px]' : 'pl-[17px] pr-[12px]')}>
          <img
            src={`${import.meta.env.BASE_URL}wx-card/transfer-icon.png`}
            alt=""
            draggable={false}
            className="ml-0.5 h-[34px] w-[34px] shrink-0 object-contain"
          />
          <div className="ml-[6px] min-w-0 flex-1">
            <div className="truncate text-[16px] leading-[1.35]">{message.payAmount || '¥0.00'}</div>
            {message.payStatus ? (
              <div className="mt-px truncate text-[13px] leading-[1.4] text-white">{message.payStatus}</div>
            ) : null}
          </div>
        </div>
        <div className={cn('relative h-5', mine ? 'mr-[4.5px]' : 'ml-[4.5px]')}>
          <div className="absolute left-3 right-3 top-0 h-[0.5px] bg-white/20" />
          <div className="flex h-full items-center px-3 text-[10px] leading-none text-white">微信转账</div>
        </div>
      </div>
    )
  }

  if (kind === 'redpacket' && isPc) {
    return (
      <div className={cn(orangeCard, 'w-[245px] px-3 py-2.5')}>
        <div className="flex items-start gap-2.5">
          <img
            src={`${import.meta.env.BASE_URL}wx-card/redpacket-icon.webp`}
            alt=""
            draggable={false}
            className="h-11 w-9 shrink-0 object-contain"
          />
          <div className="min-w-0 flex-1 pt-1">
            <div className="truncate text-[16px] font-medium leading-[1.45]">
              <RichText text={message.redPacketGreeting || '恭喜发财，大吉大利'} query={query} />
            </div>
            {message.payStatus ? (
              <div className="truncate text-[12px] leading-5 text-white/95">{message.payStatus}</div>
            ) : null}
          </div>
        </div>
        <div className="mt-2 text-[12px] leading-4 text-white/95">
          <RichText text={message.redPacketLabel || '微信红包'} query={query} />
        </div>
      </div>
    )
  }

  if (kind === 'redpacket') {
    return (
      <div className={cn(orangeCard, 'w-[236px]')}>
        <div className={cn('flex items-center pt-3 pb-3', mine ? 'pl-[16px] pr-[16px]' : 'pl-[20px] pr-[12px]')}>
          <img
            src={`${import.meta.env.BASE_URL}wx-card/redpacket-icon.webp`}
            alt=""
            draggable={false}
            className="h-10 w-10 shrink-0 object-contain"
          />
          <div className="ml-3 min-w-0 flex-1">
            <div className="truncate text-[17px] font-bold leading-[1.35]">
              <RichText text={message.redPacketGreeting || '恭喜发财，大吉大利'} query={query} />
            </div>
            {message.payStatus ? (
              <div className="truncate text-[12px] leading-[1.4] text-white">{message.payStatus}</div>
            ) : null}
          </div>
        </div>
        <div className={cn('h-[0.5px] bg-white/20', mine ? 'ml-3 mr-4' : 'ml-4 mr-3')} />
        <div className={cn('flex h-[23px] items-center text-[10px] leading-none text-white/70', mine ? 'pl-3 pr-5' : 'pl-4 pr-3')}>
          <RichText text={message.redPacketLabel || '微信红包'} query={query} />
        </div>
      </div>
    )
  }

  if (kind === 'miniprogram' && isPc) {
    return (
      <div className={cn(whiteCard, 'w-[245px]')}>
        <div className="px-3 pt-2.5">
          <div className="flex items-center gap-1.5">
            <span className="flex h-5 w-5 shrink-0 items-center justify-center overflow-hidden rounded-[3px] bg-[#E8E8EA]">
              {message.appIconUrl ? (
                <img
                  src={message.appIconUrl}
                  alt=""
                  referrerPolicy="no-referrer"
                  className="h-full w-full object-cover"
                  onError={(e) => {
                    e.currentTarget.style.display = 'none'
                  }}
                />
              ) : (
                <WeappGlyph className="h-4 w-4 text-[#9a9a9a]" />
              )}
            </span>
            <span className="truncate text-[13px] leading-4 text-[#9F9FA6]">{message.appName || '小程序'}</span>
          </div>
          <div className="mt-1.5 line-clamp-2 text-[16px] leading-[1.4] text-[#191919]">
            <RichText text={message.linkTitle || '小程序'} query={query} />
          </div>
        </div>
        <div className="relative mx-[6px] mt-2 h-[192px] overflow-hidden rounded-[4px] bg-[#EEEEF0]">
          {showMiniCover ? (
            <img
              src={miniCoverSrc!}
              alt=""
              referrerPolicy="no-referrer"
              className="h-full w-full object-cover"
              onError={() => setMiniCoverFailed(true)}
            />
          ) : (
            <div className="absolute inset-0 flex items-center justify-center text-[#F3F3F3]">
              <WeappGlyph className="h-16 w-16" />
            </div>
          )}
        </div>
        <div className="flex h-[29px] items-center px-3">
          <WeappGlyph className="h-3 w-3 text-[#9F9FA6]" />
          <span className="ml-1.5 text-[12px] leading-4 text-[#9F9FA6]">小程序</span>
        </div>
      </div>
    )
  }

  if (kind === 'miniprogram') {
    return (
      <div className={cn(whiteCard, 'w-[260px]')}>
        <div className="px-[10px] pt-3">
          <div className="flex items-center gap-2">
            <span className="flex h-5 w-5 shrink-0 items-center justify-center overflow-hidden rounded-[3px] bg-[#E8E8EA]">
              {message.appIconUrl ? (
                <img
                  src={message.appIconUrl}
                  alt=""
                  referrerPolicy="no-referrer"
                  className="h-full w-full object-cover"
                  onError={(e) => {
                    e.currentTarget.style.display = 'none'
                  }}
                />
              ) : (
                <WeappGlyph className="h-4 w-4 text-[#9a9a9a]" />
              )}
            </span>
            <span className="truncate text-[12px] leading-4 text-[rgba(0,0,0,0.55)]">{message.appName || '小程序'}</span>
          </div>
          <div className="mt-2 line-clamp-2 text-[17px] leading-[1.35] text-[rgba(0,0,0,0.9)]">
            <RichText text={message.linkTitle || '小程序'} query={query} />
          </div>
          <div className="relative mt-2 mb-2 h-[192px] w-[240px] overflow-hidden bg-[#EEEEF0]">
            {showMiniCover ? (
              <img
                src={miniCoverSrc!}
                alt=""
                referrerPolicy="no-referrer"
                className="h-full w-full object-cover"
                onError={() => setMiniCoverFailed(true)}
              />
            ) : (
              <div className="absolute inset-0 flex items-center justify-center text-[#b6b6ba]">
                <WeappGlyph className="h-9 w-9" />
              </div>
            )}
          </div>
          <div className="h-[0.5px] w-full bg-[rgba(0,0,0,0.1)]" />
          <div className="flex min-h-5 items-center">
            <WeappGlyph className="h-3 w-3 text-[rgba(0,0,0,0.55)]" />
            <span className="ml-2 text-[12px] leading-4 text-[rgba(0,0,0,0.55)]">小程序</span>
          </div>
        </div>
      </div>
    )
  }

  if (kind === 'channels') {
    return (
      <div
        className={cn(
          'relative max-w-full overflow-hidden',
          isPc ? 'w-[245px] rounded-[6px] bg-transparent' : 'w-[280px] rounded-[4px] bg-white',
        )}
      >
        <div
          className={cn(
            'relative h-[192px] w-full',
            !isPc && 'bg-gradient-to-b from-[#D9D9D9] to-[#858585]',
          )}
        >
          {message.finderCoverUrl ? (
            <img
              src={message.finderCoverUrl}
              alt=""
              referrerPolicy="no-referrer"
              className="h-full w-full object-cover"
              onError={(e) => {
                e.currentTarget.style.display = 'none'
              }}
            />
          ) : null}
          <div className={cn('absolute inset-0 flex items-center justify-center', !isPc && 'pb-3')}>
            <span className="flex h-10 w-10 items-center justify-center rounded-full border-2 border-white/80 bg-black/10">
              <Play className="ml-0.5 h-5 w-5 fill-white text-white" />
            </span>
          </div>
          <div
            className={cn(
              'absolute inset-x-0 bottom-0 bg-gradient-to-t to-transparent px-2 pt-3 pb-2',
              isPc ? 'min-h-[64px] from-[rgba(0,0,0,0.55)]' : 'min-h-[88px] from-[rgba(0,0,0,0.2)]',
            )}
          >
            {message.finderDesc ? (
              <div className="mt-2 truncate px-1 text-[14px] leading-[1.3] text-white/90">
                <RichText text={message.finderDesc} query={query} />
              </div>
            ) : null}
            <div className="mt-2 flex items-center pl-1">
              <ChannelsGlyph className={cn('h-4 w-4 shrink-0', isPc ? 'text-white' : 'text-[#FA9D3B]')} />
              <span className="ml-1 truncate text-[12px] leading-4 text-white">
                {message.finderNickname || '视频号'}
              </span>
            </div>
          </div>
        </div>
      </div>
    )
  }

  if (kind === 'chatrecord') {
    const preview = (message.linkDesc ?? '').trim()
    if (isPc) {
      return (
        <div className={cn(whiteCard, 'w-[245px]')}>
          <div className={cn('pt-[10px] pb-2', mine ? 'pl-[10px] pr-[15px]' : 'pl-[15px] pr-[10px]')}>
            <div className="line-clamp-2 text-[16px] leading-[1.35] text-[#191919]">
              <RichText text={message.linkTitle || '聊天记录'} query={query} />
            </div>
            {preview ? (
              <div className="mt-1 line-clamp-4 whitespace-pre-line text-[14px] leading-[1.35] text-[#9F9FA6]">
                <RichText text={preview} query={query} />
              </div>
            ) : null}
            <div className="mt-2 text-[10px] leading-none text-[#9F9FA6]">聊天记录</div>
          </div>
        </div>
      )
    }
    return (
      <div className={cn(whiteCard, 'w-[270px] max-w-full')}>
        <div className={cn('pt-[10px] pb-2', mine ? 'pl-[10px] pr-[15px]' : 'pl-[15px] pr-[10px]')}>
          <div className="line-clamp-2 text-[17px] leading-[1.35] text-[rgba(0,0,0,0.9)]">
            <RichText text={message.linkTitle || '聊天记录'} query={query} />
          </div>
          {preview ? (
            <div className="mt-1 line-clamp-3 whitespace-pre-line text-[14px] leading-[1.45] text-[rgba(0,0,0,0.5)]">
              <RichText text={preview} query={query} />
            </div>
          ) : null}
          <div className="mt-2 flex items-center">
            <span className="mr-1 inline-block h-2 w-2 rounded-full bg-[#e4e4e4]" />
            <span className="text-[10px] leading-none text-[rgba(0,0,0,0.55)]">聊天记录</span>
          </div>
        </div>
      </div>
    )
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
        <div className="font-medium text-wx-link">
          <RichText text={message.cardNickname ?? '名片'} query={query} />
        </div>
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
          <RichText text={message.quoteText ?? '[消息]'} query={query} />
        </div>
        <div className="whitespace-pre-wrap break-words">
          <RichText
            text={message.linkTitle ?? (message.content && !message.content.includes('<') ? message.content : '')}
            query={query}
          />
        </div>
      </div>
    )
  }

  if (kind === 'link') {
    if (message.appType === 1) {
      return (
        <div className={bubble}>
          <RichText text={message.linkTitle || message.linkDesc || '[链接]'} query={query} />
        </div>
      )
    }
    return (
      <div className={cn(whiteCard, isPc ? 'w-[245px]' : 'w-[260px] max-w-full')}>
        <div className="p-3">
          <div className="flex items-start gap-2">
            <div className="min-w-0 flex-1">
              <div className="line-clamp-2 break-words text-[16px] leading-[1.35] text-[#191919]">
                <RichText text={message.linkTitle || message.linkUrl || '链接'} query={query} />
              </div>
              {message.linkDesc ? (
                <div className="mt-1 line-clamp-2 whitespace-pre-line text-[12px] leading-[1.4] text-[#9F9FA6]">
                  <RichText text={message.linkDesc} query={query} />
                </div>
              ) : null}
            </div>
            <div className="relative h-12 w-12 shrink-0 overflow-hidden rounded-[4px] bg-[#E1E1E4]">
              {showMiniCover ? (
                <img
                  src={miniCoverSrc!}
                  alt=""
                  referrerPolicy="no-referrer"
                  className="h-full w-full object-cover"
                  onError={() => setMiniCoverFailed(true)}
                />
              ) : (
                <div className="flex h-full w-full items-center justify-center text-white">
                  <LinkGlyph className="h-5 w-5" />
                </div>
              )}
              {message.appType === 4 ? (
                <span className="absolute inset-0 flex items-center justify-center">
                  <Play className="h-5 w-5 fill-white text-white drop-shadow" />
                </span>
              ) : null}
            </div>
          </div>
          {message.linkSource ? (
            <div className="mt-2 truncate text-[11px] leading-4 text-[#9F9FA6]">{message.linkSource}</div>
          ) : null}
        </div>
      </div>
    )
  }

  if (kind === 'solitaire') {
    return (
      <div className={bubble}>
        <RichText text={message.linkTitle ?? ''} query={query} />
      </div>
    )
  }

  if (kind === 'channelslive') {
    return (
      <div className={cn(whiteCard, isPc ? 'w-[245px]' : 'w-[260px] max-w-full')}>
        <div className="p-3">
          <div className="flex items-center gap-2">
            <span className="flex h-8 w-8 shrink-0 items-center justify-center rounded-full bg-[#FA9D3B] text-white">
              <Play className="ml-0.5 h-4 w-4 fill-white text-white" />
            </span>
            <div className="min-w-0 flex-1">
              <div className="line-clamp-2 break-words text-[15px] leading-[1.35] text-[#191919]">
                <RichText text={message.linkTitle || '视频号直播'} query={query} />
              </div>
              <div className="mt-1 flex items-center gap-1.5 text-[12px] leading-4 text-[#9F9FA6]">
                {message.finderAvatar ? (
                  <img
                    src={message.finderAvatar}
                    alt=""
                    referrerPolicy="no-referrer"
                    className="h-4 w-4 shrink-0 rounded-full object-cover"
                    onError={(e) => {
                      e.currentTarget.style.display = 'none'
                    }}
                  />
                ) : (
                  <ChannelsGlyph className="h-3.5 w-3.5 shrink-0" />
                )}
                <span className="truncate">{message.finderNickname || '视频号直播'}</span>
              </div>
            </div>
          </div>
        </div>
      </div>
    )
  }

  if (kind === 'sticker') {
    if (showMiniCover) {
      return (
        <img
          src={miniCoverSrc!}
          alt=""
          referrerPolicy="no-referrer"
          className="max-h-[150px] max-w-[150px] rounded-[6px] object-contain"
          onError={() => setMiniCoverFailed(true)}
        />
      )
    }
    return <div className={bubble}>[表情]</div>
  }

  if (kind === 'file') {
    const ext = (message.fileExt || message.linkTitle?.split('.').pop() || '').toLowerCase().replace(/^\./, '')
    const size = formatFileSize(message.fileSize)
    return (
      <div className={cn(whiteCard, isPc ? 'w-[245px]' : 'w-[260px] max-w-full')}>
        <div className={cn('p-3', message.fileSource && 'pb-2')}>
          <div className="flex items-center gap-2">
            <div className="min-w-0 flex-1">
              <div className="line-clamp-2 break-words text-[16px] leading-[1.3] text-[#191919]">
                <RichText text={message.linkTitle ?? '文件'} query={query} />
              </div>
              {size ? <div className="mt-1 text-[12px] leading-4 text-[#9F9FA6]">{size}</div> : null}
            </div>
            <FileIcon ext={ext} />
          </div>
          {message.fileSource ? (
            <div className="mt-2 flex items-center gap-1.5 text-[11px] leading-4 text-[#9F9FA6]">
              <WechatGlyph className="h-3.5 w-3.5 shrink-0 text-[#07C160]" />
              <span className="truncate">{message.fileSource}</span>
            </div>
          ) : null}
        </div>
      </div>
    )
  }

  if (kind === 'pat' || kind === 'voip' || kind === 'system') {
    return (
      <div className="my-1 whitespace-pre-wrap break-words text-center text-[12px] leading-5 text-wx-hint">
        <RichText
          text={message.systemText ?? extractXmlValue(message.content, 'replacemsg') ?? message.content ?? ''}
          query={query}
        />
      </div>
    )
  }

  return (
    <div className={bubble}>
      <ImageOff className="mr-1 inline h-4 w-4" />[暂不支持的消息类型]
    </div>
  )
}

function centeredMessageText(message: Message, kind: string): string | null {
  if (kind === 'pat') return message.systemText ?? message.linkTitle ?? ''
  if (kind === 'voip') return message.systemText ?? ''
  if (kind === 'system') {
    return message.systemText ?? extractXmlValue(message.content, 'replacemsg') ?? message.content ?? ''
  }
  return null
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

function WeappGlyph({ className }: { className?: string }) {
  return (
    <svg viewBox="0 0 24 24" className={className} fill="none" stroke="currentColor" strokeWidth="1.8" aria-hidden>
      <path d="M8 8.5a4 4 0 0 0 0 7h1.5M16 15.5a4 4 0 0 0 0-7h-1.5M8.5 12h7" strokeLinecap="round" />
    </svg>
  )
}

function ChannelsGlyph({ className }: { className?: string }) {
  return (
    <svg viewBox="0 0 24 24" className={className} fill="none" stroke="currentColor" strokeWidth="1.8" aria-hidden>
      <path d="M4.5 12c1.8-4.3 4.5-4.3 7 0s5.2 4.3 7 0" strokeLinecap="round" />
    </svg>
  )
}

function LinkGlyph({ className }: { className?: string }) {
  return (
    <svg viewBox="0 0 24 24" className={className} fill="none" stroke="currentColor" strokeWidth="2" aria-hidden>
      <path d="M10 14a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1.5 1.5" strokeLinecap="round" />
      <path d="M14 10a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1.5-1.5" strokeLinecap="round" />
    </svg>
  )
}

function formatFileSize(bytes?: number | null): string | null {
  if (bytes == null || !Number.isFinite(bytes) || bytes <= 0) return null
  if (bytes < 1024) return `${bytes}B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)}K`
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)}M`
  return `${(bytes / (1024 * 1024 * 1024)).toFixed(1)}G`
}

function fileIconMeta(ext: string): { label: string; color: string; fontSize: number } {
  const e = ext.toLowerCase()
  if (e === 'pdf') return { label: 'PDF', color: '#E54949', fontSize: 8.5 }
  if (['doc', 'docx', 'wps', 'rtf'].includes(e)) return { label: 'W', color: '#137EE2', fontSize: 22 }
  if (['xls', 'xlsx', 'csv', 'et'].includes(e)) return { label: 'X', color: '#179C59', fontSize: 22 }
  if (['ppt', 'pptx', 'dps'].includes(e)) return { label: 'P', color: '#E8792E', fontSize: 22 }
  if (['zip', 'rar', '7z', 'tar', 'gz'].includes(e)) return { label: 'ZIP', color: '#A77B45', fontSize: 8.5 }
  const label = (e || 'FILE').toUpperCase().slice(0, 4)
  return {
    label,
    color: '#8A8A90',
    fontSize: label.length >= 4 ? 6.5 : label.length === 3 ? 8 : label.length === 2 ? 12 : 18,
  }
}

function FileIcon({ ext }: { ext: string }) {
  const meta = fileIconMeta(ext)
  return (
    <svg viewBox="0 0 30 40" className="h-10 w-[30px] shrink-0" aria-hidden>
      <path d="M4 0h15l11 11v25a4 4 0 0 1-4 4H4a4 4 0 0 1-4-4V4a4 4 0 0 1 4-4Z" fill={meta.color} />
      <path d="M19 0v7a4 4 0 0 0 4 4h7L19 0Z" fill="#ffffff" fillOpacity="0.28" />
      <text
        x="15"
        y={meta.fontSize >= 18 ? 27 : 24}
        textAnchor="middle"
        fontSize={meta.fontSize}
        fontWeight="700"
        fill="#ffffff"
        fontFamily="Arial, Helvetica, sans-serif"
      >
        {meta.label}
      </text>
    </svg>
  )
}

function WechatGlyph({ className }: { className?: string }) {
  return (
    <svg viewBox="0 0 24 24" className={className} aria-hidden>
      <path
        d="M9.5 4C5.9 4 3 6.4 3 9.4c0 1.7.9 3.2 2.3 4.2l-.6 2 2.3-1.2c.8.2 1.6.3 2.5.3 3.6 0 6.5-2.4 6.5-5.4S13.1 4 9.5 4Z"
        fill="currentColor"
      />
      <path
        d="M15.2 9.7c-2.8 0-5 1.8-5 4.1s2.2 4.1 5 4.1c.6 0 1.2-.1 1.7-.2l1.8 1-.5-1.6c1.1-.8 1.9-1.9 1.9-3.3 0-2.3-2.2-4.1-4.9-4.1Z"
        fill="currentColor"
      />
    </svg>
  )
}
