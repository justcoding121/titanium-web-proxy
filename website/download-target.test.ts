import assert from 'node:assert/strict'
import test from 'node:test'
import { DOWNLOAD_ROWS, rowFor, targetKeyFor } from './.vitepress/theme/download-target.ts'

test('Windows highlights the Windows row and target', () => {
  const platform = { os: 'windows' as const, arch: 'x64' as const }
  assert.deepEqual(rowFor(platform), { row: 'win', certain: true })
  assert.equal(targetKeyFor(platform), 'windows')
})

test('Windows on ARM still points at the x64 artefacts', () => {
  const platform = { os: 'windows' as const, arch: 'arm64' as const }
  assert.deepEqual(rowFor(platform), { row: 'win', certain: true })
  assert.equal(targetKeyFor(platform), 'windows-arm')
})

test('macOS with an arm hint is a certain Apple silicon match', () => {
  const platform = { os: 'macos' as const, arch: 'arm64' as const }
  assert.deepEqual(rowFor(platform), { row: 'mac-arm', certain: true })
  assert.equal(targetKeyFor(platform), 'macos-arm')
})

test('macOS with an Intel hint is a certain Intel match', () => {
  const platform = { os: 'macos' as const, arch: 'x64' as const }
  assert.deepEqual(rowFor(platform), { row: 'mac-intel', certain: true })
  assert.equal(targetKeyFor(platform), 'macos-intel')
})

test('macOS without a chip hint suggests Apple silicon instead of detecting it', () => {
  const platform = { os: 'macos' as const, arch: 'unknown' as const }
  assert.deepEqual(rowFor(platform), { row: 'mac-arm', certain: false })
  assert.equal(targetKeyFor(platform), 'macos')
})

test('Linux badges the .deb row, not the AppImage', () => {
  // A browser download is not executable, so the AppImage needs chmod +x and
  // desktops may hand it to a disk-image mounter. The .deb installs from a
  // double-click, so it is the row the badge and the quick pick must name.
  assert.deepEqual(rowFor({ os: 'linux', arch: 'x64' }), { row: 'linux-x64-deb', certain: true })
  assert.deepEqual(rowFor({ os: 'linux', arch: 'arm64' }), { row: 'linux-arm-deb', certain: true })
})

test('Linux badges exactly one row per architecture, and it is the .deb', () => {
  // Regression guard: .deb and .rpm both install on Linux, but the browser
  // cannot tell Debian from Fedora, so only .deb may carry the badge, and the
  // AppImage must never be the badged row.
  const x64 = rowFor({ os: 'linux', arch: 'x64' })
  const arm = rowFor({ os: 'linux', arch: 'arm64' })
  assert.equal(x64?.row, 'linux-x64-deb')
  assert.equal(arm?.row, 'linux-arm-deb')
})

test('Linux quick-pick targets still name the platform, not a package format', () => {
  assert.equal(targetKeyFor({ os: 'linux', arch: 'x64' }), 'linux-x64')
  assert.equal(targetKeyFor({ os: 'linux', arch: 'arm64' }), 'linux-arm')
})

test('ChromeOS matches nothing: no published artefact installs there', () => {
  const platform = { os: 'chromeos' as const, arch: 'unknown' as const }
  assert.equal(rowFor(platform), null)
  assert.equal(targetKeyFor(platform), null)
})

test('phones and unknown visitors match nothing', () => {
  assert.equal(rowFor({ os: 'mobile', arch: 'unknown' }), null)
  assert.equal(rowFor({ os: 'unknown', arch: 'unknown' }), null)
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
      const hit = rowFor({ os, arch })
      if (hit) produced.add(hit.row)
    }
  }
  for (const row of DOWNLOAD_ROWS) {
    assert.ok(produced.has(row), `row "${row}" is declared but no platform selects it`)
  }
})
