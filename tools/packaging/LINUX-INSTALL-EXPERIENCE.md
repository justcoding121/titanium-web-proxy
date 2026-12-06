# Linux install, update and uninstall

Status: design. Implementation is tracked in tasks T02 to T12.

## Background

A downloaded AppImage has no execute bit, and GNOME declares `application/vnd.appimage`
a subclass of `application/vnd.squashfs`, so double-click shows "Disk Image Mounter" and
does nothing. That cannot be fixed from our side. The flow we support is: install once,
then launch from the application menu.

All published formats stay. Each one exists for a different reader. AppImage is Inspector only. The CLI ships `.deb`, `.rpm`, and `.zip`; `install.sh cli` unpacks the verified CLI zip.

| Format | Who it is for |
| --- | --- |
| `.deb` / `.rpm` | Debian, Ubuntu, Fedora, RHEL, openSUSE. Installs dependencies, has uninstall hooks, suits managed fleets. CLI and Inspector. |
| AppImage | Inspector on Arch and other glibc distros, immutable distros (Silverblue, SteamOS), machines without root, trying the app without installing. |
| `linux-x64` / `linux-arm64` zip | Portable or scripted installs. Also what `titanium update` uses for a directory install. |
| musl zip | Alpine and containers. No AppImage is published for musl. |

This matches common practice: Bitwarden, Insomnia and Obsidian ship an AppImage beside a
deb (and often rpm, snap or flatpak); VS Code, Chrome, Edge and GitHub CLI ship deb and
rpm next to a plain archive.

## Target flow

```mermaid
flowchart TD
    downloadPage[Download page] --> installer["Installer one-liner"]
    downloadPage --> appImage[AppImage]
    downloadPage --> pkg["deb or rpm"]
    downloadPage --> archive["zip or musl zip"]
    installer --> verify["Verify GPG + SHA256, fail closed"]
    verify --> local["Install under home, icons, desktop entry, PATH"]
    appImage --> prompt["First run: Install locally offer"]
    prompt --> local
    local --> launch["Launch from app menu or terminal"]
    pkg --> launch
    archive --> launch
    launch --> update["In-app update picks the right method per install kind"]
    launch --> remove["Uninstall or package removal cleans proxy, CA and launchers"]
```

## Tasks

- **T02** Keep captured sessions out of the install directory so reinstall, update and
  uninstall never delete them.
- **T03** Write a complete desktop entry (icon, single category, `TryExec`) and copy the
  icons, so the app menu entry works and looks right. Do not shadow a deb/rpm install.
- **T04** Add `titanium-inspector --uninstall`: clear the system proxy, untrust the root
  CA, remove launchers, keep user data unless `--purge-data`.
- **T05** Give the CLI package a pre-remove script that stops and removes `titanium
  service` units.
- **T06** Refuse to apply an update whose release asset has no SHA256.
- **T07** Make Inspector in-app update work from an AppImage (atomic replace) and install
  deb/rpm updates through apt/dnf/zypper so new dependencies resolve.
- **T08** Teach the CLI to detect a deb, rpm, or zip install and update deb/rpm through the package manager.
- **T09** Install and load Plus from a plugin directory outside the CLI install
  directory, with a version check.
- **T10** Ship `install.sh`, a POSIX shell installer that verifies `SHA256SUMS` and
  `SHA256SUMS.asc` before installing, for both Inspector and the CLI.
- **T11** Pin `appimagetool` and add CI coverage for the mounted AppImage, the installer,
  and per-format update lifecycles.
- **T12** Document requirements, the installer, troubleshooting and uninstall on the
  website. Keep every format on the download page, each with its one-line purpose.

## Out of scope

- Making double-click on a downloaded AppImage launch it (blocked by GNOME).
- Bundling AppImageLauncher.
- apt/dnf repositories. The in-app updater covers deb/rpm without one.
