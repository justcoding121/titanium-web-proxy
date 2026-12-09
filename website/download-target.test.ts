import assert from 'node:assert/strict'
import test from 'node:test'
import { rowFor, targetKeyFor } from './.vitepress/theme/download-target.ts'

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

test('Linux highlights the matching architecture', () => {
  assert.deepEqual(rowFor({ os: 'linux', arch: 'x64' }), { row: 'linux-x64', certain: true })
  assert.deepEqual(rowFor({ os: 'linux', arch: 'arm64' }), { row: 'linux-arm', certain: true })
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
