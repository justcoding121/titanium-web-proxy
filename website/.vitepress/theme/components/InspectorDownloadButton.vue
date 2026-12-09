<script setup lang="ts">
import { computed } from 'vue'
import { data as links } from '../../../download.data'
import { prefersRpm, targetKeyFor } from '../download-target'
import { usePlatform } from '../platform'
import { stableDownloadLinks } from '../stable-downloads'
import LinuxDownloadPicker from './LinuxDownloadPicker.vue'

const props = withDefaults(
  defineProps<{
    /** Quiet link beside a detected desktop download. */
    moreHref?: string
    moreLabel?: string
    /** Where the generic button goes before detection, and on phones. */
    fallbackHref?: string
    fallbackLabel?: string
  }>(),
  {
    moreHref: '/download/',
    moreLabel: 'CLI & all platforms',
    fallbackHref: '/download/',
    fallbackLabel: 'Download Inspector or CLI',
  },
)

const platform = usePlatform()
const picks = stableDownloadLinks(links.stable)
const targetKey = computed(() => targetKeyFor(platform.value))

const isLinux = computed(() => platform.value?.os === 'linux')

/**
 * Direct installer for Windows and macOS. Linux uses the chooser instead,
 * because it has a package-format choice. Null until detection, and null for
 * phones, ChromeOS, and any other OS with no desktop installer.
 */
const direct = computed<{ label: string; href: string } | null>(() => {
  switch (targetKey.value) {
    case 'windows':
    case 'windows-arm':
      return { label: 'Windows', href: picks.winInspector }
    case 'macos':
    case 'macos-arm':
      return { label: 'macOS', href: picks.macArmInspector }
    case 'macos-intel':
      return { label: 'macOS', href: picks.macIntelInspector }
    default:
      return null
  }
})

const suggestsAppleSilicon = computed(() => targetKey.value === 'macos')

const linuxArch = computed(() => {
  const arch = platform.value?.arch
  return arch === 'arm64' ? 'arm64' : arch === 'x64' ? 'x64' : 'unknown'
})

const linuxFormat = computed<'deb' | 'rpm'>(() => (prefersRpm(platform.value) ? 'rpm' : 'deb'))

/** Desktop visitors get the detected installer plus a quiet link to the rest. */
const showMeta = computed(() => isLinux.value || direct.value != null)
</script>

<template>
  <div class="inspector-download">
    <LinuxDownloadPicker
      v-if="isLinux"
      :downloads="picks.linuxDownloads"
      :arch="linuxArch"
      :detected-format="linuxFormat"
      :version="picks.version"
    />
    <a v-else-if="direct" class="inspector-download__cta" :href="direct.href">
      Download Inspector for {{ direct.label }}
    </a>
    <a v-else class="inspector-download__cta" :href="props.fallbackHref">
      {{ props.fallbackLabel }}
    </a>

    <p v-if="showMeta" class="inspector-download__meta">
      <span v-if="picks.version">{{ picks.version }}</span>
      <a :href="props.moreHref">{{ props.moreLabel }}</a>
      <span v-if="suggestsAppleSilicon">
        Apple silicon ·
        <a :href="picks.macIntelInspector">Intel</a>
      </span>
    </p>
  </div>
</template>
