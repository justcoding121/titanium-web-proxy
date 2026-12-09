import assert from 'node:assert/strict'
import test from 'node:test'
import {
  DOWNLOAD_ROWS,
  bannerKindFor,
  joinList,
  linuxAltParts,
  prefersRpm,
  rowFor,
  targetKeyFor,
} from './.vitepress/theme/download-target.ts'

test('Windows highlights the Windows row and target', () => {
  const platform = { os: 'windows' as const, arch: 'x64' as const, distro: 'unknown' as const }
  assert.deepEqual(rowFor(platform), { row: 'win', certain: true })
  assert.equal(targetKeyFor(platform), 'windows')
})

test('Windows on ARM still points at the x64 artefacts', () => {
  const platform = { os: 'windows' as const, arch: 'arm64' as const, distro: 'unknown' as const }
  assert.deepEqual(rowFor(platform), { row: 'win', certain: true })
  assert.equal(targetKeyFor(platform), 'windows-arm')
})

test('macOS with an arm hint is a certain Apple silicon match', () => {
  const platform = { os: 'macos' as const, arch: 'arm64' as const, distro: 'unknown' as const }
  assert.deepEqual(rowFor(platform), { row: 'mac-arm', certain: true })
  assert.equal(targetKeyFor(platform), 'macos-arm')
})

test('macOS with an Intel hint is a certain Intel match', () => {
  const platform = { os: 'macos' as const, arch: 'x64' as const, distro: 'unknown' as const }
  assert.deepEqual(rowFor(platform), { row: 'mac-intel', certain: true })
  assert.equal(targetKeyFor(platform), 'macos-intel')
})

test('macOS without a chip hint suggests Apple silicon instead of detecting it', () => {
  const platform = { os: 'macos' as const, arch: 'unknown' as const, distro: 'unknown' as const }
  assert.deepEqual(rowFor(platform), { row: 'mac-arm', certain: false })
  assert.equal(targetKeyFor(platform), 'macos')
})

test('Linux with no distro hint suggests the .deb, never the AppImage', () => {
  // A browser download is not executable, so the AppImage needs chmod +x and
  // desktops may hand it to a disk-image mounter. Chromium freezes the UA, so
  // its distro is unknowable; Debian/Ubuntu is the better default, but the
  // badge must say Suggested rather than claim the distro was detected.
  assert.deepEqual(rowFor({ os: 'linux', arch: 'x64', distro: 'unknown' }), {
    row: 'linux-x64-deb',
    certain: false,
  })
  assert.deepEqual(rowFor({ os: 'linux', arch: 'arm64', distro: 'unknown' }), {
    row: 'linux-arm-deb',
    certain: false,
  })
})

test('Linux on a Debian-family distro badges the .deb as detected', () => {
  assert.deepEqual(rowFor({ os: 'linux', arch: 'x64', distro: 'deb' }), {
    row: 'linux-x64-deb',
    certain: true,
  })
  assert.deepEqual(rowFor({ os: 'linux', arch: 'arm64', distro: 'deb' }), {
    row: 'linux-arm-deb',
    certain: true,
  })
})

test('Linux on an RPM-family distro badges the .rpm as detected', () => {
  // The .deb cannot install on Fedora, so badging it there would be wrong even
  // though it is the generic default.
  assert.deepEqual(rowFor({ os: 'linux', arch: 'x64', distro: 'rpm' }), {
    row: 'linux-x64-rpm',
    certain: true,
  })
  assert.deepEqual(rowFor({ os: 'linux', arch: 'arm64', distro: 'rpm' }), {
    row: 'linux-arm-rpm',
    certain: true,
  })
})

test('banner says Detected for a proven OS and architecture, Suggested otherwise', () => {
  // Chromium on Linux proved the OS and architecture; only the package is a guess.
  assert.equal(bannerKindFor({ os: 'linux', arch: 'x64', distro: 'unknown' }), 'Detected')
  assert.equal(bannerKindFor({ os: 'linux', arch: 'arm64', distro: 'rpm' }), 'Detected')
  assert.equal(bannerKindFor({ os: 'linux', arch: 'unknown', distro: 'unknown' }), 'Suggested')
  assert.equal(bannerKindFor({ os: 'windows', arch: 'x64', distro: 'unknown' }), 'Detected')
  assert.equal(bannerKindFor({ os: 'windows', arch: 'arm64', distro: 'unknown' }), 'Detected')
  assert.equal(bannerKindFor({ os: 'macos', arch: 'arm64', distro: 'unknown' }), 'Detected')
  assert.equal(bannerKindFor({ os: 'macos', arch: 'x64', distro: 'unknown' }), 'Detected')
  assert.equal(bannerKindFor({ os: 'macos', arch: 'unknown', distro: 'unknown' }), 'Suggested')
  assert.equal(bannerKindFor({ os: 'chromeos', arch: 'x64', distro: 'unknown' }), 'Suggested')
  assert.equal(bannerKindFor({ os: 'mobile', arch: 'unknown', distro: 'unknown' }), 'Suggested')
  assert.equal(bannerKindFor(null), 'Suggested')
})

test('exactly one Linux row is badged, and never the AppImage', () => {
  const seen = new Set<string>()
  for (const distro of ['deb', 'rpm', 'unknown'] as const) {
    for (const arch of ['x64', 'arm64'] as const) {
      const hit = rowFor({ os: 'linux', arch, distro })
      assert.ok(hit, `no row for ${distro}/${arch}`)
      assert.ok(!/appimage/.test(hit.row), `AppImage badged for ${distro}/${arch}`)
      seen.add(hit.row)
    }
  }
  assert.equal(seen.size, 4, 'expected deb and rpm rows for both architectures')
})

test('prefersRpm only true for an RPM-family distro', () => {
  assert.equal(prefersRpm({ os: 'linux', arch: 'x64', distro: 'rpm' }), true)
  assert.equal(prefersRpm({ os: 'linux', arch: 'x64', distro: 'deb' }), false)
  assert.equal(prefersRpm({ os: 'linux', arch: 'x64', distro: 'unknown' }), false)
  assert.equal(prefersRpm({ os: 'macos', arch: 'arm64', distro: 'unknown' }), false)
  assert.equal(prefersRpm(null), false)
})

test('Linux quick-pick targets still name the platform, not a package format', () => {
  assert.equal(targetKeyFor({ os: 'linux', arch: 'x64', distro: 'unknown' }), 'linux-x64')
  assert.equal(targetKeyFor({ os: 'linux', arch: 'arm64', distro: 'rpm' }), 'linux-arm')
})

test('ChromeOS matches nothing: no published artefact installs there', () => {
  const platform = { os: 'chromeos' as const, arch: 'unknown' as const, distro: 'unknown' as const }
  assert.equal(rowFor(platform), null)
  assert.equal(targetKeyFor(platform), null)
})

test('phones and unknown visitors match nothing', () => {
  assert.equal(rowFor({ os: 'mobile', arch: 'unknown', distro: 'unknown' }), null)
  assert.equal(rowFor({ os: 'unknown', arch: 'unknown', distro: 'unknown' }), null)
  assert.equal(rowFor(null), null)
  assert.equal(targetKeyFor(null), null)
})

test('download.md only badges keys the helpers can produce', async () => {
  // A typo in a row key used to fail silently: the row rendered unbadged and
  // nothing complained. Bind the page to the helper contract instead.
  const { readFile } = await import('node:fs/promises')
  const page = await readFile(new URL('./download.md', import.meta.url), 'utf8')
  const used = new Set(
    [...page.matchAll(/(?:rowClass|isMatch|badgeText|badgeClass)\('([a-z0-9-]+)'\)/g)].map(
      (m) => m[1],
    ),
  )
  assert.ok(used.size > 0, 'expected the page to badge at least one row')
  for (const key of used) {
    assert.ok(
      (DOWNLOAD_ROWS as readonly string[]).includes(key),
      `download.md badges unknown row key "${key}"`,
    )
  }
})

test('every declared row key is exercised by a platform', () => {
  const produced = new Set<string>()
  for (const os of ['windows', 'macos', 'linux'] as const) {
    for (const arch of ['x64', 'arm64', 'unknown'] as const) {
      for (const distro of ['deb', 'rpm', 'unknown'] as const) {
        const hit = rowFor({ os, arch, distro })
        if (hit) produced.add(hit.row)
      }
    }
  }
  for (const row of DOWNLOAD_ROWS) {
    assert.ok(produced.has(row), `row "${row}" is declared but no platform selects it`)
  }
})

test('linuxAltParts names only the formats the row is not already offering', () => {
  // The alt line sits right after the primary link, so repeating that format or
  // the architecture already in the label would read as a mistake.
  assert.deepEqual(linuxAltParts(false, false), ['rpm', 'AppImage', 'zip', 'ARM', 'Alpine'])
  assert.deepEqual(linuxAltParts(true, false), ['.deb', 'AppImage', 'zip', 'ARM', 'Alpine'])
  assert.deepEqual(linuxAltParts(false, true), ['rpm', 'AppImage', 'zip', 'Alpine'])
  assert.deepEqual(linuxAltParts(true, true), ['.deb', 'AppImage', 'zip', 'Alpine'])
})

test('joinList uses the page\'s "a, b, and c" phrasing', () => {
  assert.equal(joinList(['Alpine']), 'Alpine')
  assert.equal(joinList(['.deb', 'Alpine']), '.deb, and Alpine')
  assert.equal(
    joinList(['rpm', 'AppImage', 'ARM', 'Alpine']),
    'rpm, AppImage, ARM, and Alpine',
  )
  assert.deepEqual(joinList([]), '')
})
