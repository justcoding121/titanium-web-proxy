# Install

Prefer the [Download](/download) page for buttons. This page is a short install guide.

## Inspector (desktop debugger)

1. Open [Download](/download) and pick **Inspector** for your OS (Windows MSI, macOS DMG, Linux `.deb` / `.rpm` / AppImage, or a portable zip).
2. Install or extract, then launch **Titanium Inspector**.
   - **macOS DMG:** open the disk image, drag **Titanium Inspector** into **Applications**, eject the DMG, then open the app from Applications. If you open the app from the DMG instead, Inspector offers to move itself into Applications.
3. Follow [Inspector](/docs/inspector) to capture and decrypt traffic.

## CLI (reverse proxy)

1. [Download](/download) the CLI for your OS. On Linux, use `.deb` or `.rpm` for a system install, or the portable zip. AppImage, MSI, and DMG are Inspector desktop formats.
2. Extract a zip if needed so `titanium` (and `twp`) are on your PATH or in the current folder.
3. Create a config and run — see [Getting started](/docs/getting-started).

**macOS optional:** if you use Homebrew, `brew tap justcoding121/titanium && brew install titanium`.

Stable and beta builds are on [Download](/download) / [GitHub Releases](https://github.com/justcoding121/titanium-web-proxy/releases).

**Start at boot:** `titanium service install -c <config>` (Administrator / sudo). Details: [CLI — service](/docs/cli#service).

**Updates:**

```shell
titanium update
titanium version --check
```

Use `--channel beta` when you intentionally follow beta.

**macOS in-place update note:** CLI builds through 8.0.8 generate an updater that cannot overwrite Homebrew-sourced `libssl.3.dylib` / `libcrypto.3.dylib` / `libmsquic.dylib` when those files are mode `0444`. If `titanium update` fails with `Permission denied` on those names, run `chmod -R u+w <install dir>` and retry, or reinstall from [Download](/download). Newer builds remove each destination file before copying so a fresh inode is used.

**winget (Windows):** the Windows CLI is a single self-contained `titanium.exe` (plus `twp.exe`), so winget's `Links` shortcuts work. Update a winget install with `winget upgrade`, not `titanium update`. A downloaded Plus bundle may be placed beside the `Links` shortcut rather than the package folder.

**Chocolatey (Windows):** package ids are `titanium-cli` and `titanium-inspector`. A release push is accepted into moderation before it becomes the approved package. Until a moderator approves it, `choco search titanium-cli --exact` keeps showing the last approved version. `choco search titanium-cli --pre --exact` lists a beta package once that package is visible.

## Plus (optional ops add-on)

After the CLI is installed:

```shell
titanium update --plus
titanium version --check --plus
```

There is no separate Plus download. Enable in config (`plus.enabled: true`). See [Plus](/docs/plus).

## Library (.NET)

```shell
dotnet add package Titanium.Web.Proxy
# Newer than stable:
dotnet add package Titanium.Web.Proxy --prerelease
```

## Advanced

### Which Linux package?

**Requirements:** 64-bit x86 or ARM, a glibc-based distribution new enough for .NET 10, and X11 or XWayland for Inspector. Alpine and other musl systems use the musl zip.

**Recommended: the installer.** It verifies the release signature, then installs into your home folder so the app appears in your application menu and updates work:

```shell
# Inspector
curl -fsSL https://titaniumproxy.com/install.sh | sh

# CLI
curl -fsSL https://titaniumproxy.com/install.sh | sh -s -- cli

# Beta channel
curl -fsSL https://titaniumproxy.com/install.sh | sh -s -- inspector --channel beta
```

Pick a package instead when you need system-wide install, dependency resolution, or fleet management. AppImage, MSI, and DMG are Inspector formats. The CLI ships:

- **`.deb` / `.rpm`:** Debian, Ubuntu, Fedora, RHEL, openSUSE. Integrates with the system and has a proper uninstall hook.
- **`linux-x64` / `linux-arm64` zip:** portable or scripted installs. This is also what `titanium update` uses for a directory install. `install.sh cli` verifies the signature and unpacks this zip.
- **musl zip (`linux-musl-*`):** Alpine and containers. No AppImage is published for musl.
- HTTP/3 support is bundled in the platform packages — see [HTTP/3](/docs/http3).
- Lua / WASM scripting natives ship in the same CLI RID zip (and in the default glibc GHCR image). On musl, take the musl zip so both HTTP/3 and scripting natives match. Verify with `titanium scripting-deps status` — see [Scripting](/docs/scripting).

### Running a downloaded AppImage

A browser download does not keep the execute bit, so a double-click does nothing. Make it executable and run it once:

```shell
chmod +x TitaniumInspector-linux-x64.AppImage
./TitaniumInspector-linux-x64.AppImage
```

Running an AppImage directly needs `fusermount` (package `fuse3` on Debian/Ubuntu). When Inspector starts, choose **Install** so it is added to your application menu; after that you can delete the downloaded file. The installer above does both steps for you and does not need FUSE.

### Double-click did nothing, or "Disk Image Mounter" appeared

Some desktops treat an AppImage as a disk image, and a downloaded file is not executable, so double-click silently does nothing. It is not a corrupt download. Run the two commands above, or use the installer.

### Uninstall

```shell
titanium-inspector --uninstall              # remove the app, keep settings and captures
titanium-inspector --uninstall --purge-data # also remove settings and captured sessions
```

This also clears the loopback system proxy and removes the Titanium root certificate from your browsers. Captured sessions live in `~/.cache/TitaniumInspector/session-cache` and survive reinstalling or updating. For a `.deb` / `.rpm` install, remove the package instead; the pre-remove script performs the same cleanup.

**Help → Uninstall** exists in the app, but what it does depends on how Inspector was installed:

| Install kind | Help → Uninstall |
| --- | --- |
| `.deb` / `.rpm` | Offers to remove the package for you behind a confirmation and a graphical password prompt. The package owns `/opt/titanium-inspector`, so deleting files directly would desync `dpkg`/`rpm` and the next upgrade would restore them — the package manager has to do it. Decline and it prints `sudo apt remove titanium-inspector` (or `sudo dnf remove titanium-inspector`) to run yourself. GNOME App Center does not list `.deb` packages, so it is not an alternative here. |
| AppImage / zip installed to your home folder | Runs the uninstall directly — no terminal needed. |
| AppImage you never installed | Also runs the uninstall. It clears the system proxy and the menu entry the app registered on first launch, then asks you to delete the downloaded file yourself. |

So the one case that needs a command is a `.deb` / `.rpm` install, and that is deliberate: the package manager, not the app, has to own that removal.

### Updates

Help → Check for updates works for every Inspector install kind. An AppImage replaces itself in place when its folder is writable, a deb/rpm install goes through your package manager and may ask for your password, and a zip install unpacks over itself. `titanium update` updates a CLI `.deb` or `.rpm` through the package manager and overlays a `.zip` install in place. The CLI does not ship an AppImage.

No install kind requires a typed command to update: deb and rpm raise a graphical password prompt (`pkexec`) and finish on their own, and AppImage/zip need no prompt unless the AppImage's folder is read-only.

### Trust / publisher

- **Windows:** Signed releases show Authenticode publisher **Jehonathan Thomas**. SmartScreen reputation builds over time.
- **macOS:** Prefer a notarized **DMG** for Inspector when published.
- **Linux:** Prefer `.deb` / `.rpm` (they install from a double-click; an AppImage needs `chmod +x` first). Verify releases with `SHA256SUMS` and `SHA256SUMS.asc`:

```shell
curl -fsSL https://titaniumproxy.com/titanium-releases.asc | gpg --import
# Fingerprint: A824 E886 0DAB 01FA DA94  4E2D 8E5A B43F 41C8 DE8F
sha256sum -c SHA256SUMS
gpg --verify SHA256SUMS.asc SHA256SUMS
```

### Update channels

`titanium update` uses **stable** by default or **beta** when you pass `--channel beta`. It does not pick “whichever is newer” across channels. Same-version checks treat assembly `7.0.5.0` and feed tag `7.0.5` as equal.

## See also

- [Download](/download)
- [Getting started](/docs/getting-started)
- [Releases](/releases)
- [Packaging notes (for contributors / packagers)](https://github.com/justcoding121/titanium-web-proxy/blob/develop/tools/packaging/PACKAGING.md)
