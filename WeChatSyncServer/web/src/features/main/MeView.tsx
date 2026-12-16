import { useEffect, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { useWechatClient } from '@/lib/clientContext'
import type { Profile } from '@/lib/generated/contract'
import { Avatar } from '@/components/Avatar'
import { Button } from '@/components/ui/button'

export function MeView({ wxid }: { wxid: string }) {
  const navigate = useNavigate()
  const client = useWechatClient()
  const [profile, setProfile] = useState<Profile | null>(null)

  useEffect(() => {
    client
      .profile(wxid)
      .then(setProfile)
      .catch(() => undefined)
  }, [client, wxid])

  const name = profile?.nickname || wxid
  return (
    <div className="h-full overflow-y-auto bg-wx-list">
      <div className="flex h-11 items-center justify-center border-b border-wx-border text-[17px] font-medium md:hidden">
        我
      </div>
      <div className="m-4 rounded-lg bg-white p-4">
        <div className="flex items-center gap-3.5">
          <Avatar
            name={name}
            seed={wxid}
            src={client.avatarUrl(wxid, wxid, profile?.avatarMd5)}
            className="h-14 w-14 rounded-[6px] text-[18px]"
          />
          <div className="min-w-0">
            <div className="truncate text-[17px] font-medium">{name}</div>
            <div className="mt-1 truncate text-[13px] text-wx-muted">
              {profile?.alias ? `微信号：${profile.alias}` : wxid}
            </div>
            {profile?.description ? (
              <div className="mt-1 truncate text-[12px] text-wx-hint">{profile.description}</div>
            ) : null}
            <div className="mt-1 text-[12px] text-wx-hint">已同步账号</div>
          </div>
        </div>
        <Button variant="outline" className="mt-4 w-full" onClick={() => navigate('/accounts')}>
          切换账号
        </Button>
      </div>
    </div>
  )
}
