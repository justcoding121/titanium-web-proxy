# Download

<script setup>
import { computed } from 'vue'
import { data as links } from './download.data.ts'
import inspectorScreenshot from '../wiki/images/inspector-screenshot.jpg'
import DownloadPicks from './.vitepress/theme/components/DownloadPicks.vue'
import { usePlatform } from './.vitepress/theme/platform'
import { joinList, linuxAltParts, rowFor } from './.vitepress/theme/download-target'

const channels = [
  { id: 'stable', label: 'Stable', hint: 'Recommended for production', data: links.stable },
  {
    id: 'beta',
    label: 'Beta',
    hint: 'Prerelease — newest features, expect breakage. Use Stable for production.',
    data: links.beta,
  },
]

const stable = links.stable

// Null until mount, so SSR emits the neutral page and hydration cannot mismatch.
// Declared before the pick groups, which read the detected architecture.
const platform = usePlatform()

function fileOr(asset, section) {
  return asset?.url || section
}

const picks = {
  winInspector: fileOr(stable.inspector.msi, '#stable-inspector'),
  winCli: fileOr(stable.cli['win-x64'], '#stable-cli'),
  macArmInspector: fileOr(
    stable.inspector.dmg?.['osx-arm64'] ?? stable.inspector['osx-arm64'],
    '#stable-inspector',
  ),
  macArmCli: fileOr(stable.cli['osx-arm64'], '#stable-cli'),
  macIntelInspector: fileOr(
    stable.inspector.dmg?.['osx-x64'] ?? stable.inspector['osx-x64'],
    '#stable-inspector',
  ),
  macIntelCli: fileOr(stable.cli['osx-x64'], '#stable-cli'),
  // .deb first: it is the only Linux format a browser download can install by
  // double-click (it opens the system package manager). AppImage needs chmod +x,
  // so it stays as the fallback rather than the primary pick.
  linuxInspector: fileOr(
    stable.inspector.deb?.['linux-x64'] ?? stable.inspector.appimage?.['linux-x64'] ?? stable.inspector['linux-x64'],
    '#stable-inspector',
  ),
  linuxCli: fileOr(stable.cli['linux-x64'], '#stable-cli'),
  linuxArmInspector: fileOr(
    stable.inspector.deb?.['linux-arm64'] ?? stable.inspector.appimage?.['linux-arm64'] ?? stable.inspector['linux-arm64'],
    '#stable-inspector',
  ),
  linuxArmCli: fileOr(stable.cli['linux-arm64'], '#stable-cli'),
  // RPM equivalents, used when the browser reports an RPM-family distro.
  linuxRpmInspector: fileOr(stable.inspector.rpm?.['linux-x64'], '#stable-inspector'),
  linuxRpmCli: fileOr(stable.cli.rpm?.['linux-x64'], '#stable-cli'),
  linuxArmRpmInspector: fileOr(stable.inspector.rpm?.['linux-arm64'], '#stable-inspector'),
  linuxArmRpmCli: fileOr(stable.cli.rpm?.['linux-arm64'], '#stable-cli'),
}

/**
 * Row to highlight, from the one shared helper. Channel-independent, so Stable
 * and Beta always mark the same artefacts. Declared above the pick groups
 * because the Linux quick pick names the detected architecture.
 */
const rowMatch = computed(() => rowFor(platform.value))

// Order and wording are frozen; detection only adds emphasis. The one thing that
// does follow detection is which architecture the Linux row names: an ARM
// visitor must not be handed the x64 package. It reads the same helper that
// drives the badge, so the quick pick, the banner, and the badged row cannot
// disagree about the architecture.
const pickGroups = computed(() => {
  const row = rowMatch.value?.row
  const linuxArm = row === 'linux-arm-deb' || row === 'linux-arm-rpm'
  const linuxRpm = row === 'linux-x64-rpm' || row === 'linux-arm-rpm'
  const linuxInspector = linuxRpm
    ? linuxArm
      ? picks.linuxArmRpmInspector
      : picks.linuxRpmInspector
    : linuxArm
      ? picks.linuxArmInspector
      : picks.linuxInspector
  return [
    {
      label: 'Windows:',
      links: [
        { text: 'Inspector MSI', href: picks.winInspector },
        { text: 'CLI zip', href: picks.winCli },
      ],
    },
    {
      label: 'macOS (Apple silicon):',
      links: [
        { text: 'Inspector DMG', href: picks.macArmInspector },
        { text: 'CLI zip', href: picks.macArmCli },
      ],
      alt: {
        prefix: 'Intel:',
        links: [
          { text: 'Inspector', href: picks.macIntelInspector },
          { text: 'CLI', href: picks.macIntelCli },
        ],
      },
      tail: { text: 'Homebrew', href: '#homebrew-macos-cli' },
    },
    {
      // The label and the format follow detection; order and phrasing do not.
      label: linuxArm ? 'Linux (ARM):' : 'Linux (64-bit):',
      links: [
        {
          text: linuxRpm ? 'Inspector .rpm' : 'Inspector .deb',
          href: linuxInspector,
        },
        { text: 'CLI zip', href: linuxArm ? picks.linuxArmCli : picks.linuxCli },
      ],
      alt: {
        links: [
          {
            // Name the formats this row is not already offering.
            text: joinList(linuxAltParts(linuxRpm, linuxArm)),
            href: '#stable',
          },
        ],
      },
    },
  ]
})

const linuxNote =
  'Inspector: .deb opens your software centre; .rpm is for Fedora, RHEL and openSUSE; AppImage runs on any glibc distro but needs chmod +x first. CLI: .deb or .rpm for a system install, or the portable zip. Alpine uses the musl zip.'

const pickTargets = {
  windows: { label: 'Windows', inspector: picks.winInspector, cli: picks.winCli },
  'windows-arm': {
    label: 'Windows',
    detail: 'Arm',
    inspector: picks.winInspector,
    cli: picks.winCli,
    note: 'Only an x64 build is published for Windows, so this runs under x64 emulation on Arm.',
  },
  'macos-arm': {
    label: 'macOS',
    detail: 'Apple silicon',
    inspector: picks.macArmInspector,
    cli: picks.macArmCli,
  },
  // Arch unreported (Safari, Firefox). Recommend the Apple silicon DMG but do
  // not claim to have detected a chip.
  macos: {
    label: 'macOS',
    inspector: picks.macArmInspector,
    cli: picks.macArmCli,
  },
  'macos-intel': {
    label: 'macOS',
    detail: 'Intel',
    inspector: picks.macIntelInspector,
    cli: picks.macIntelCli,
  },
  'linux-x64': {
    label: 'Linux',
    detail: '64-bit',
    inspector: picks.linuxInspector,
    cli: picks.linuxCli,
    note: linuxNote,
  },
  'linux-arm': {
    label: 'Linux',
    detail: 'ARM',
    inspector: picks.linuxArmInspector,
    cli: picks.linuxArmCli,
    note: linuxNote,
  },
}

// Linux gets a chooser dialog: it is the only platform with both a package-format
// and an architecture choice. Windows has one MSI; macOS is settled by the arch hint.
const linuxDownloads = {
  deb: stable.inspector.deb,
  rpm: stable.inspector.rpm,
  appimage: stable.inspector.appimage,
  zip: {
    'linux-x64': stable.inspector['linux-x64'],
    'linux-arm64': stable.inspector['linux-arm64'],
  },
}

function isMatch(key) {
  return rowMatch.value?.row === key
}

/**
 * Row classes for the matched platform. A suggestion gets a dashed rule instead
 * of the solid brand rule, so a guess never looks like a detection.
 */
function rowClass(key) {
  if (!isMatch(key)) return undefined
  return rowMatch.value.certain ? 'is-detected' : 'is-suggested'
}

/** "Detected" only when the browser proved it; Safari/Firefox on macOS suggest. */
function badgeText(key) {
  if (!isMatch(key)) return ''
  return rowMatch.value.certain ? 'Detected' : 'Suggested'
}

function badgeClass(key) {
  return isMatch(key) && !rowMatch.value.certain ? 'badge-pre--suggested' : undefined
}

/**
 * One-line Linux installer for a channel. The Beta section must not hand out the
 * command that installs Stable, so `--channel beta` is appended there.
 */
function installCmd(ch, product) {
  const base = 'curl -fsSL https://titaniumproxy.com/install.sh | sh'
  const args = [product, ch.id === 'beta' ? '--channel beta' : ''].filter(Boolean)
  return args.length ? `${base} -s -- ${args.join(' ')}` : base
}
</script>

Download **Inspector** (desktop debugger) or the **CLI** (reverse proxy) for your OS. Inspector prefers **Windows MSI**, **macOS DMG**, and **Linux .deb / .rpm / AppImage**. The CLI prefers a portable **zip** on every OS, plus **Linux .deb / .rpm**. Portable zips are what `titanium update` uses for a directory install.

Pick **Stable** for production or **Beta** for the newest builds. Then choose Inspector or CLI below.

<DownloadPicks :groups="pickGroups" :targets="pickTargets" :version="stable.tag" :linux-downloads="linuxDownloads" />

<div
  v-for="ch in channels"
  :key="ch.id"
  class="download-channel"
  :class="'download-channel--' + ch.id"
>
  <h2 :id="ch.id">
    {{ ch.label }}
    <span v-if="ch.data.tag" class="badge-pre" :class="{ 'badge-pre--beta': ch.id === 'beta' }">{{ ch.data.tag }}</span>
  </h2>
  <p class="channel-hint" :class="{ 'channel-hint--beta': ch.id === 'beta' }">
    {{ ch.hint }}
    <template v-if="!ch.data.tag">
      — no product release on this channel yet; see
      <a :href="links.releasesUrl">GitHub Releases</a>.
    </template>
  </p>

  <h3 :id="ch.id + '-inspector'">Inspector</h3>
  <p>
    Desktop HTTPS / HTTP debugger (decrypt on machines you control).
    <a href="/docs/inspector">Inspector guide</a>.
  </p>
  <figure v-if="ch.id === 'stable'" class="inspector-preview">
    <img :src="inspectorScreenshot" alt="Titanium Inspector session grid with HTTPS decrypt and headers pane" width="1400" height="888" />
    <figcaption>
      Session grid, HTTPS decrypt, and inspectors.
    </figcaption>
  </figure>
  <div class="download-grid">
    <div class="download-row" :class="rowClass('win')">
      <strong>Windows MSI</strong>
      <a v-if="ch.data.inspector.msi" :href="ch.data.inspector.msi.url">{{ ch.data.inspector.msi.name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span v-if="isMatch('win')" class="badge-pre" :class="badgeClass('win')">{{ badgeText('win') }}</span>
    </div>
    <div class="download-row" :class="rowClass('mac-arm')">
      <strong>macOS (Apple silicon) DMG</strong>
      <a v-if="ch.data.inspector.dmg && ch.data.inspector.dmg['osx-arm64']" :href="ch.data.inspector.dmg['osx-arm64'].url">{{ ch.data.inspector.dmg['osx-arm64'].name }}</a>
      <a v-else-if="ch.data.inspector['osx-arm64']" :href="ch.data.inspector['osx-arm64'].url">{{ ch.data.inspector['osx-arm64'].name }} (zip)</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span v-if="isMatch('mac-arm')" class="badge-pre" :class="badgeClass('mac-arm')">{{ badgeText('mac-arm') }}</span>
    </div>
    <div class="download-row" :class="rowClass('mac-intel')">
      <strong>macOS (Intel) DMG</strong>
      <a v-if="ch.data.inspector.dmg && ch.data.inspector.dmg['osx-x64']" :href="ch.data.inspector.dmg['osx-x64'].url">{{ ch.data.inspector.dmg['osx-x64'].name }}</a>
      <a v-else-if="ch.data.inspector['osx-x64']" :href="ch.data.inspector['osx-x64'].url">{{ ch.data.inspector['osx-x64'].name }} (zip)</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span class="vp-muted">Intel Macs only.</span>
      <span v-if="isMatch('mac-intel')" class="badge-pre" :class="badgeClass('mac-intel')">{{ badgeText('mac-intel') }}</span>
    </div>
    <div v-if="rowMatch && rowMatch.row.startsWith('linux')" class="linux-quickstart">
      <p><strong>Fastest on Linux.</strong> Verifies the release signature and adds Inspector to your application menu:</p>
      <pre><code>{{ installCmd(ch) }}</code></pre>
      <p class="vp-muted">
        For the CLI: <code>{{ installCmd(ch, 'cli') }}</code>.
        Needs 64-bit glibc. Prefer a system package? Use .deb or .rpm below.
        <a href="/docs/install#which-linux-package">Linux install guide</a>.
      </p>
    </div>
    <div class="download-row" :class="rowClass('linux-x64-deb')">
      <strong>Linux (64-bit) .deb</strong>
      <a v-if="ch.data.inspector.deb && ch.data.inspector.deb['linux-x64']" :href="ch.data.inspector.deb['linux-x64'].url">{{ ch.data.inspector.deb['linux-x64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span class="vp-muted">Debian, Ubuntu, Mint</span>
      <span v-if="isMatch('linux-x64-deb')" class="badge-pre" :class="badgeClass('linux-x64-deb')">{{ badgeText('linux-x64-deb') }}</span>
    </div>
    <div class="download-row" :class="rowClass('linux-x64-rpm')">
      <strong>Linux (64-bit) .rpm</strong>
      <a v-if="ch.data.inspector.rpm && ch.data.inspector.rpm['linux-x64']" :href="ch.data.inspector.rpm['linux-x64'].url">{{ ch.data.inspector.rpm['linux-x64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span class="vp-muted">Fedora, RHEL, openSUSE</span>
      <span v-if="isMatch('linux-x64-rpm')" class="badge-pre" :class="badgeClass('linux-x64-rpm')">{{ badgeText('linux-x64-rpm') }}</span>
    </div>
    <div class="download-row">
      <strong>Linux (64-bit) AppImage</strong>
      <a v-if="ch.data.inspector.appimage && ch.data.inspector.appimage['linux-x64']" :href="ch.data.inspector.appimage['linux-x64'].url">{{ ch.data.inspector.appimage['linux-x64'].name }}</a>
      <a v-else-if="ch.data.inspector['linux-x64']" :href="ch.data.inspector['linux-x64'].url">{{ ch.data.inspector['linux-x64'].name }} (zip)</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span class="vp-muted">chmod +x, then run</span>
    </div>
    <div class="download-row" :class="rowClass('linux-arm-deb')">
      <strong>Linux (ARM) .deb</strong>
      <a v-if="ch.data.inspector.deb && ch.data.inspector.deb['linux-arm64']" :href="ch.data.inspector.deb['linux-arm64'].url">{{ ch.data.inspector.deb['linux-arm64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span class="vp-muted">Debian, Ubuntu, Mint</span>
      <span v-if="isMatch('linux-arm-deb')" class="badge-pre" :class="badgeClass('linux-arm-deb')">{{ badgeText('linux-arm-deb') }}</span>
    </div>
    <div class="download-row" :class="rowClass('linux-arm-rpm')">
      <strong>Linux (ARM) .rpm</strong>
      <a v-if="ch.data.inspector.rpm && ch.data.inspector.rpm['linux-arm64']" :href="ch.data.inspector.rpm['linux-arm64'].url">{{ ch.data.inspector.rpm['linux-arm64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span class="vp-muted">Fedora, RHEL, openSUSE</span>
      <span v-if="isMatch('linux-arm-rpm')" class="badge-pre" :class="badgeClass('linux-arm-rpm')">{{ badgeText('linux-arm-rpm') }}</span>
    </div>
    <div class="download-row">
      <strong>Linux (ARM) AppImage</strong>
      <a v-if="ch.data.inspector.appimage && ch.data.inspector.appimage['linux-arm64']" :href="ch.data.inspector.appimage['linux-arm64'].url">{{ ch.data.inspector.appimage['linux-arm64'].name }}</a>
      <a v-else-if="ch.data.inspector['linux-arm64']" :href="ch.data.inspector['linux-arm64'].url">{{ ch.data.inspector['linux-arm64'].name }} (zip)</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span class="vp-muted">chmod +x, then run</span>
    </div>
    <div class="download-row">
      <strong>Alpine (64-bit)</strong>
      <a v-if="ch.data.inspector['linux-musl-x64']" :href="ch.data.inspector['linux-musl-x64'].url">{{ ch.data.inspector['linux-musl-x64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
    </div>
    <div class="download-row">
      <strong>Alpine (ARM)</strong>
      <a v-if="ch.data.inspector['linux-musl-arm64']" :href="ch.data.inspector['linux-musl-arm64'].url">{{ ch.data.inspector['linux-musl-arm64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
    </div>
  </div>

  <h3 :id="ch.id + '-cli'">CLI</h3>
  <p>
    Command-line reverse / edge proxy (<code>titanium</code> / <code>twp</code>).
    <a href="/docs/cli">CLI guide</a>.
  </p>
  <div class="download-grid">
    <div class="download-row" :class="rowClass('win')">
      <strong>Windows (64-bit)</strong>
      <a v-if="ch.data.cli['win-x64']" :href="ch.data.cli['win-x64'].url">{{ ch.data.cli['win-x64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span v-if="isMatch('win')" class="badge-pre" :class="badgeClass('win')">{{ badgeText('win') }}</span>
    </div>
    <div class="download-row" :class="rowClass('mac-arm')">
      <strong>macOS (Apple silicon)</strong>
      <a v-if="ch.data.cli['osx-arm64']" :href="ch.data.cli['osx-arm64'].url">{{ ch.data.cli['osx-arm64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span v-if="isMatch('mac-arm')" class="badge-pre" :class="badgeClass('mac-arm')">{{ badgeText('mac-arm') }}</span>
    </div>
    <div class="download-row" :class="rowClass('mac-intel')">
      <strong>macOS (Intel)</strong>
      <a v-if="ch.data.cli['osx-x64']" :href="ch.data.cli['osx-x64'].url">{{ ch.data.cli['osx-x64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span v-if="isMatch('mac-intel')" class="badge-pre" :class="badgeClass('mac-intel')">{{ badgeText('mac-intel') }}</span>
    </div>
    <div class="download-row" :class="rowClass('linux-x64-deb')">
      <strong>Linux (64-bit) .deb</strong>
      <a v-if="ch.data.cli.deb && ch.data.cli.deb['linux-x64']" :href="ch.data.cli.deb['linux-x64'].url">{{ ch.data.cli.deb['linux-x64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span class="vp-muted">Debian, Ubuntu, Mint</span>
      <span v-if="isMatch('linux-x64-deb')" class="badge-pre" :class="badgeClass('linux-x64-deb')">{{ badgeText('linux-x64-deb') }}</span>
    </div>
    <div class="download-row" :class="rowClass('linux-x64-rpm')">
      <strong>Linux (64-bit) .rpm</strong>
      <a v-if="ch.data.cli.rpm && ch.data.cli.rpm['linux-x64']" :href="ch.data.cli.rpm['linux-x64'].url">{{ ch.data.cli.rpm['linux-x64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span class="vp-muted">Fedora, RHEL, openSUSE</span>
      <span v-if="isMatch('linux-x64-rpm')" class="badge-pre" :class="badgeClass('linux-x64-rpm')">{{ badgeText('linux-x64-rpm') }}</span>
    </div>
    <div class="download-row">
      <strong>Linux (64-bit) .zip</strong>
      <a v-if="ch.data.cli['linux-x64']" :href="ch.data.cli['linux-x64'].url">{{ ch.data.cli['linux-x64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span class="vp-muted">portable binary + twp alias</span>
    </div>
    <div class="download-row" :class="rowClass('linux-arm-deb')">
      <strong>Linux (ARM) .deb</strong>
      <a v-if="ch.data.cli.deb && ch.data.cli.deb['linux-arm64']" :href="ch.data.cli.deb['linux-arm64'].url">{{ ch.data.cli.deb['linux-arm64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span v-if="isMatch('linux-arm-deb')" class="badge-pre" :class="badgeClass('linux-arm-deb')">{{ badgeText('linux-arm-deb') }}</span>
    </div>
    <div class="download-row" :class="rowClass('linux-arm-rpm')">
      <strong>Linux (ARM) .rpm</strong>
      <a v-if="ch.data.cli.rpm && ch.data.cli.rpm['linux-arm64']" :href="ch.data.cli.rpm['linux-arm64'].url">{{ ch.data.cli.rpm['linux-arm64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
      <span class="vp-muted">Fedora, RHEL, openSUSE</span>
      <span v-if="isMatch('linux-arm-rpm')" class="badge-pre" :class="badgeClass('linux-arm-rpm')">{{ badgeText('linux-arm-rpm') }}</span>
    </div>
    <div class="download-row">
      <strong>Linux (ARM) .zip</strong>
      <a v-if="ch.data.cli['linux-arm64']" :href="ch.data.cli['linux-arm64'].url">{{ ch.data.cli['linux-arm64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
    </div>
    <div class="download-row">
      <strong>Alpine (64-bit)</strong>
      <a v-if="ch.data.cli['linux-musl-x64']" :href="ch.data.cli['linux-musl-x64'].url">{{ ch.data.cli['linux-musl-x64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
    </div>
    <div class="download-row">
      <strong>Alpine (ARM)</strong>
      <a v-if="ch.data.cli['linux-musl-arm64']" :href="ch.data.cli['linux-musl-arm64'].url">{{ ch.data.cli['linux-musl-arm64'].name }}</a>
      <span v-else class="vp-muted">Not published yet</span>
    </div>
  </div>
</div>

## Homebrew (macOS CLI)

```shell
brew tap justcoding121/titanium
brew install titanium
```

## Plus

Plus is **not** a separate download. After the CLI:

```shell
titanium update --plus
```

Then enable it in config — see [Plus](/docs/plus).

## Library (NuGet)

```shell
dotnet add package Titanium.Web.Proxy
# Newer than stable:
dotnet add package Titanium.Web.Proxy --prerelease
```

## Advanced

- **Alpine containers:** use the Alpine rows above, not the regular Linux zip. Those builds use musl. Details: [HTTP/3](/docs/http3) and [Install](/docs/install#advanced).
- **Windows signing:** Authenticode publisher **Jehonathan Thomas**.
- **Some GitHub tags are NuGet-only** (no CLI/Inspector assets). Prefer this page or a release that lists the installers you need.

## Release notes

See [Releases](/releases) or [all assets on GitHub](https://github.com/justcoding121/titanium-web-proxy/releases).

## See also

- [Install](/docs/install)
- [Getting started](/docs/getting-started)
- [HTTP/3](/docs/http3)
