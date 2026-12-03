import { useEffect, useRef, useState } from 'react'
import { Copy, Heart, ImageOff, MapPin, Play, Search } from 'lucide-react'
import { api } from '@/lib/api'
import { fixMomentUrl, fmtMomentTime } from '@/lib/format'
import { cn } from '@/lib/utils'
import { decryptSns, hasImageMagic, hasMp4Magic } from '@/lib/snsDecrypt'
import type { Moment, MomentAuthor, MomentMedia } from '@/lib/types'
import { Avatar } from '@/components/Avatar'
import { Input } from '@/components/ui/input'
import { Lightbox } from '@/components/Lightbox'

export function MomentsView({ wxid }: { wxid: string }) {
  const [moments, setMoments] = useState<Moment[]>([])
  const [before, setBefore] = useState<number | null>(null)
  const [authors, setAuthors] = useState<MomentAuthor[]>([])
  const [q, setQ] = useState('')
  const [author, setAuthor] = useState('')
  const [kind, setKind] = useState('all')
  const [fromDate, setFromDate] = useState('')
  const [toDate, setToDate] = useState('')
  const [error, setError] = useState('')
  const [lightbox, setLightbox] = useState<string | null>(null)
  const loadingRef = useRef(false)

  async function load(beforeTid?: number | null) {
    if (loadingRef.current) return
    loadingRef.current = true
    try {
      const params = new URLSearchParams({ limit: '20' })
      if (beforeTid) params.set('before', String(beforeTid))
      if (q.trim()) params.set('q', q.trim())
      if (author) params.set('author', author)
      if (kind !== 'all') params.set('kind', kind)
      if (fromDate) {
        const ts = Math.floor(new Date(`${fromDate}T00:00:00`).getTime() / 1000)
        if (Number.isFinite(ts)) params.set('from', String(ts))
      }
      if (toDate) {
        const ts = Math.floor(new Date(`${toDate}T23:59:59`).getTime() / 1000)
        if (Number.isFinite(ts)) params.set('to', String(ts))
      }
      const page = await api.get<Moment[]>(`/api/web/${wxid}/moments?${params}`)
      if (page.length === 0) {
        setBefore(null)
        return
      }
      setMoments((prev) => (beforeTid ? [...prev, ...page] : page))
      setBefore(page[page.length - 1]?.tid ?? null)
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e))
    } finally {
      loadingRef.current = false
    }
  }

  useEffect(() => {
    api
      .get<MomentAuthor[]>(`/api/web/${wxid}/moments/authors`)
      .then(setAuthors)
      .catch(() => undefined)
  }, [wxid])

  useEffect(() => {
    setMoments([])
    setBefore(null)
    setError('')
    void load(null)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [wxid, q, author, kind, fromDate, toDate])

  return (
    <div
      onScroll={(e) => {
        const el = e.currentTarget
        if (el.scrollTop + el.clientHeight > el.scrollHeight - 120 && before) void load(before)
      }}
      className="h-full overflow-y-auto bg-wx-list pb-4"
    >
      <div className="sticky top-0 z-10 bg-wx-list">
        <div className="flex h-11 items-center justify-center border-b border-wx-border bg-wx-page text-[17px] font-medium md:hidden">
          朋友圈
        </div>
        <div className="flex flex-wrap items-center gap-1.5 border-b border-wx-border bg-white px-3 py-2">
          <div className="relative min-w-[160px] flex-1">
            <Search className="pointer-events-none absolute left-2.5 top-2 h-4 w-4 text-wx-hint" />
            <Input
              value={q}
              onChange={(e) => setQ(e.target.value)}
              placeholder="搜索朋友圈正文，回车"
              className="h-8 bg-wx-list pl-8"
            />
          </div>
          <select
            value={author}
            onChange={(e) => setAuthor(e.target.value)}
            className="h-8 max-w-[160px] rounded-md border border-wx-border bg-white px-2 text-[12px] outline-none"
          >
            <option value="">全部作者</option>
            {authors.map((item) => (
              <option key={item.username} value={item.username}>
                {item.displayName}（{item.postCount}）
              </option>
            ))}
          </select>
          <select
            value={kind}
            onChange={(e) => setKind(e.target.value)}
            className="h-8 rounded-md border border-wx-border bg-white px-2 text-[12px] outline-none"
          >
            <option value="all">全部类型</option>
            <option value="text">纯文本</option>
            <option value="image">图片</option>
            <option value="video">视频</option>
            <option value="location">位置</option>
          </select>
          <input
            type="date"
            value={fromDate}
            onChange={(e) => setFromDate(e.target.value)}
            className="h-8 rounded-md border border-wx-border bg-white px-1.5 text-[12px] text-wx-text outline-none"
          />
          <span className="text-[11px] text-wx-hint">至</span>
          <input
            type="date"
            value={toDate}
            onChange={(e) => setToDate(e.target.value)}
            className="h-8 rounded-md border border-wx-border bg-white px-1.5 text-[12px] text-wx-text outline-none"
          />
          {q || author || kind !== 'all' || fromDate || toDate ? (
            <button
              className="text-[12px] text-wx-link"
              onClick={() => {
                setQ('')
                setAuthor('')
                setKind('all')
                setFromDate('')
                setToDate('')
              }}
            >
              清除筛选
            </button>
          ) : null}
        </div>
      </div>
      {error ? <div className="p-10 text-center text-sm text-wx-hint">{error}</div> : null}
      {!error && moments.length === 0 ? (
        <div className="p-10 text-center text-sm text-wx-hint">暂无朋友圈数据</div>
      ) : null}
      {moments.map((moment) => {
        const likes = moment.likes ?? []
        const comments = moment.comments ?? []
        const media: MomentMedia[] =
          moment.media && moment.media.length > 0
            ? moment.media
            : (moment.urls ?? []).map((url) => ({
                url,
                kind: 'image' as const,
                key: null,
                thumb: null,
                token: null,
              }))
        return (
          <article key={moment.tid} className="mx-2.5 mt-2.5 rounded-lg bg-white p-3.5">
            <div className="mb-2.5 flex items-center gap-2.5">
              <button
                title="只看 TA"
                onClick={() => setAuthor(moment.userName)}
                className="shrink-0"
              >
                <Avatar
                  name={moment.nickname || moment.userName}
                  seed={moment.userName}
                  src={api.avatarUrl(wxid, moment.userName, moment.avatarMd5)}
                  className="h-9 w-9"
                />
              </button>
              <div className="min-w-0">
                <button
                  className="block max-w-full truncate text-left text-[15px] font-medium text-wx-link"
                  onClick={() => setAuthor(moment.userName)}
                >
                  {moment.nickname || moment.userName}
                </button>
                <div className="text-xs text-wx-hint">{fmtMomentTime(moment.createTime)}</div>
              </div>
            </div>
            {moment.text ? <MomentText text={moment.text} /> : null}
            {media.length ? (
              <div
                className={
                  media.length === 1
                    ? 'max-w-[70%]'
                    : media.length <= 4
                      ? 'grid grid-cols-2 gap-1'
                      : 'grid grid-cols-3 gap-1'
                }
              >
                {media.slice(0, 9).map((item, index) => (
                  <MomentMediaItem
                    key={item.url + index}
                    media={item}
                    wxid={wxid}
                    single={media.length === 1}
                    onOpen={setLightbox}
                  />
                ))}
              </div>
            ) : null}
            {moment.location ? (
              <div className="mt-2 flex items-center gap-1 text-[13px] text-wx-link">
                <MapPin className="h-3.5 w-3.5" />
                {moment.location.name}
              </div>
            ) : null}
            {likes.length > 0 || comments.length > 0 ? (
              <div className="mt-2 rounded bg-[#f7f7f7] px-2.5 py-2 text-[14px] leading-relaxed">
                {likes.length > 0 ? (
                  <div className="flex items-start gap-1 text-wx-link">
                    <Heart className="mt-0.5 h-3.5 w-3.5 shrink-0" />
                    <span className="break-words">{likes.map((like) => like.nickname).join('，')}</span>
                  </div>
                ) : null}
                {comments.map((comment, index) => (
                  <div key={comment.id || `${comment.nickname}-${comment.content}-${index}`} className="mt-1 break-words">
                    <span className="text-wx-link">{comment.nickname}</span>
                    {comment.refNickname ? (
                      <>
                        {' '}回复{' '}
                        <span className="text-wx-link">{comment.refNickname}</span>
                      </>
                    ) : null}
                    ：{comment.content || '[表情]'}
                  </div>
                ))}
              </div>
            ) : null}
          </article>
        )
      })}
      <Lightbox src={lightbox} onClose={() => setLightbox(null)} />
    </div>
  )
}

function MomentText({ text }: { text: string }) {
  const [expanded, setExpanded] = useState(false)
  const long = text.length > 140
  return (
    <div className="mb-2.5 text-[15px] leading-relaxed">
      <span className="whitespace-pre-wrap break-words">
        {long && !expanded ? `${text.slice(0, 140)}…` : text}
      </span>
      {long ? (
        <button className="ml-1 text-wx-link" onClick={() => setExpanded(!expanded)}>
          {expanded ? '收起' : '全文'}
        </button>
      ) : null}
      <button
        title="复制正文"
        className="ml-2 inline-flex align-middle text-wx-hint hover:text-wx-text"
        onClick={() => void navigator.clipboard?.writeText(text)}
      >
        <Copy className="h-3.5 w-3.5" />
      </button>
    </div>
  )
}

/** 图片 URL 需要拼 token（CDN 无 token 直接拒绝），视频 URL 通常已带 token。 */
function signedMediaUrl(url: string, token?: string | null): string {
  const fixed = fixMomentUrl(url)
  if (!token || /[?&]token=/.test(fixed)) return fixed
  return `${fixed}${fixed.includes('?') ? '&' : '?'}token=${encodeURIComponent(token)}&idx=1`
}

interface MomentMediaItemProps {
  media: MomentMedia
  wxid: string
  single?: boolean
  onOpen: (src: string) => void
}

function MomentMediaItem({ media, wxid, single, onOpen }: MomentMediaItemProps) {
  const [src, setSrc] = useState<string | null>(null)
  const [videoUrl, setVideoUrl] = useState<string | null>(null)
  const [failed, setFailed] = useState(false)
  const signed = signedMediaUrl(media.url, media.token)
  const proxyUrl = api.mediaUrl(`/api/web/${wxid}/sns-media?url=${encodeURIComponent(signed)}`)

  useEffect(() => {
    if (media.kind === 'video') return
    let cancelled = false
    let objectUrl: string | null = null
    ;(async () => {
      try {
        const resp = await fetch(proxyUrl)
        if (!resp.ok) throw new Error('proxy')
        const buffer = await resp.arrayBuffer()
        let bytes: Uint8Array = new Uint8Array(buffer)
        if (!hasImageMagic(bytes) && media.key) {
          try {
            bytes = await decryptSns(buffer, media.key)
          } catch {
            bytes = new Uint8Array(buffer)
          }
        }
        const copy = new Uint8Array(bytes.length)
        copy.set(bytes)
        objectUrl = URL.createObjectURL(new Blob([copy]))
        if (!cancelled) setSrc(objectUrl)
      } catch {
        if (!cancelled) setFailed(true)
      }
    })()
    return () => {
      cancelled = true
      if (objectUrl) URL.revokeObjectURL(objectUrl)
    }
  }, [proxyUrl, media.key, media.kind])

  async function playVideo() {
    try {
      const resp = await fetch(proxyUrl)
      if (!resp.ok) throw new Error('proxy')
      const buffer = await resp.arrayBuffer()
      const all = new Uint8Array(buffer)
      if (!hasMp4Magic(all) && media.key) {
        // 微信只加密视频前 128KB
        const head = await decryptSns(buffer, media.key, 131072)
        all.set(head, 0)
      }
      setVideoUrl(URL.createObjectURL(new Blob([all], { type: 'video/mp4' })))
    } catch {
      setFailed(true)
    }
  }

  if (failed) {
    return (
      <div className="flex aspect-square w-full items-center justify-center rounded bg-[#ececec] text-wx-hint">
        <ImageOff className="h-5 w-5" />
      </div>
    )
  }

  if (media.kind === 'video') {
    if (!videoUrl) {
      return (
        <button
          onClick={() => void playVideo()}
          className="col-span-full flex h-36 w-full items-center justify-center gap-2 rounded bg-[#ececec] text-wx-muted"
        >
          <Play className="h-6 w-6" />
          播放视频
        </button>
      )
    }
    return (
      <video
        src={videoUrl}
        controls
        autoPlay
        className="col-span-full max-h-[360px] w-full rounded"
      />
    )
  }

  if (!src) {
    return <div className="aspect-square w-full animate-pulse rounded bg-[#ececec]" />
  }

  return (
    <img
      src={src}
      alt=""
      loading="lazy"
      className={cn(
        'w-full cursor-zoom-in rounded object-cover',
        single ? 'max-h-[280px]' : 'aspect-square',
      )}
      onClick={() => onOpen(src)}
    />
  )
}
