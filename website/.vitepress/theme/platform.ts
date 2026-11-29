import { ref, onMounted, type Ref } from 'vue'
import { detectPlatform, type Platform, type UaDataHints } from './platform-detect'

export type { Arch, Os, Platform, UaDataHints } from './platform-detect'
export { detectPlatform } from './platform-detect'

/**
 * Platform for the current visitor.
 *
 * Starts `null` and resolves in `onMounted`, so server-rendered HTML never
 * depends on the visitor and hydration cannot mismatch.
 */
export function usePlatform(): Ref<Platform | null> {
  const platform = ref<Platform | null>(null)

  onMounted(async () => {
    const nav = globalThis.navigator as
      | (Navigator & {
          maxTouchPoints?: number
          userAgentData?: {
            platform?: string
            getHighEntropyValues?: (hints: string[]) => Promise<UaDataHints>
          }
        })
      | undefined

    if (!nav) return

    const touch = nav.maxTouchPoints ?? 0
    const uaData = nav.userAgentData
    if (!uaData) {
      platform.value = detectPlatform(nav.userAgent, undefined, touch)
      return
    }

    // Paint the coarse answer immediately, then refine arch if hints arrive.
    platform.value = detectPlatform(nav.userAgent, { platform: uaData.platform }, touch)

    try {
      const hints = await uaData.getHighEntropyValues?.(['architecture', 'bitness'])
      if (hints) platform.value = detectPlatform(nav.userAgent, hints, touch)
    } catch {
      // Denied or unsupported: keep the coarse result.
    }
  })

  return platform
}
