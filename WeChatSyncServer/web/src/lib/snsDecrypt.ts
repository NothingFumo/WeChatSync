const BASE = import.meta.env.BASE_URL

interface WasmModule {
  WxIsaac64: new (key: string) => { generate(size: number): void; delete?: () => void }
  HEAPU8: Uint8Array
}

interface SnsWindow extends Window {
  Module?: WasmModule & { locateFile?: (path: string) => string }
  wasm_isaac_generate?: (ptr: number, size: number) => void
  __wcsKeystream?: Uint8Array | null
  VTS_WASM_URL?: string
}

let wasmPromise: Promise<WasmModule> | null = null

/** 懒加载微信 wasm（ISAAC-64），只在打开朋友圈媒体时下载。 */
function loadWasm(): Promise<WasmModule> {
  if (wasmPromise) return wasmPromise
  wasmPromise = new Promise<WasmModule>((resolve, reject) => {
    const w = window as SnsWindow
    if (w.Module?.WxIsaac64) {
      resolve(w.Module)
      return
    }
    w.wasm_isaac_generate = (ptr, size) => {
      w.__wcsKeystream = new Uint8Array(w.Module!.HEAPU8.buffer, ptr, size).slice()
    }
    // glue 用全局 VTS_WASM_URL 定位 wasm 二进制（编译为 worker 环境）
    w.VTS_WASM_URL = `${BASE}wasm/wasm_video_decode.wasm`
    w.Module = {
      ...(w.Module ?? {}),
      locateFile: (path: string) => `${BASE}wasm/${path}`,
    } as WasmModule
    const script = document.createElement('script')
    script.src = `${BASE}wasm/wasm_video_decode.js`
    script.onerror = () => reject(new Error('wasm load failed'))
    script.onload = () => {
      const poll = () => {
        if (w.Module?.WxIsaac64) resolve(w.Module)
        else setTimeout(poll, 50)
      }
      poll()
    }
    document.head.appendChild(script)
  })
  return wasmPromise
}

/** 微信 ISAAC-64 keystream：对齐后整段反转，取前 size 字节（与 WeFlow wasmService 一致）。 */
async function snsKeystream(key: string, size: number): Promise<Uint8Array> {
  const mod = await loadWasm()
  const align = Math.ceil(size / 8) * 8
  const w = window as SnsWindow
  w.__wcsKeystream = null
  const isaac = new mod.WxIsaac64(String(key))
  isaac.generate(align)
  isaac.delete?.()
  const holder: SnsWindow = w
  const raw = holder.__wcsKeystream
  if (!raw) throw new Error('keystream missing')
  const reversed = raw.slice().reverse()
  return reversed.subarray(0, size)
}

/** 常见图片魔数（JPEG/PNG/GIF/WebP/BMP），命中说明 CDN 返回的是明文。 */
export function hasImageMagic(bytes: Uint8Array): boolean {
  if (bytes.length < 12) return false
  if (bytes[0] === 0xff && bytes[1] === 0xd8 && bytes[2] === 0xff) return true
  if (bytes[0] === 0x89 && bytes[1] === 0x50 && bytes[2] === 0x4e && bytes[3] === 0x47) return true
  if (bytes[0] === 0x47 && bytes[1] === 0x49 && bytes[2] === 0x46) return true
  if (bytes[0] === 0x52 && bytes[1] === 0x49 && bytes[2] === 0x46 && bytes[3] === 0x46) return true
  if (bytes[0] === 0x42 && bytes[1] === 0x4d) return true
  return false
}

export function hasMp4Magic(bytes: Uint8Array): boolean {
  return bytes.length >= 8 && bytes[4] === 0x66 && bytes[5] === 0x74 && bytes[6] === 0x79 && bytes[7] === 0x70
}

/** 解密朋友圈媒体；视频只传 maxBytes=131072（微信只加密头部）。 */
export async function decryptSns(buffer: ArrayBuffer, key: string, maxBytes?: number): Promise<Uint8Array> {
  const len = Math.min(maxBytes ?? buffer.byteLength, buffer.byteLength)
  const keystream = await snsKeystream(key, len)
  const out = new Uint8Array(buffer.slice(0, len))
  for (let i = 0; i < len; i++) out[i] ^= keystream[i]
  return out
}
