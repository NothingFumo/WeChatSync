export interface EpochRange {
  from?: number
  to?: number
}

/** 日期输入（本地时区 YYYY-MM-DD）→ epoch 秒区间；空或非法值返回 undefined。 */
export function dateRangeToEpoch(fromDate: string, toDate: string): EpochRange {
  const from = fromDate ? Math.floor(new Date(`${fromDate}T00:00:00`).getTime() / 1000) : undefined
  const to = toDate ? Math.floor(new Date(`${toDate}T23:59:59`).getTime() / 1000) : undefined
  return {
    from: from != null && Number.isFinite(from) ? from : undefined,
    to: to != null && Number.isFinite(to) ? to : undefined,
  }
}
