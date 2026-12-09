<script lang="ts">
export type LinuxFormat = 'deb' | 'rpm' | 'appimage'
export type LinuxArch = 'linux-x64' | 'linux-arm64'

/** One downloadable artefact for a (format, arch) pair. */
export interface LinuxAsset {
  url: string
  name: string
}

export interface LinuxDownloads {
  deb?: Partial<Record<LinuxArch, LinuxAsset>>
  rpm?: Partial<Record<LinuxArch, LinuxAsset>>
  appimage?: Partial<Record<LinuxArch, LinuxAsset>>
  /** Portable zip, used when a format has no asset for the chosen arch. */
  zip?: Partial<Record<LinuxArch, LinuxAsset>>
}
</script>

<script setup lang="ts">
import { computed, ref, useId, watch } from 'vue'

/**
 * Linux package chooser.
 *
 * Linux is the only platform with two independent variables — package format and
 * architecture — so it is the only one that opens a dialog. Windows has a single
 * MSI and macOS is settled by the arch client hint, so both stay direct links.
 *
 * Detection preselects arch (Chromium exposes it; the UA regex is the Firefox
 * fallback), but the control stays visible: Chromium hardcodes the Linux UA to
 * "x86_64" on every CPU, so a Firefox user on ARM64 is reported as x64 and must
 * be able to correct it without hunting for another download.
 */
const props = defineProps<{
  downloads: LinuxDownloads
  /** Detected arch, or 'unknown' when the browser gave no hint. */
  arch: 'x64' | 'arm64' | 'unknown'
  /**
   * Format to preselect. `.deb` by default; `.rpm` when the browser reported an
   * RPM-family distro, which is the package that actually installs there.
   */
  detectedFormat?: LinuxFormat
  version: string | null
}>()

const open = ref(false)
const dialogEl = ref<HTMLDialogElement | null>(null)
// The home page renders two choosers. Radios are grouped by name across the
// whole document, so each instance needs its own group.
const group = useId()

const format = ref<LinuxFormat>(props.detectedFormat ?? 'deb')

// Follow detection until the visitor picks a format themselves, so a late
// client hint or distro token still lands without fighting a manual choice.
const formatTouched = ref(false)
watch(
  () => props.detectedFormat,
  (next) => {
    if (formatTouched.value || !next) return
    format.value = next
  },
)

// Arch is held locally so the user can override detection.
const arch = ref<LinuxArch>(props.arch === 'arm64' ? 'linux-arm64' : 'linux-x64')

// Keep following detection until the user touches the control, so a late client
// hint (platform.ts refines it after mount) still lands.
const archTouched = ref(false)
watch(
  () => props.arch,
  (next) => {
    if (archTouched.value) return
    arch.value = next === 'arm64' ? 'linux-arm64' : 'linux-x64'
  },
)

const formats: { id: LinuxFormat; label: string; hint: string }[] = [
  { id: 'deb', label: '.deb', hint: 'Debian, Ubuntu, Mint, Pop!_OS' },
  { id: 'rpm', label: '.rpm', hint: 'Fedora, RHEL, openSUSE' },
  { id: 'appimage', label: 'AppImage', hint: 'Any glibc distro — needs chmod +x' },
]

const arches: { id: LinuxArch; label: string }[] = [
  { id: 'linux-x64', label: '64-bit x86' },
  { id: 'linux-arm64', label: 'ARM64' },
]

/** The chosen artefact, or the portable zip when that format is not published. */
const chosen = computed<LinuxAsset | null>(() => {
  const bag = props.downloads[format.value]
  const direct = bag?.[arch.value]
  if (direct) return direct
  return props.downloads.zip?.[arch.value] ?? null
})

const fallbackToZip = computed(
  () => !props.downloads[format.value]?.[arch.value] && !!props.downloads.zip?.[arch.value],
)

const summary = computed(() => {
  const f = formats.find((x) => x.id === format.value)!
  const a = arches.find((x) => x.id === arch.value)!
  return `${f.label} · ${a.label}`
})

const formatLabel = computed(
  () => formats.find((x) => x.id === format.value)?.label ?? format.value,
)
const archLabel = computed(
  () => arches.find((x) => x.id === arch.value)?.label ?? arch.value,
)

function chooseFormat(next: LinuxFormat) {
  formatTouched.value = true
  format.value = next
}

function chooseArch(next: LinuxArch) {
  archTouched.value = true
  arch.value = next
}

function startDownload() {
  const asset = chosen.value
  if (!asset) return
  // Navigate rather than window.open so the browser's own download UI is used,
  // exactly as the plain <a> links elsewhere on the page do.
  window.location.href = asset.url
  open.value = false
}

function show() {
  open.value = true
  // showModal() is what puts the dialog in the top layer with a backdrop; the
  // `open` attribute alone renders it inline, not as a modal.
  dialogEl.value?.showModal()
}

// Esc closes the native dialog; the browser handles that, this only mirrors state.
function onClose() {
  open.value = false
  dialogEl.value?.close()
}
</script>

<template>
  <button
    type="button"
    class="download-picks__cta"
    aria-haspopup="dialog"
    :aria-expanded="open"
    @click="show"
  >
    Download Inspector for Linux
  </button>

  <dialog ref="dialogEl" class="linux-picker" @close="onClose" @cancel.prevent="onClose">
    <form method="dialog" @submit.prevent>
      <h2 class="linux-picker__title">Download Titanium Inspector for Linux</h2>

      <fieldset class="linux-picker__group">
        <legend>Package</legend>
        <label v-for="f in formats" :key="f.id" class="linux-picker__option">
          <input
            type="radio"
            :name="'linux-format-' + group"
            :value="f.id"
            :checked="format === f.id"
            @change="chooseFormat(f.id)"
          />
          <span class="linux-picker__label">{{ f.label }}</span>
          <span class="linux-picker__hint">{{ f.hint }}</span>
        </label>
      </fieldset>

      <fieldset class="linux-picker__group">
        <legend>Architecture</legend>
        <label v-for="a in arches" :key="a.id" class="linux-picker__option linux-picker__option--inline">
          <input
            type="radio"
            :name="'linux-arch-' + group"
            :value="a.id"
            :checked="arch === a.id"
            @change="chooseArch(a.id)"
          />
          <span class="linux-picker__label">{{ a.label }}</span>
        </label>
      </fieldset>

      <p class="linux-picker__note">
        <template v-if="fallbackToZip">
          No {{ formatLabel }} build is published for {{ archLabel }}, so the portable zip is
          offered instead — unzip it and run <code>TitaniumInspector</code>.
        </template>
        <template v-else-if="format === 'appimage'">
          Make it executable with <code>chmod +x</code>, then run it. Updates are checked
          from inside the app.
        </template>
        <template v-else>
          Installs as a system package and adds an application-menu entry. Updates are
          checked from inside the app.
        </template>
      </p>

      <div class="linux-picker__actions">
        <button type="button" class="linux-picker__primary" :disabled="!chosen" @click="startDownload">
          Download {{ summary }}
        </button>
        <button type="button" class="linux-picker__cancel" @click="onClose">Cancel</button>
      </div>
    </form>
  </dialog>
</template>
