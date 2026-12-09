import type { Platform } from './platform-detect'

/**
 * Rows the download page can mark for a visitor.
 *
 * Linux keys name the package format, not just the platform, because several
 * rows exist per architecture and only one may be badged. A browser download is
 * not executable, and desktops hand an AppImage to a disk-image mounter, so a
 * double-click does nothing until the file is chmod'd. A system package opens
 * the software centre and installs from a double-click, which makes it the
 * right thing to point at — `.deb` by default, `.rpm` when the browser says the
 * distro is RPM-based.
 */
export type DownloadRow =
  | 'win'
  | 'mac-arm'
  | 'mac-intel'
  | 'linux-x64-deb'
  | 'linux-arm-deb'
  | 'linux-x64-rpm'
  | 'linux-arm-rpm'

/**
 * Every row key, as a runtime list so a test can assert the page and the
 * helpers agree. Keep in step with `DownloadRow`.
 */
export const DOWNLOAD_ROWS = [
  'win',
  'mac-arm',
  'mac-intel',
  'linux-x64-deb',
  'linux-arm-deb',
  'linux-x64-rpm',
  'linux-arm-rpm',
] as const satisfies readonly DownloadRow[]

/** Keys of the quick-pick targets in `download.md`. */
export type PickTargetKey =
  | 'windows'
  | 'windows-arm'
  | 'macos'
  | 'macos-arm'
  | 'macos-intel'
  | 'linux-x64'
  | 'linux-arm'

export interface RowMatch {
  row: DownloadRow
  /**
   * True only when the browser proved the choice. macOS without an
   * architecture client hint (Safari, Firefox) is a suggestion, not a
   * detection, so the page must not claim it detected the chip.
   */
  certain: boolean
}

/**
 * Row to highlight for a visitor, shared by the per-row badges and the quick
 * picks banner so the two can never disagree.
 *
 * `null` means "highlight nothing": phones (Inspector is desktop-only),
 * ChromeOS (no package format runs there), and browsers that exposed no
 * usable hint.
 *
 * Linux resolves to a system package for the visitor's architecture; the
 * AppImage is never badged because a browser download is not executable.
 * Which package depends on what the browser could prove:
 *
 *   - `.rpm` when the UA carries an RPM-family distro token (Firefox on
 *     Fedora, RHEL, openSUSE, …), because that package is the one that
 *     installs by double-click there.
 *   - `.deb` otherwise. Chromium freezes the Linux UA to `X11; Linux`, so its
 *     distro is unknowable; Debian/Ubuntu is the larger desktop population and
 *     matches the quick-pick default, making it the better guess.
 *
 * `certain` is true only when the browser proved the package, not merely the
 * OS. An unknown Linux distro still badges `.deb`, but as a suggestion: a
 * Fedora or Arch visitor in Chromium must not see "Detected" on a `.deb`.
 * The banner uses `bannerKindFor`, which can still say Detected for a proven
 * OS and architecture while this row stays Suggested.
 */
export function rowFor(platform: Platform | null): RowMatch | null {
  if (!platform) return null
  switch (platform.os) {
    case 'windows':
      return { row: 'win', certain: true }
    case 'macos':
      if (platform.arch === 'x64') return { row: 'mac-intel', certain: true }
      if (platform.arch === 'arm64') return { row: 'mac-arm', certain: true }
      return { row: 'mac-arm', certain: false }
    case 'linux': {
      const arm = platform.arch === 'arm64'
      const certain = platform.distro !== 'unknown'
      if (platform.distro === 'rpm') {
        return { row: arm ? 'linux-arm-rpm' : 'linux-x64-rpm', certain }
      }
      return { row: arm ? 'linux-arm-deb' : 'linux-x64-deb', certain }
    }
    default:
      return null
  }
}

export type BannerKind = 'Detected' | 'Suggested'

/**
 * Wording for the quick-picks banner. This is about the OS and architecture,
 * not which Linux package was chosen.
 *
 * A Chromium visitor on Linux has a proven OS and architecture even when the
 * distro is frozen out of the UA, so the banner says Detected while the `.deb`
 * row stays Suggested. macOS (and Linux) without an architecture hint stays
 * Suggested, because that detail itself was not proven.
 */
export function bannerKindFor(platform: Platform | null): BannerKind {
  if (!platform) return 'Suggested'
  switch (platform.os) {
    case 'windows':
      return 'Detected'
    case 'macos':
    case 'linux':
      return platform.arch === 'unknown' ? 'Suggested' : 'Detected'
    default:
      return 'Suggested'
  }
}

/** True when the badged row is the RPM package rather than the .deb. */
export function prefersRpm(platform: Platform | null): boolean {
  return platform?.os === 'linux' && platform.distro === 'rpm'
}

/**
 * Quick-pick target for a visitor. macOS without an arch client hint falls back
 * to the `macos` entry, which is the Apple silicon DMG labelled "Suggested"
 * (the Intel DMG stays one link away in the list).
 */
export function targetKeyFor(platform: Platform | null): PickTargetKey | null {
  if (!platform) return null
  switch (platform.os) {
    case 'windows':
      return platform.arch === 'arm64' ? 'windows-arm' : 'windows'
    case 'macos':
      if (platform.arch === 'x64') return 'macos-intel'
      if (platform.arch === 'arm64') return 'macos-arm'
      return 'macos'
    case 'linux':
      return platform.arch === 'arm64' ? 'linux-arm' : 'linux-x64'
    default:
      return null
  }
}

/**
 * The formats the Linux quick-pick row is *not* leading with, so the alt line
 * never repeats the primary link and never names an architecture the row is
 * already offering. The row leads with a system package for Inspector and CLI,
 * so the portable zip belongs in this list.
 */
export function linuxAltParts(rpm: boolean, arm: boolean): string[] {
  // `zip` is listed because the quick-pick CLI link leads with .deb or .rpm,
  // matching the badged CLI row, and the portable zip is the other format.
  return [...(rpm ? ['.deb'] : ['rpm']), 'AppImage', 'zip', ...(arm ? [] : ['ARM']), 'Alpine']
}

/** "a, b, c" -> "a, b, and c", matching the rest of the page's prose. */
export function joinList(parts: string[]): string {
  if (parts.length <= 1) return parts.join('')
  return `${parts.slice(0, -1).join(', ')}, and ${parts[parts.length - 1]}`
}
