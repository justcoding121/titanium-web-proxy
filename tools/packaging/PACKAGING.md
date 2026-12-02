# Packaging notes (Titanium Inspector / Cli)

## RID matrix (8.0)

| Product | RIDs | Primary formats | Also attached |
| --- | --- | --- | --- |
| CLI | `win-x64`, `linux-x64`, `linux-arm64`, `linux-musl-*`, `osx-*` | win zip; linux glibc AppImage+deb+rpm; musl zip; osx zip (+ Homebrew) | All RIDs keep a **zip** for `titanium update` |
| Inspector | Same RIDs | win **MSI**; osx **DMG**; linux glibc AppImage+deb+rpm; musl zip | Zip for all RIDs |

HTTP/3 natives are bundled into every Linux/macOS publish via [`bundle-http3-native.ps1`](bundle-http3-native.ps1) + [`http3-native.lock.json`](http3-native.lock.json). Windows uses OS MsQuic (Win11 / Server 2022+).

Website [download](../../website/download.md) prefers MSI/DMG/AppImage/deb/rpm and hides redundant zips when those exist.

Container images (CLI, gateway, manager) live under [`docker/`](docker/); build from the repository root with `-f tools/packaging/docker/Dockerfile` (and the `.gateway` / `.manager` variants). The CLI image bundles Lua/Wasmtime natives for glibc RIDs; it still omits libmsquic. Helm charts stay under `deploy/helm/` (`version` 1.0.0 with product majors). Release CI packages charts onto the GitHub Release and pushes OCI to `oci://ghcr.io/justcoding121/charts`. `Titanium.Web.Proxy.Scripting` is not published to nuget.org (CLI-embedded only).

## Publish (local)

```powershell
$rid = "linux-x64"   # or linux-musl-x64, osx-arm64, win-x64, …
dotnet publish src/Titanium.Cli/Titanium.Cli.csproj -c Release -r $rid --self-contained true -p:AssemblyName=titanium -o artifacts/cli/$rid
pwsh ./tools/packaging/bundle-http3-native.ps1 -Rid $rid -PublishDir artifacts/cli/$rid
```

Inspector:

```powershell
dotnet publish src/Titanium.Inspector/Titanium.Inspector.csproj -c Release -r $rid --self-contained true -o artifacts/inspector/$rid
pwsh ./tools/packaging/bundle-http3-native.ps1 -Rid $rid -PublishDir artifacts/inspector/$rid
```

### MSI (Inspector, Windows only)

```powershell
./tools/packaging/build-inspector-msi.ps1 `
  -PayloadDir artifacts/inspector/win-x64 `
  -OutputMsi TitaniumInspector-win-x64.msi `
  -Version 7.0.0
```

Uses WiX 5 (`dotnet tool` manifest under `tools/packaging/wix/`) plus **WixToolset.UI.wixext** / **Util**.

### Windows Authenticode

Uses [Azure Artifact Signing](https://learn.microsoft.com/en-us/azure/artifact-signing/quickstart) in [`release.yml`](../../.github/workflows/release.yml) (`win-x64` CLI `titanium.exe`/`twp.exe`, `TitaniumInspector.exe`, and the MSI). Publisher is the validated individual identity (currently `CN=Jehonathan Thomas`). Leaf certificates are short-lived; timestamping is `http://timestamp.acs.microsoft.com`.

### macOS codesign + notarize + DMG

Scripts under [`osx/`](osx/):

| Script | Role |
| --- | --- |
| `build-app-bundle.sh` | `.app` from Inspector publish folder |
| `build-dmg.sh` | UDZO DMG with Applications symlink + Finder icon layout (`Titanium Inspector.app`). Set `TITANIUM_DMG_SKIP_LAYOUT=1` to skip Finder scripting on headless agents. |
| `sign-and-notarize.sh` | Developer ID codesign + `notarytool` + staple |
| `TitaniumInspector.entitlements` / `TitaniumCli.entitlements` | Hardened runtime (JIT + network) |

CI is **gated**: if `APPLE_CERTIFICATE_P12` (and related secrets) are unset, macOS jobs still build an **unsigned** DMG for artifact shape; notarize is skipped. Required GitHub secrets: `APPLE_DEVELOPER_ID`, `APPLE_CERTIFICATE_P12` (base64), `APPLE_CERTIFICATE_PASSWORD`, `NOTARY_KEY`, `NOTARY_KEY_ID`, `NOTARY_ISSUER`.

### Linux AppImage / deb / rpm

| Script | Role |
| --- | --- |
| [`linux/build-appimage.sh`](linux/build-appimage.sh) | AppImage for `cli` or `inspector` (glibc `linux-x64` / `linux-arm64`) |
| [`linux/build-deb-rpm.sh`](linux/build-deb-rpm.sh) | `.deb` + `.rpm` via `fpm` (deb fallback without fpm) |

Release asset names match the website loader: `Titanium.Cli-{rid}.{AppImage,deb,rpm}`, `TitaniumInspector-{rid}.{AppImage,deb,rpm,dmg}`.

### GPG checksums

[`sign-checksums.sh`](sign-checksums.sh) writes `SHA256SUMS` (always) and `SHA256SUMS.asc` / `release-manifest.json.asc` when `GPG_PRIVATE_KEY` (+ optional `GPG_PASSPHRASE`) is set in the release job.

### Homebrew (Mac CLI)

Formula source of truth: [`homebrew/titanium.rb`](homebrew/titanium.rb). Stable releases omit the `version` stanza and use literal `/vX.Y.Z/` download URLs (Homebrew infers the version); prereleases keep an explicit `version "X.Y.Z-beta"` line. After a release, run [`homebrew/bump-formula-from-sums.sh`](homebrew/bump-formula-from-sums.sh) (or the release workflow) and push to the `justcoding121/homebrew-titanium` tap (`Formula/titanium.rb`).

CLI update smoke: [`smoke/cli-update-ignores-proxy.sh`](smoke/cli-update-ignores-proxy.sh) runs in product-smoke primary package legs. It sets a loopback `HTTPS_PROXY` recorder and asserts `titanium update` records zero hits (update egress must not be MITM'd).

```shell
brew tap justcoding121/titanium
brew install titanium
```

### Linux / macOS desktop helpers (Inspector zips)

Release publish copies helpers into each Inspector zip:

| RID | Helpers |
| --- | --- |
| `linux-*` | `install.sh`, `uninstall.sh`, `TitaniumInspector.desktop.in`, `app.ico`, `desktop-icons.sh`, `titanium-inspector*.png` |
| `osx-*` | `install-app.sh`, `uninstall-app.sh`, `app.ico`, `desktop-icons.sh`, `AppIcon.icns` |

Prebuilt icons live in [`icons/`](icons/) (hicolor PNG sizes + macOS `AppIcon.icns`). Deb/rpm/AppImage/DMG packaging installs the Inspector set into the OS icon locations.

CLI does not install a Start menu, Dock, or application-menu launcher. It does ship a file icon: `src/Titanium.Cli/Assets/app.ico` is the Windows `ApplicationIcon` on `titanium.exe` and `twp.exe` (copied from the same publish, so both binaries match), and `icons/titanium-cli-*.png` is the Linux AppImage icon. `build-appimage.sh` reads those PNGs from this directory at release time; the CLI zip stays a single file on Windows.

**Linux:** extract the zip, then `./install.sh` (default prefix `~/.local`). **macOS:** prefer the notarized **DMG** — open it, drag **Titanium Inspector** onto **Applications**, eject the volume, then launch from Applications (or Spotlight). Zip fallback: extract, then `./install-app.sh` → `~/Applications/Titanium Inspector.app`. Running the app from the DMG volume works, but Inspector offers to move itself into Applications on first open. `./uninstall-app.sh` clears a loopback system proxy, then removes both `~/Applications/Titanium Inspector.app` and `/Applications/Titanium Inspector.app`.

Winget package IDs:

- `justcoding121.TitaniumInspector` (prefer MSI when attached to the Release)
- `justcoding121.TitaniumCli` (portable zip)

Manifest stubs live in `tools/packaging/winget/` (they still name an older version; bump them to the release you submit). Resubmit to `microsoft/winget-pkgs` only after the **first signed stable** with fresh SHA256s (do not resubmit unsigned `7.0.4`).

**Windows CLI zip is a single file.** The `win-x64` CLI is published with `PublishSingleFile`, so `titanium.exe` and `twp.exe` are self-contained. winget's portable install creates symlinks in `WinGet\Links`, and the .NET apphost does not follow a symlink to find `titanium.dll`; the old multi-file layout failed there with "titanium.dll does not exist". `release.yml` runs [`winget/test-links-symlink.ps1`](winget/test-links-symlink.ps1) after "Zip Cli" and blocks the release if either command fails through a symlink. Run the same script locally against a zip before a winget submission (needs an elevated shell or Developer Mode for symlinks).

Limitations under winget: update with `winget upgrade`, not `titanium update` (the exe lives in the package folder, not where the symlink is). `AppContext.BaseDirectory` may resolve to the `Links` folder rather than the package folder, so a downloaded Plus bundle may be placed there; this is documented, not redesigned.

## Plus bundle

The MIT CLI zip does not contain Titanium.Plus, Titanium.Xds, or Titanium.Cli.GeoIp. `titanium update --plus` prefers `products.plus.bundle` in the release manifest (a zip) and falls back to the legacy `products.plus.asset` single DLL when `bundle` is absent.

Build the zip and the legacy DLL with [`plus-bundle/build-plus-bundle.ps1`](plus-bundle/build-plus-bundle.ps1):

```powershell
./tools/packaging/plus-bundle/build-plus-bundle.ps1 -Tag 8.0.0 -Version 8.0.0 -OutputDirectory .
```

The script publishes [`plus-bundle/PlusBundle.csproj`](plus-bundle/PlusBundle.csproj) framework-dependent (no RID) and a framework-dependent CLI, then keeps top-level files whose names are not in the CLI publish. It writes `Titanium.Plus.files` (one plain file name per line, including itself) into `Titanium.Plus-<tag>.zip`, and copies `Titanium.Plus-<tag>.dll` for older feeds. The zip also carries `THIRD-PARTY-PLUS.txt` and `Titanium.Xds.NOTICE`.

`titanium update --plus` downloads the zip, checks SHA256 (and `size` when the manifest sets it), extracts to a temp directory beside the install, and swaps each file in with a `.new` / `.bak` pair. A failed swap rolls the set back. `titanium update --remove-plus` deletes exactly the names in `Titanium.Plus.files`. When that list is missing, it deletes `Titanium.Plus*.dll` only.

### Chocolatey (Windows)

Package ids: `titanium-cli` (zip), `titanium-inspector` (MSI). Stubs in [`chocolatey/`](chocolatey/). **Automatic:** merge to `beta` / `stable` → `cut-product-tag` → [`release.yml`](../../.github/workflows/release.yml) `publish-chocolatey` (bump SHA256s + `choco push` for stable and `-beta`). Re-push an existing tag with [`chocolatey-publish.yml`](../../.github/workflows/chocolatey-publish.yml). Secret name only: `CHOCOLATEY_API_KEY` (set via `gh secret set`; never commit the key). `iconUrl` must be a CDN URL pinned to the release tag (jsDelivr `cdn.jsdelivr.net/gh/...@vX.Y.Z/...`); GitHub raw links are rejected in moderation.

```shell
choco install titanium-cli
choco install titanium-inspector
choco install titanium-cli --pre
choco install titanium-inspector --pre
```

## HTTP/3 native lock file

- **Lock:** [`http3-native.lock.json`](http3-native.lock.json) — pinned URLs + SHA256 per RID.
- **Script:** [`bundle-http3-native.ps1`](bundle-http3-native.ps1) — download/verify → extract → copy beside binary → `patchelf --set-rpath '$ORIGIN'` on Linux MsQuic (OpenSSL is not copied; the host `libssl` is used) or `install_name_tool` `@loader_path` (macOS, which still bundles OpenSSL).
- **Cache:** `tools/packaging/.cache/http3-natives/` (gitignored). CI caches this with `actions/cache` keyed on the lock file.
- **License:** [`THIRD-PARTY-HTTP3.txt`](THIRD-PARTY-HTTP3.txt) is copied into every publish folder (MsQuic MIT + OpenSSL Apache-2.0). Inspector also ships [`THIRD-PARTY-INSPECTOR.txt`](THIRD-PARTY-INSPECTOR.txt) (Inter SIL OFL-1.1).

| RID | Source |
| --- | --- |
| `win-x64` | OS component (no DLL shipped) |
| `linux-x64` / `linux-arm64` | Ubuntu 22.04-class `.deb` (Microsoft `libmsquic` only). Host packages: `libnuma1` and `libssl3` |
| `linux-musl-x64` / `linux-musl-arm64` | Alpine v3.24 `.apk` (`libmsquic` only). Host packages: `numactl`, `lttng-ust`, `libssl3`, `libcrypto3`, `icu-libs`. The zip's `titanium` and `twp` commands say `apk add icu-libs` when ICU is missing, then run the binary. |
| `osx-x64` / `osx-arm64` | Homebrew `libmsquic` + `openssl@3` on `macos-latest` |

Do **not** mix glibc `.so` into musl zips (or the reverse). Do **not** redistribute LGPL/GPL natives (`libnuma`, `lttng-ust`) in the zip — install them on the host.

## Scripting native lock file

`scripting-native.lock.json` pins the natives behind `titanium scripting-deps` (same shape as the HTTP/3 lock):

| Native | Source |
| --- | --- |
| Lua 5.4.7 + Titanium Lua shim | Built from the lua.org source tarball (sha256 pinned) plus `tools/scripting/lua-shim/*.c` into `lua54.dll` / `liblua54.so` / `liblua54.dylib`. Needs a native compiler for the RID; skipped with a warning otherwise |
| Wasmtime C API 50.0.0 | Prebuilt GitHub release `*-c-api` archive per RID (sha256 pinned) → `wasmtime.dll` / `libwasmtime.so` / `libwasmtime.dylib` |

`bundle-scripting-native.ps1 -Rid <rid> -PublishDir <dir>` downloads, verifies, and copies them. Release CI **hard-fails** the CLI matrix when natives are missing (`-Strict` on matching hosts; musl Lua builds inside Alpine). Inspector zips do **not** bundle scripting natives. Licenses: `THIRD-PARTY-SCRIPTING.txt`. Local dev: `tools/scripting/README.md`. Bump Wasmtime by updating the version, URLs, and the GitHub asset digests together.

Managed libraries that ship inside the CLI zip, and are not already named in `THIRD-PARTY-HTTP3.txt` or `THIRD-PARTY-SCRIPTING.txt`, are listed in [`THIRD-PARTY-CLI.txt`](THIRD-PARTY-CLI.txt). Release CI copies that file into each CLI publish folder before the zip. The CLI container image copies the same file into `/app`. The Gateway image copies [`THIRD-PARTY-GATEWAY.txt`](THIRD-PARTY-GATEWAY.txt) and `src/Titanium.Gateway/LICENSE` into `/app`. The Manager image copies `src/Titanium.Manager/LICENSE` into `/app`.

## CI

See [`.github/workflows/release.yml`](../../.github/workflows/release.yml):

- Matrix RID × matching runner (`windows-latest` for `win-x64`; `ubuntu-24.04-arm` for linux-arm64 / musl-arm64; `macos-15-intel` for `osx-x64`; `macos-latest` for `osx-arm64`; Alpine container for musl Lua).
- Azure Artifact Signing on Windows; optional Apple notarize when secrets exist; optional GPG on checksums.
- Smoke: `linux-x64` / `linux-musl-x64` HTTP/3; `linux-x64` + `win-x64` scripting (`titanium scripting-deps status` + native files).
- Install smoke: [`inspector-install-smoke.yml`](../../.github/workflows/inspector-install-smoke.yml) installs the packaged Inspector (MSI, deb, DMG) and CLI on Windows, Linux, and macOS. An upgrade keeps Decrypt on. A fresh install starts with Decrypt off until it is turned on. Both must record a decrypted GET. Uninstall while capturing clears the loopback system proxy (MSI custom action / `deb-prerm.sh` / `uninstall-app.sh`). All five legs run and are blocking, including `macos-15-intel`. Required contexts on beta/stable are `windows-latest`, `ubuntu-latest`, `macos-latest`, and `ubuntu-24.04-arm`. Intel fresh installs omit Safari (known decrypt GET miss); upgrade-verify still includes it. `update-under-decrypt` and `in-app-apply` (loopback-gated `TITANIUM_UPDATE_AUTO_APPLY`) are advisory until promoted. Headless **rpm** / **AppImage** / **musl zip** upgrade+uninstall live in product-smoke via [`inspector-package-lifecycle.sh`](smoke/inspector-package-lifecycle.sh).
- Product smoke: [`product-smoke.yml`](../../.github/workflows/product-smoke.yml) smokes staged Inspector, CLI, Plus, OCI images, and Helm charts. Lifecycle coverage includes CLI update (version assert + loopback bypass), upgrade-from-published (incl. musl), deb/rpm package upgrade+remove, package-managed update refuse, `titanium service` install/start/stop/uninstall, Plus apply/upgrade/remove-plus, chart upgrade/rollback/uninstall hygiene, manager state-volume upgrade, and arm64 image load. New steps use [`enforce.sh`](smoke/enforce.sh) / `LIFECYCLE_ENFORCE` (soft until the repo variable is `true`). Asset completeness and `release-manifest.json` verification run in `release.yml`.
- Mounted AppImage: `packages-ubuntu` runs [`appimage-mount-run.sh`](smoke/appimage-mount-run.sh) without `APPIMAGE_EXTRACT_AND_RUN`, so the FUSE mount every user gets is exercised rather than only the extract fallback. The same job runs [`installer-script.sh`](smoke/installer-script.sh) against the built images and `shellcheck`/`dash -n` on `website/public/install.sh`.
- Lifecycle limits: dragging a macOS DMG app to Trash has no uninstall hook; rely on next-launch stale-proxy clear or `tools/packaging/osx/uninstall-app.sh`. The CLI has no `--clear-system-proxy` flag; only Inspector package uninstall clears the OS proxy. winget / scoop stay manifest-lint only. musl has no systemd (`cli-service` named exception). An AppImage replaces itself in place when its folder is writable; a read-only folder (or an inherited `APPIMAGE` that names another app) is refused by `RefuseApplyReason`.
- Helm: the smoked `.tgz` files are attached to the Release and `helm push`ed to OCI (`setup-helm` v5). Publish does not package the charts again.

Native bundling for CLI scripting runs on **release** and hard-fails the cut when incomplete.

### Local macOS Debug / `dotnet run`

`copy-http3-natives-osx.sh` (Inspector + CLI `CopyMacHttp3Natives` target) copies Homebrew MsQuic + OpenSSL beside `$(TargetDir)` with `@loader_path` rewrites. Framework-dependent hosts still need that directory on `DYLD_FALLBACK_LIBRARY_PATH` because `System.Net.Quic` loads MsQuic by leaf name only. Inspector/CLI call `Http3NativeBootstrap.EnsureAppLocalMsQuicVisible` at startup (and regenerate gitignored `Properties/launchSettings.json`) so a normal Debug launch enables HTTP/3 after `brew install libmsquic openssl@3`. Self-contained RID publishes do not need the re-exec path.

## Quarterly lock-file bump (CVE ownership)

Bundling OpenSSL/MsQuic means **this repo owns CVE patching** for those versions in distributed zips.

1. Bump package URLs/versions in `http3-native.lock.json`.
2. Recompute SHA256 for each URL.
3. Run a release (or local publish + smoke) for `linux-x64` and `linux-musl-x64`.
4. Ship a new GitHub Release so operators pick up patched natives.
