import type { InputHTMLAttributes } from 'react'
import { cn } from '@/lib/utils'

export function Input({ className, ...props }: InputHTMLAttributes<HTMLInputElement>) {
  return (
    <input
      className={cn(
        'h-9 w-full rounded-md border border-wx-border bg-white px-3 text-sm text-wx-text outline-none placeholder:text-wx-hint focus:border-wx-green',
        className,
      )}
      {...props}
    />
  )
}
