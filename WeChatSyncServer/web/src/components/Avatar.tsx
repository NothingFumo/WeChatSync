import { avatarColor, initial } from '@/lib/format'
import { cn } from '@/lib/utils'

interface AvatarProps {
  name?: string | null
  seed?: string
  unread?: number | null
  className?: string
}

export function Avatar({ name, seed, unread, className }: AvatarProps) {
  const label = name || seed || '?'
  return (
    <div className={cn('relative shrink-0', className)}>
      <div
        className="flex h-full w-full items-center justify-center rounded-[5px] text-[17px] font-medium text-white"
        style={{ background: avatarColor(seed || label) }}
      >
        {initial(label)}
      </div>
      {unread ? (
        <span className="absolute -right-1.5 -top-1 min-w-4 rounded-full bg-wx-danger px-1 text-center text-[10px] leading-4 text-white">
          {unread > 99 ? '99+' : unread}
        </span>
      ) : null}
    </div>
  )
}
