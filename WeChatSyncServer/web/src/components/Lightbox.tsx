import { Dialog, DialogContent } from '@/components/ui/dialog'

interface LightboxProps {
  src: string | null
  onClose: () => void
}

export function Lightbox({ src, onClose }: LightboxProps) {
  return (
    <Dialog open={src !== null} onOpenChange={(open) => !open && onClose()}>
      <DialogContent className="max-h-[92vh] max-w-[96vw] bg-transparent p-0">
        {src ? <img src={src} alt="" className="max-h-[92vh] max-w-[96vw] rounded" /> : null}
      </DialogContent>
    </Dialog>
  )
}
