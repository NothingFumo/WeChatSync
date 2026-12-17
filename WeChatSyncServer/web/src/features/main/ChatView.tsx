import { useCallback, useEffect, useRef, useState } from 'react'
import { ChevronLeft, Download, MessagesSquare, MoreHorizontal, Search } from 'lucide-react'
import { toPng } from 'html-to-image'
import { useWechatClient } from '@/lib/clientContext'
import type { Message, MessagePage, Session } from '@/lib/generated/contract'
import { canPollLiveMessages, mergeLatestMessages } from '@/lib/liveRefresh'
import { useLiveLatestMessages } from '@/lib/liveRefreshReact'
import type { RevokeMode } from '@/lib/types'
import { Lightbox } from '@/components/Lightbox'
import { Input } from '@/components/ui/input'
import { MessageRows, type ChatVariant } from '@/features/main/messageRender'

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

export function ChatView({ wxid, session, onBack }: ChatViewProps) {
  const client = useWechatClient()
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
      const from = fromDate ? Math.floor(new Date(`${fromDate}T00:00:00`).getTime() / 1000) : undefined
      const to = toDate ? Math.floor(new Date(`${toDate}T23:59:59`).getTime() / 1000) : undefined
      return client.messagePage(wxid, {
        session: sessionUsername ?? '',
        before: before ?? undefined,
        limit: 50,
        revokeMode,
        q: query || undefined,
        kind,
        sender,
        from: from != null && Number.isFinite(from) ? from : undefined,
        to: to != null && Number.isFinite(to) ? to : undefined,
        includeRevoked: query ? revokeMode === 'original' : undefined,
      })
    },
    [client, wxid, sessionUsername, query, kind, sender, fromDate, toDate, revokeMode],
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

  const livePollingEnabled =
    !!sessionUsername &&
    canPollLiveMessages({ query, kind, sender, fromDate, toDate, anchor })
  const liveMessages = useLiveLatestMessages(
    wxid,
    sessionUsername,
    revokeMode,
    livePollingEnabled,
  )

  useEffect(() => {
    if (!livePollingEnabled || liveMessages.revision === 0) return
    const el = listRef.current
    const atBottom = !el || el.scrollHeight - el.scrollTop - el.clientHeight < 80
    setMessages((prev) => mergeLatestMessages(prev, liveMessages.messages))
    if (atBottom) {
      requestAnimationFrame(() => {
        const current = listRef.current
        if (current) current.scrollTop = current.scrollHeight
      })
    }
  }, [livePollingEnabled, liveMessages.revision, liveMessages.messages])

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
        <MessageRows
          messages={messages}
          wxid={wxid}
          session={session}
          variant={variant}
          query={query}
          highlightIndex={hitIndex}
          interactive
          onImage={setLightbox}
          onOpenMessage={query ? openContext : undefined}
        />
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
            <MessageRows
              messages={messages}
              wxid={wxid}
              session={session}
              variant="mobile"
              query={query}
              eagerImages
            />
          </div>
        </div>
      </div>

      <Lightbox src={lightbox} onClose={() => setLightbox(null)} />
    </div>
  )
}
