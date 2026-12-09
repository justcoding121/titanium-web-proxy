export type Os = 'windows' | 'macos' | 'linux' | 'chromeos' | 'mobile' | 'unknown'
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
 *
 * Chromium freezes the Linux UA to `Linux x86_64` on every CPU, so Linux arch
 * comes from the client hint when one exists. The UA regex is only the fallback
 * (Firefox).
 */
export function detectPlatform(ua: string, uaData?: UaDataHints, maxTouchPoints = 0): Platform {
  // Mobile first: Android UAs also contain "Linux", and Inspector is desktop-only.
  if (MOBILE_UA.test(ua)) return { os: 'mobile', arch: 'unknown' }

  // iPadOS desktop mode reports a Macintosh UA and hides "iPad". Touch points
  // are the remaining signal. A Mac trackpad does not set this above 1.
  if (/Macintosh|Mac OS X/i.test(ua) && maxTouchPoints > 1) {
    return { os: 'mobile', arch: 'unknown' }
  }

  // Client hints are the only reliable arch source; they beat UA parsing.
  const hintPlatform = uaData?.platform?.toLowerCase()
  const hintArch = uaData?.architecture?.toLowerCase()

  // Chromium on ChromeOS reports `platform: "Chrome OS"` and a UA saying
  // "X11; CrOS". Both are checked before Windows/macOS/Linux so a ChromeOS
  // visitor is never routed to a glibc Linux artefact: none of the
  // .deb/.rpm/AppImage/musl builds install there. Safari and Firefox send no
  // client hints, so the UA test is what covers them.
  if (hintPlatform === 'chrome os' || hintPlatform === 'chromeos' || /CrOS/i.test(ua)) {
    return { os: 'chromeos', arch: 'unknown' }
  }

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
    const hinted = archFromHint(hintArch)
    if (hinted !== 'unknown') return { os: 'linux', arch: hinted }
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
