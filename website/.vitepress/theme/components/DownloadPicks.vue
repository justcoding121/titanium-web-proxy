<script lang="ts">
export interface PickLink {
  text: string
  href: string
}

export interface PickGroup {
  label: string
  links: PickLink[]
  /** Smaller muted span after the main links, e.g. "Intel: DMG · CLI". */
  alt?: { prefix?: string; links: PickLink[] }
  /** Trailing link outside the muted span, e.g. Homebrew. */
  tail?: PickLink
}

export interface PickTarget {
  /** Platform name used in the banner and CTA, e.g. "Windows". */
  label: string
  /** Arch qualifier for the banner, e.g. "Apple silicon". */
  detail?: string
  inspector: string
  cli: string
  /** Secondary action label. Defaults to "CLI zip" when the target is a portable zip. */
  cliLabel?: string
  /** Muted line under the actions, e.g. the Linux distro hint. */
  note?: string
}
</script>

<script setup lang="ts">
import { computed, type PropType } from 'vue'
import { usePlatform } from '../platform'
import { bannerKindFor, prefersRpm, targetKeyFor } from '../download-target'
import LinuxDownloadPicker, { type LinuxDownloads } from './LinuxDownloadPicker.vue'

const props = defineProps({
  groups: { type: Array as PropType<PickGroup[]>, required: true },
  targets: { type: Object as PropType<Record<string, PickTarget>>, required: true },
  version: { type: String as PropType<string | null>, default: null },
  /** Prerelease tag for the quiet jump into the Beta section. */
  betaVersion: { type: String as PropType<string | null>, default: null },
  /**
   * Linux artefacts for the chooser. Present only where the site has download
   * data; omitted in docs that render quick picks without it.
   */
  linuxDownloads: { type: Object as PropType<LinuxDownloads | null>, default: null },
})

const platform = usePlatform()

/**
 * Which target to recommend, from the shared helper so the banner, the CTA, and
 * the per-row badges on the page can never disagree. macOS without an arch
 * client hint falls back to Apple silicon: Safari and Firefox cannot
 * distinguish the architectures, and the Intel DMG stays one link away.
 */
const targetKey = computed<string | null>(() => targetKeyFor(platform.value))

const target = computed(() =>
  targetKey.value ? (props.targets[targetKey.value] ?? null) : null,
)

const isMobile = computed(() => platform.value?.os === 'mobile')

/**
 * ChromeOS reports a Linux UA, but no published artefact targets it: the .deb,
 * .rpm, and AppImage assume a normal glibc desktop, and the Android app is a
 * separate product. Saying "no matching download" beats pointing at a .deb that
 * will not install.
 */
const isChromeOs = computed(() => platform.value?.os === 'chromeos')

/**
 * Keep the button row through first paint so a desktop CTA does not shift the
 * list. Phones, tablets, and any other visitor with no installer drop the row
 * once detection finishes, instead of leaving an empty slot.
 */
const showActions = computed(() => platform.value == null || target.value != null)

/**
 * "Detected" when the OS and architecture are proven. Linux with an unknown
 * distro still says Detected here; the .deb row separately says Suggested,
 * because the package was a guess. macOS without an arch hint stays Suggested.
 */
const bannerKind = computed(() => bannerKindFor(platform.value))

const detectedLabel = computed(() => {
  const t = target.value
  if (!t) return null
  return t.detail ? `${t.label} · ${t.detail}` : t.label
})

/** Linux is the only platform with a package-format choice, so only it gets the dialog. */
const showLinuxPicker = computed(
  () => platform.value?.os === 'linux' && !!props.linuxDownloads,
)

/**
 * Package format to preselect in the chooser. `.rpm` when the browser reported
 * an RPM-family distro (the .deb cannot install there); `.deb` otherwise, which
 * is the generic default. Same rule the badge uses, so the button beside the
 * banner and the badged row never name different packages.
 */
const linuxFormat = computed<'deb' | 'rpm'>(() =>
  prefersRpm(platform.value) ? 'rpm' : 'deb',
)

/** Detected architecture for the chooser; 'unknown' when no hint was available. */
const linuxArch = computed(() => {
  const a = platform.value?.arch
  return a === 'arm64' ? 'arm64' : a === 'x64' ? 'x64' : 'unknown'
})
</script>

<template>
  <div class="custom-block tip quick-picks download-picks">
    <p class="custom-block-title">Quick picks</p>

    <p class="download-picks__banner">
      <template v-if="isMobile">
        Titanium Inspector is a desktop app. Downloads for Windows, macOS, and Linux
        are below.
      </template>
      <template v-else-if="isChromeOs">
        ChromeOS is not supported by the Windows, macOS, or Linux builds. Downloads
        for those are below.
      </template>
      <template v-else-if="detectedLabel">
        <span class="download-picks__detected">{{ bannerKind }}: {{ detectedLabel }}</span>
        <span v-if="version" class="download-picks__version">{{ version }}</span>
        <a class="download-picks__reset" href="#stable-inspector">Not your platform?</a>
        <a v-if="betaVersion" class="download-picks__reset" href="#beta">Beta ({{ betaVersion }}) ↓</a>
      </template>
      <template v-else>
        Stable downloads for Windows, macOS, and Linux<template v-if="version">
          ({{ version }})</template
        >.
        <a v-if="betaVersion" class="download-picks__reset" href="#beta">Beta ({{ betaVersion }}) ↓</a>
      </template>
    </p>

    <div v-if="showActions" class="download-picks__actions">
      <template v-if="target">
        <LinuxDownloadPicker
          v-if="showLinuxPicker && linuxDownloads"
          :downloads="linuxDownloads"
          :arch="linuxArch"
          :detected-format="linuxFormat"
          :version="version"
        />
        <a v-else class="download-picks__cta" :href="target.inspector">
          Download Inspector for {{ target.label }}
        </a>
        <a class="download-picks__secondary" :href="target.cli">{{ target.cliLabel || 'CLI zip' }}</a>
      </template>
    </div>
    <p v-if="target?.note" class="download-picks__note vp-muted">{{ target.note }}</p>

    <ul>
      <li v-for="group in groups" :key="group.label">
        <strong>{{ group.label }}</strong>
        <template v-for="(link, i) in group.links" :key="link.href">
          <template v-if="i > 0"> · </template>
          <a :href="link.href">{{ link.text }}</a>
        </template>
        <span v-if="group.alt" class="quick-picks-alt">
          ·
          <template v-if="group.alt.prefix">{{ group.alt.prefix }} </template>
          <template v-for="(link, i) in group.alt.links" :key="link.href">
            <template v-if="i > 0"> · </template>
            <a :href="link.href">{{ link.text }}</a>
          </template>
        </span>
        <template v-if="group.tail">
          · <a :href="group.tail.href">{{ group.tail.text }}</a>
        </template>
      </li>
    </ul>
  </div>
</template>
