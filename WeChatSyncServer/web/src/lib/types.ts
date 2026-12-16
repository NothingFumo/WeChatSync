/** Web UI 专用类型；wire DTO 由 `web/src/lib/generated/contract.ts` 生成。 */

export interface ClientInfo {
  machineId: string
  version?: string
  paused?: boolean
  pending?: number
  fatal?: string | null
  at?: string
  receivedAt?: number
}

export type RevokeMode = 'marker' | 'original' | 'hide'
