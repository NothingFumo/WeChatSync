import { useEffect, useRef, useState } from 'react'
import { api } from '@/lib/api'
import { fmtTime } from '@/lib/format'
import type { Moment } from '@/lib/types'
import { Avatar } from '@/components/Avatar'
import { Lightbox } from '@/components/Lightbox'

export function MomentsView({ wxid }: { wxid: string }) {
  const [moments, setMoments] = useState<Moment[]>([])
  const [before, setBefore] = useState<number | null>(null)
  const [error, setError] = useState('')
  const [lightbox, setLightbox] = useState<string | null>(null)
  const loadingRef = useRef(false)
  const scrollRef = useRef<HTMLDivElement>(null)

  async function load(beforeTid?: number | null) {
    if (loadingRef.current) return
    loadingRef.current = true
    try {
      const suffix = beforeTid ? `&before=${beforeTid}` : ''
      const page = await api.get<Moment[]>(`/api/web/${wxid}/moments?limit=20${suffix}`)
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
    setMoments([])
    setBefore(null)
    setError('')
    void load(null)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [wxid])

  return (
    <div
      ref={scrollRef}
      onScroll={(e) => {
        const el = e.currentTarget
        if (el.scrollTop + el.clientHeight > el.scrollHeight - 120 && before) void load(before)
      }}
      className="h-full overflow-y-auto bg-wx-list pb-4"
    >
      <div className="sticky top-0 z-10 flex h-11 items-center justify-center border-b border-wx-border bg-wx-page text-[17px] font-medium md:hidden">
        朋友圈
      </div>
      {error ? <div className="p-10 text-center text-sm text-wx-hint">{error}</div> : null}
      {!error && moments.length === 0 ? (
        <div className="p-10 text-center text-sm text-wx-hint">暂无朋友圈数据</div>
      ) : null}
      {moments.map((moment) => (
        <article key={moment.tid} className="mx-2.5 mt-2.5 rounded-lg bg-white p-3.5">
          <div className="mb-2.5 flex items-center gap-2.5">
            <Avatar name={moment.userName} seed={moment.userName} className="h-9 w-9" />
            <div className="min-w-0">
              <div className="truncate text-[15px] font-medium text-wx-link">{moment.userName}</div>
              <div className="text-xs text-wx-hint">{fmtTime(moment.createTime)}</div>
            </div>
          </div>
          {moment.text ? (
            <div className="mb-2.5 whitespace-pre-wrap break-words text-[15px] leading-relaxed">
              {moment.text}
            </div>
          ) : null}
          {moment.urls.length ? (
            <div className="grid grid-cols-3 gap-1">
              {moment.urls.slice(0, 9).map((url) => (
                <img
                  key={url}
                  src={url}
                  alt=""
                  className="aspect-square w-full cursor-zoom-in rounded object-cover"
                  loading="lazy"
                  onError={(e) => {
                    e.currentTarget.style.display = 'none'
                  }}
                  onClick={() => setLightbox(url)}
                />
              ))}
            </div>
          ) : null}
        </article>
      ))}
      <Lightbox src={lightbox} onClose={() => setLightbox(null)} />
    </div>
  )
}
