import type { Platform } from './platform-detect'

/** Inspector/CLI rows the download page can mark for a visitor. */
export type DownloadRow = 'win' | 'mac-arm' | 'mac-intel' | 'linux-x64' | 'linux-arm'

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
    case 'linux':
      return { row: platform.arch === 'arm64' ? 'linux-arm' : 'linux-x64', certain: true }
    default:
      return null
  }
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
