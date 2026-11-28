import { ref, onMounted, type Ref } from 'vue'

export type Os = 'windows' | 'macos' | 'linux' | 'mobile' | 'unknown'
export type Arch = 'x64' | 'arm64' | 'unknown'

export interface Platform {
  os: Os
  arch: Arch
}

/** The slice of `navigator.userAgentData` we consume; absent on Safari/Firefox. */
export interface UaDataHints {
  platform?: string
  architecture?: string
  bitness?: string
}

const MOBILE_UA = /iPhone|iPad|iPod|Android|Mobile|Windows Phone/i

/**
 * Best-effort OS/arch detection from user-agent strings and Chromium client hints.
 *
 * Nothing here is authoritative: Safari and Firefox on Apple silicon report the
 * same UA as Intel Macs, and no browser exposes the Linux distro family or libc.
 * Callers must treat `unknown` as a real answer rather than guessing.
 */
export function detectPlatform(ua: string, uaData?: UaDataHints): Platform {
  // Mobile first: Android UAs also contain "Linux", and Inspector is desktop-only.
  if (MOBILE_UA.test(ua)) return { os: 'mobile', arch: 'unknown' }

  // Client hints are the only reliable arch source; they beat UA parsing.
  const hintPlatform = uaData?.platform?.toLowerCase()
  const hintArch = uaData?.architecture?.toLowerCase()

  if (hintPlatform === 'windows' || (!hintPlatform && /Windows/i.test(ua))) {
    return { os: 'windows', arch: archFromHint(hintArch) === 'arm64' ? 'arm64' : 'x64' }
  }

  if (hintPlatform === 'macos' || (!hintPlatform && /Macintosh|Mac OS X/i.test(ua))) {
    // The macOS UA string says "Intel" even on Apple silicon, so UA parsing is
    // useless here. Only a client hint settles it; without one we stay unknown
    // rather than guess.
    return { os: 'macos', arch: archFromHint(hintArch) }
  }

  if (hintPlatform === 'linux' || /Linux|X11/i.test(ua)) {
    return { os: 'linux', arch: /aarch64|arm64|armv8/i.test(ua) ? 'arm64' : 'x64' }
  }

  return { os: 'unknown', arch: 'unknown' }
}

/** Client-hint architecture to our two RIDs. Unknown/absent stays unknown. */
function archFromHint(arch: string | undefined): Arch {
  if (arch === 'arm') return 'arm64'
  if (arch === 'x86') return 'x64'
  return 'unknown'
}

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
          userAgentData?: {
            platform?: string
            getHighEntropyValues?: (hints: string[]) => Promise<UaDataHints>
          }
        })
      | undefined

    if (!nav) return

    const uaData = nav.userAgentData
    if (!uaData) {
      platform.value = detectPlatform(nav.userAgent)
      return
    }

    // Paint the coarse answer immediately, then refine arch if hints arrive.
    platform.value = detectPlatform(nav.userAgent, { platform: uaData.platform })

    try {
      const hints = await uaData.getHighEntropyValues?.(['architecture', 'bitness'])
      if (hints) platform.value = detectPlatform(nav.userAgent, hints)
    } catch {
      // Denied or unsupported: keep the coarse result.
    }
  })

  return platform
}
