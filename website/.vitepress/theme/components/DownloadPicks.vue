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
  /** Muted line under the actions, e.g. the Linux distro hint. */
  note?: string
}
</script>

<script setup lang="ts">
import { computed, type PropType } from 'vue'
import { usePlatform } from '../platform'
import LinuxDownloadPicker, { type LinuxDownloads } from './LinuxDownloadPicker.vue'

const props = defineProps({
  groups: { type: Array as PropType<PickGroup[]>, required: true },
  targets: { type: Object as PropType<Record<string, PickTarget>>, required: true },
  version: { type: String as PropType<string | null>, default: null },
  /**
   * Linux artefacts for the chooser. Present only where the site has download
   * data; omitted in docs that render quick picks without it.
   */
  linuxDownloads: { type: Object as PropType<LinuxDownloads | null>, default: null },
})

const platform = usePlatform()

/**
 * Which target to recommend. macOS without an arch client hint falls back to
 * Apple silicon: Safari and Firefox cannot distinguish the architectures, and
 * the Intel DMG stays one link away inside the list.
 */
const targetKey = computed<string | null>(() => {
  const p = platform.value
  if (!p) return null
  switch (p.os) {
    case 'windows':
      return p.arch === 'arm64' ? 'windows-arm' : 'windows'
    case 'macos':
      return p.arch === 'x64'
        ? 'macos-intel'
        : p.arch === 'arm64'
          ? 'macos-arm'
          : 'macos'
    case 'linux':
      return p.arch === 'arm64' ? 'linux-arm' : 'linux-x64'
    default:
      return null
  }
})

const target = computed(() =>
  targetKey.value ? (props.targets[targetKey.value] ?? null) : null,
)

const isMobile = computed(() => platform.value?.os === 'mobile')

/**
 * Keep the button row through first paint so a desktop CTA does not shift the
 * list. Phones, tablets, and any other visitor with no installer drop the row
 * once detection finishes, instead of leaving an empty slot.
 */
const showActions = computed(() => platform.value == null || target.value != null)

/** macOS without an arch hint is a suggestion, not a detection. */
const archKnown = computed(() => {
  const p = platform.value
  if (!p) return false
  if (p.os === 'macos') return p.arch === 'arm64' || p.arch === 'x64'
  return p.os === 'windows' || p.os === 'linux'
})

const detectedLabel = computed(() => {
  const t = target.value
  if (!t) return null
  return t.detail ? `${t.label} · ${t.detail}` : t.label
})

const bannerKind = computed(() => (archKnown.value ? 'Detected' : 'Suggested'))

/** Linux is the only platform with a package-format choice, so only it gets the dialog. */
const showLinuxPicker = computed(
  () => platform.value?.os === 'linux' && !!props.linuxDownloads,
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
      <template v-else-if="detectedLabel">
        <span class="download-picks__detected">{{ bannerKind }}: {{ detectedLabel }}</span>
        <span v-if="version" class="download-picks__version">{{ version }}</span>
        <a class="download-picks__reset" href="#stable-inspector">Not your platform?</a>
      </template>
      <template v-else>
        Stable downloads for Windows, macOS, and Linux<template v-if="version">
          ({{ version }})</template
        >.
      </template>
    </p>

    <div v-if="showActions" class="download-picks__actions">
      <template v-if="target">
        <LinuxDownloadPicker
          v-if="showLinuxPicker && linuxDownloads"
          :downloads="linuxDownloads"
          :arch="linuxArch"
          :version="version"
        />
        <a v-else class="download-picks__cta" :href="target.inspector">
          Download Inspector for {{ target.label }}
        </a>
        <a class="download-picks__secondary" :href="target.cli">CLI zip</a>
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
