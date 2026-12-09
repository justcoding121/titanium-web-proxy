import type { ChannelDownloads, DownloadAsset } from '../../download.data'
import type { LinuxDownloads } from './components/LinuxDownloadPicker.vue'

const INSPECTOR = '#stable-inspector'
const CLI = '#stable-cli'

function url(asset: DownloadAsset | undefined, fallback: string): string {
  return asset?.url || fallback
}

/**
 * Stable installer URLs shared by the download page and the home-page button.
 * A missing asset falls back to the matching section anchor so a click still
 * lands somewhere useful before the next release publishes that file.
 */
export interface StableDownloadLinks {
  version: string | null
  winInspector: string
  winCli: string
  macArmInspector: string
  macArmCli: string
  macIntelInspector: string
  macIntelCli: string
  linuxInspector: string
  linuxArmInspector: string
  linuxZipCli: string
  linuxArmZipCli: string
  linuxDebCli: string
  linuxArmDebCli: string
  linuxRpmInspector: string
  linuxArmRpmInspector: string
  linuxRpmCli: string
  linuxArmRpmCli: string
  linuxDownloads: LinuxDownloads
}

export function stableDownloadLinks(stable: ChannelDownloads): StableDownloadLinks {
  return {
    version: stable.tag,
    winInspector: url(stable.inspector.msi, INSPECTOR),
    winCli: url(stable.cli['win-x64'], CLI),
    macArmInspector: url(
      stable.inspector.dmg?.['osx-arm64'] ?? stable.inspector['osx-arm64'],
      INSPECTOR,
    ),
    macArmCli: url(stable.cli['osx-arm64'], CLI),
    macIntelInspector: url(
      stable.inspector.dmg?.['osx-x64'] ?? stable.inspector['osx-x64'],
      INSPECTOR,
    ),
    macIntelCli: url(stable.cli['osx-x64'], CLI),
    // .deb first: a browser download of it opens the software centre.
    // AppImage needs chmod +x, so it is only the fallback.
    linuxInspector: url(
      stable.inspector.deb?.['linux-x64'] ??
        stable.inspector.appimage?.['linux-x64'] ??
        stable.inspector['linux-x64'],
      INSPECTOR,
    ),
    linuxArmInspector: url(
      stable.inspector.deb?.['linux-arm64'] ??
        stable.inspector.appimage?.['linux-arm64'] ??
        stable.inspector['linux-arm64'],
      INSPECTOR,
    ),
    linuxZipCli: url(stable.cli['linux-x64'], CLI),
    linuxArmZipCli: url(stable.cli['linux-arm64'], CLI),
    linuxDebCli: url(stable.cli.deb?.['linux-x64'], CLI),
    linuxArmDebCli: url(stable.cli.deb?.['linux-arm64'], CLI),
    linuxRpmInspector: url(stable.inspector.rpm?.['linux-x64'], INSPECTOR),
    linuxArmRpmInspector: url(stable.inspector.rpm?.['linux-arm64'], INSPECTOR),
    linuxRpmCli: url(stable.cli.rpm?.['linux-x64'], CLI),
    linuxArmRpmCli: url(stable.cli.rpm?.['linux-arm64'], CLI),
    linuxDownloads: {
      deb: stable.inspector.deb,
      rpm: stable.inspector.rpm,
      appimage: stable.inspector.appimage,
      zip: {
        'linux-x64': stable.inspector['linux-x64'],
        'linux-arm64': stable.inspector['linux-arm64'],
      },
    },
  }
}
