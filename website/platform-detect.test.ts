import assert from 'node:assert/strict'
import test from 'node:test'
import { detectPlatform } from './.vitepress/theme/platform-detect.ts'

const chromeLinuxX64Ua =
  'Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36'
const firefoxLinuxArmUa =
  'Mozilla/5.0 (X11; Linux aarch64; rv:131.0) Gecko/20100101 Firefox/131.0'
const safariMacUa =
  'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15'
const androidUa =
  'Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36'

test('Chrome on ARM Linux uses the client hint, not the frozen x86_64 UA', () => {
  const platform = detectPlatform(chromeLinuxX64Ua, { platform: 'Linux', architecture: 'arm' })
  assert.deepEqual(platform, { os: 'linux', arch: 'arm64', distro: 'unknown' })
})

test('Chrome on ARM Linux with no hint stays on the x64 UA', () => {
  const platform = detectPlatform(chromeLinuxX64Ua)
  assert.deepEqual(platform, { os: 'linux', arch: 'x64', distro: 'unknown' })
})

test('Firefox on ARM Linux reads aarch64 from the UA', () => {
  const platform = detectPlatform(firefoxLinuxArmUa)
  assert.deepEqual(platform, { os: 'linux', arch: 'arm64', distro: 'unknown' })
})

test('Safari on macOS does not guess a chip', () => {
  const platform = detectPlatform(safariMacUa)
  assert.deepEqual(platform, { os: 'macos', arch: 'unknown', distro: 'unknown' })
})

test('Chrome on Apple silicon uses the arm hint', () => {
  const platform = detectPlatform(safariMacUa, { platform: 'macOS', architecture: 'arm' })
  assert.deepEqual(platform, { os: 'macos', arch: 'arm64', distro: 'unknown' })
})

test('Windows on Arm uses the arm hint', () => {
  const ua = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36'
  const platform = detectPlatform(ua, { platform: 'Windows', architecture: 'arm' })
  assert.deepEqual(platform, { os: 'windows', arch: 'arm64', distro: 'unknown' })
})

test('iPad desktop mode is mobile, not a Mac', () => {
  const platform = detectPlatform(safariMacUa, undefined, 5)
  assert.deepEqual(platform, { os: 'mobile', arch: 'unknown', distro: 'unknown' })
})

test('Android is mobile', () => {
  const platform = detectPlatform(androidUa)
  assert.deepEqual(platform, { os: 'mobile', arch: 'unknown', distro: 'unknown' })
})

const chromeOsUa =
  'Mozilla/5.0 (X11; CrOS x86_64 14541.0.0) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36'

test('ChromeOS is not treated as a Linux desktop', () => {
  // Its UA says "X11; CrOS ... Linux" and would otherwise select the glibc
  // Linux artefacts, none of which install on ChromeOS.
  assert.deepEqual(detectPlatform(chromeOsUa), {
    os: 'chromeos',
    arch: 'unknown',
    distro: 'unknown',
  })
})

test('ChromeOS wins over a Linux client-hint platform', () => {
  assert.deepEqual(detectPlatform(chromeOsUa, { platform: 'Linux' }), {
    os: 'chromeos',
    arch: 'unknown',
    distro: 'unknown',
  })
})

test('ChromeOS is not mistaken for mobile', () => {
  assert.notEqual(detectPlatform(chromeOsUa).os, 'mobile')
})

// Distro family. Only Firefox puts a distro token in the Linux UA; Chromium
// freezes it to "X11; Linux", so unknown is the honest answer there.
const distroCases: [string, string, string][] = [
  ['Firefox on Ubuntu', 'Mozilla/5.0 (X11; Ubuntu; Linux x86_64; rv:131.0) Gecko/20100101 Firefox/131.0', 'deb'],
  ['Firefox on Debian', 'Mozilla/5.0 (X11; Debian; Linux x86_64; rv:131.0) Gecko/20100101 Firefox/131.0', 'deb'],
  ['Firefox on Fedora', 'Mozilla/5.0 (X11; Fedora; Linux x86_64; rv:131.0) Gecko/20100101 Firefox/131.0', 'rpm'],
  ['Firefox on openSUSE', 'Mozilla/5.0 (X11; openSUSE; Linux x86_64; rv:131.0) Gecko/20100101 Firefox/131.0', 'rpm'],
  ['Firefox on RHEL', 'Mozilla/5.0 (X11; Red Hat Enterprise Linux; Linux x86_64; rv:131.0) Gecko/20100101 Firefox/131.0', 'rpm'],
  ['Firefox generic Linux', 'Mozilla/5.0 (X11; Linux x86_64; rv:131.0) Gecko/20100101 Firefox/131.0', 'unknown'],
  ['Chromium (frozen UA)', chromeLinuxX64Ua, 'unknown'],
]

for (const [name, ua, expected] of distroCases) {
  test(`distro family: ${name} -> ${expected}`, () => {
    assert.equal(detectPlatform(ua).distro, expected)
  })
}

test('a distro token never changes the detected OS or arch', () => {
  const fedora = 'Mozilla/5.0 (X11; Fedora; Linux aarch64; rv:131.0) Gecko/20100101 Firefox/131.0'
  const platform = detectPlatform(fedora)
  assert.equal(platform.os, 'linux')
  assert.equal(platform.arch, 'arm64')
  assert.equal(platform.distro, 'rpm')
})

test('non-Linux platforms never report a distro family', () => {
  for (const ua of [safariMacUa, androidUa, chromeOsUa, 'Mozilla/5.0 (Windows NT 10.0; Win64; x64)']) {
    assert.equal(detectPlatform(ua).distro, 'unknown', ua)
  }
})
