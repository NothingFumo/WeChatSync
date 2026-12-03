import { useNavigate } from 'react-router-dom'
import { UserRound } from 'lucide-react'
import { Button } from '@/components/ui/button'

export function MeView({ wxid }: { wxid: string }) {
  const navigate = useNavigate()
  return (
    <div className="h-full overflow-y-auto bg-wx-list">
      <div className="flex h-11 items-center justify-center border-b border-wx-border text-[17px] font-medium md:hidden">
        我
      </div>
      <div className="m-4 rounded-lg bg-white p-4">
        <div className="flex items-center gap-3.5">
          <div className="flex h-14 w-14 items-center justify-center rounded-[6px] bg-wx-green text-white">
            <UserRound className="h-7 w-7" />
          </div>
          <div className="min-w-0">
            <div className="truncate text-[17px] font-medium">{wxid}</div>
            <div className="mt-1 text-[13px] text-wx-muted">已同步账号</div>
          </div>
        </div>
        <Button variant="outline" className="mt-4 w-full" onClick={() => navigate('/accounts')}>
          切换账号
        </Button>
      </div>
    </div>
  )
}
