#!/bin/sh
# Titanium Inspector / CLI installer for Linux.
#
#   curl -fsSL https://titaniumproxy.com/install.sh | sh
#   curl -fsSL https://titaniumproxy.com/install.sh | sh -s -- cli
#   curl -fsSL https://titaniumproxy.com/install.sh | sh -s -- inspector --channel beta
#   curl -fsSL https://titaniumproxy.com/install.sh | sh -s -- --uninstall
#
# Installs into the user's home folder, so no root is needed. Every download is checked
# against SHA256SUMS and its detached GPG signature before anything is unpacked.
#
# The whole script is a function called on the last line, so a truncated download does nothing.

set -eu

REPO="justcoding121/titanium-web-proxy"
SITE="https://titaniumproxy.com"
KEY_URL="${SITE}/titanium-releases.asc"
KEY_FINGERPRINT="A824E8860DAB01FADA944E2D8E5AB43F41C8DE8F"

PRODUCT="inspector"
CHANNEL="stable"
VERSION=""
UNINSTALL=0
FROM_FILE=""

say() { printf '%s\n' "$*"; }
err() { printf '%s\n' "$*" >&2; }
die() { err "error: $*"; exit 1; }

usage() {
    cat <<'EOF'
Install Titanium Inspector (default) or the Titanium CLI on Linux.

Usage: install.sh [inspector|cli] [options]

  --channel stable|beta   Release channel (default: stable)
  --version X             Install a specific version, for example 8.0.9
  --uninstall             Remove the installed copy from your home folder
  --from-file PATH        Install from a local .zip (cli) or .AppImage (inspector) (skips download and GPG)
  -h, --help              Show this help

Examples:
  curl -fsSL https://titaniumproxy.com/install.sh | sh
  curl -fsSL https://titaniumproxy.com/install.sh | sh -s -- cli --channel beta
EOF
}

require_tools() {
    if [ "$UNINSTALL" = "1" ]; then
        return 0
    fi

    if [ "$PRODUCT" = "cli" ]; then
        if ! command -v unzip >/dev/null 2>&1 && ! command -v python3 >/dev/null 2>&1; then
            die "unzip (or python3) is required to unpack the CLI zip."
        fi
    fi

    if [ -n "$FROM_FILE" ]; then
        return 0
    fi

    command -v curl >/dev/null 2>&1 || die "curl is required."
    command -v sha256sum >/dev/null 2>&1 || die "sha256sum is required (coreutils)."
    command -v gpg >/dev/null 2>&1 || die "gnupg is required to verify the download. Install it with: apt-get install gnupg   (Fedora/openSUSE: dnf install gnupg2)"
}

detect_arch() {
    case "$(uname -m)" in
        x86_64|amd64) echo "linux-x64" ;;
        aarch64|arm64) echo "linux-arm64" ;;
        *) die "unsupported architecture: $(uname -m). Only x86_64 and aarch64 are published." ;;
    esac
}

require_glibc() {
    if [ -f /etc/alpine-release ]; then
        die "Alpine (musl) is not supported by this installer. Use the musl zip from ${SITE}/download"
    fi
    if command -v ldd >/dev/null 2>&1 && ldd --version 2>&1 | grep -qi musl; then
        die "This system uses musl. Use the musl zip from ${SITE}/download"
    fi
}

asset_name() {
    if [ "$2" = "cli" ]; then
        echo "Titanium.Cli-$1.zip"
    else
        echo "TitaniumInspector-$1.AppImage"
    fi
}

resolve_base_url() {
    if [ -n "$VERSION" ]; then
        tag="v$(printf '%s' "$VERSION" | sed 's/^v//')"
        echo "https://github.com/${REPO}/releases/download/${tag}"
        return 0
    fi

    if [ "$CHANNEL" = "stable" ]; then
        echo "https://github.com/${REPO}/releases/latest/download"
        return 0
    fi

    # The newest *beta* tag matches the app's beta channel, and every stable ships after its
    # beta. Split the curl out of the pipeline so an API failure is reported as one instead of
    # looking like "no beta release".
    api="https://api.github.com/repos/${REPO}/releases?per_page=20"
    json=$(curl -fsSL "$api" 2>/dev/null) \
        || die "could not reach the GitHub API (offline or rate limited). Retry later, or pass --version X."
    tag=$(printf '%s\n' "$json" \
        | sed -n 's/^[[:space:]]*"tag_name":[[:space:]]*"\([^"]*beta[^"]*\)".*/\1/p' \
        | head -n 1)
    [ -n "$tag" ] || die "could not find a beta release. Try --channel stable."
    echo "https://github.com/${REPO}/releases/download/${tag}"
}

verify_download() {
    work="$1"
    asset="$2"

    [ -f "$work/$asset" ] || die "download missing: $asset"
    [ -f "$work/SHA256SUMS" ] || die "SHA256SUMS was not downloaded"
    [ -f "$work/SHA256SUMS.asc" ] || die "SHA256SUMS.asc was not downloaded"

    gpg_home="$work/gnupg"
    mkdir -p "$gpg_home"
    chmod 700 "$gpg_home"
    export GNUPGHOME="$gpg_home"

    curl -fsSL "$KEY_URL" -o "$work/release-key.asc" || die "could not download the signing key"
    gpg --batch --quiet --import "$work/release-key.asc" 2>/dev/null || die "could not import the signing key"

    actual=$(gpg --batch --with-colons --fingerprint 2>/dev/null \
        | sed -n 's/^fpr:::::::::\(.*\):$/\1/p' | head -n 1)
    [ "$actual" = "$KEY_FINGERPRINT" ] || die "signing key fingerprint mismatch: $actual"

    # The embedded fingerprint is not enough: the signature must come from that key, or a
    # substituted SHA256SUMS.asc signed by any other key would verify.
    status=$(gpg --batch --status-fd 1 --verify "$work/SHA256SUMS.asc" "$work/SHA256SUMS" 2>/dev/null) \
        || die "SHA256SUMS signature verification failed"
    printf '%s\n' "$status" | grep -q "^\[GNUPG:\] VALIDSIG .* ${KEY_FINGERPRINT}\$" \
        || die "SHA256SUMS was not signed by the Titanium release key"

    line=$(grep " ${asset}\$" "$work/SHA256SUMS" || true)
    [ -n "$line" ] || die "$asset is not listed in SHA256SUMS"

    ( cd "$work" && printf '%s\n' "$line" | sha256sum -c - >/dev/null 2>&1 ) \
        || die "SHA256 mismatch for $asset"

    # GnuPG 2.4 leaves an agent and keyboxd running against the temp home; stop them before
    # the folder is deleted, or the daemon holds it open.
    gpgconf --homedir "$gpg_home" --kill all >/dev/null 2>&1 || true
    unset GNUPGHOME
}

extract_payload() {
    work="$1"
    asset="$2"
    if [ "$PRODUCT" = "cli" ]; then
        payload="$work/payload"
        mkdir -p "$payload"
        if command -v unzip >/dev/null 2>&1; then
            unzip -q "$work/$asset" -d "$payload" || die "could not extract $asset"
        else
            python3 -m zipfile -e "$work/$asset" "$payload" || die "could not extract $asset"
        fi
        [ -f "$payload/titanium" ] || die "unexpected CLI zip layout"
        echo "$payload"
        return 0
    fi
    chmod +x "$work/$asset"
    ( cd "$work" && "./$asset" --appimage-extract >/dev/null 2>&1 ) \
        || die "could not extract $asset"
    [ -d "$work/squashfs-root/usr/bin" ] || die "unexpected AppImage layout"
    echo "$work/squashfs-root"
}

install_icons() {
    root="$1"
    src="$root/usr/share/icons/hicolor"
    [ -d "$src" ] || return 0
    dest="$HOME/.local/share/icons/hicolor"
    for size_dir in "$src"/*/apps; do
        [ -d "$size_dir" ] || continue
        size_name=$(basename "$(dirname "$size_dir")")
        mkdir -p "$dest/$size_name/apps"
        cp -f "$size_dir/titanium-inspector."* "$dest/$size_name/apps/" 2>/dev/null || true
    done
    if command -v gtk-update-icon-cache >/dev/null 2>&1; then
        gtk-update-icon-cache -f -t "$dest" >/dev/null 2>&1 || true
    fi
}

write_desktop_entry() {
    exe="$1"
    apps="$HOME/.local/share/applications"
    mkdir -p "$apps"
    entry="$apps/titanium-inspector.desktop"
    cat > "$entry" <<EOF
[Desktop Entry]
Type=Application
Name=Titanium Inspector
Comment=Desktop MITM traffic debugger
Exec="$exe"
TryExec=$exe
Icon=titanium-inspector
Terminal=false
Categories=Development;
StartupWMClass=TitaniumInspector
EOF
    chmod 644 "$entry"
    if command -v update-desktop-database >/dev/null 2>&1; then
        update-desktop-database "$apps" >/dev/null 2>&1 || true
    fi
}

package_install_present() {
    # TITANIUM_IGNORE_PACKAGE_INSTALL=1 lets the smoke test exercise the launcher path on a
    # machine that also has the deb/rpm installed (the default flow defers to the package).
    if [ "${TITANIUM_IGNORE_PACKAGE_INSTALL:-}" = "1" ]; then
        return 1
    fi
    [ -x /opt/titanium-inspector/TitaniumInspector ]
}

install_inspector() {
    root="$1"
    app_dir="$HOME/.local/share/TitaniumInspector"

    mkdir -p "$app_dir"
    find "$app_dir" -mindepth 1 -maxdepth 1 ! -name session-cache -exec rm -rf {} + 2>/dev/null || true
    cp -a "$root/usr/bin/." "$app_dir/"
    chmod +x "$app_dir/TitaniumInspector" 2>/dev/null || true

    install_icons "$root"

    if package_install_present; then
        say "A packaged Titanium Inspector is already installed at /opt/titanium-inspector."
        say "Left the app menu entry and PATH link alone so the package keeps ownership."
        say "Run it with: /opt/titanium-inspector/TitaniumInspector"
        return 0
    fi

    mkdir -p "$HOME/.local/bin"
    cat > "$HOME/.local/bin/titanium-inspector" <<EOF
#!/bin/sh
exec "$app_dir/TitaniumInspector" "\$@"
EOF
    chmod +x "$HOME/.local/bin/titanium-inspector"

    write_desktop_entry "$app_dir/TitaniumInspector"

    # Dead-app proxy cleanup: without this a crashed Inspector leaves browsers pointed at a
    # loopback port nothing is listening on. Mirrors tools/packaging/linux/install.sh.
    clear_bin="$app_dir/titanium-inspector-clear"
    if [ -x "$clear_bin" ] || [ -f "$clear_bin" ]; then
        chmod +x "$clear_bin" 2>/dev/null || true
        mkdir -p "$HOME/.config/autostart"
        cat > "$HOME/.config/autostart/titanium-inspector-clear-proxy.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Titanium Inspector proxy cleanup
Comment=Drop leftover loopback proxy settings when Inspector is not running
Exec=$clear_bin
NoDisplay=true
Terminal=false
X-GNOME-Autostart-enabled=true
X-GNOME-Autostart-Phase=Initialization
EOF
        chmod 644 "$HOME/.config/autostart/titanium-inspector-clear-proxy.desktop"
    fi
}

install_cli() {
    root="$1"
    cli_dir="$HOME/.local/lib/titanium-cli"
    mkdir -p "$cli_dir"
    find "$cli_dir" -mindepth 1 -maxdepth 1 -exec rm -rf {} + 2>/dev/null || true
    cp -a "$root/." "$cli_dir/"
    chmod +x "$cli_dir/titanium" 2>/dev/null || true

    mkdir -p "$HOME/.local/bin"
    ln -sfn "$cli_dir/titanium" "$HOME/.local/bin/titanium"
    if [ -f "$cli_dir/twp" ]; then
        chmod +x "$cli_dir/twp" 2>/dev/null || true
        ln -sfn "$cli_dir/twp" "$HOME/.local/bin/twp"
    fi
}

path_hint() {
    case ":${PATH}:" in
        *:"$HOME/.local/bin":*) return 0 ;;
    esac
    say ""
    say "$HOME/.local/bin is not on your PATH. Add this to your shell profile:"
    say "  export PATH=\"\$HOME/.local/bin:\$PATH\""
}

fetch_release() {
    base="$1"
    asset="$2"
    WORK=$(mktemp -d "${TMPDIR:-/tmp}/ti-install.XXXXXX")
    # Set the trap right after the folder exists: a failed download or verification used to
    # leave the temp folder and its GnuPG home behind.
    trap 'rm -rf "$WORK"' EXIT
    trap 'rm -rf "$WORK"; exit 130' INT TERM
    say "Downloading $asset ..."
    curl -fL --progress-bar "$base/$asset" -o "$WORK/$asset" || die "download failed: $base/$asset"
    curl -fsSL "$base/SHA256SUMS" -o "$WORK/SHA256SUMS" || die "could not download SHA256SUMS"
    curl -fsSL "$base/SHA256SUMS.asc" -o "$WORK/SHA256SUMS.asc" || die "could not download SHA256SUMS.asc"
    verify_download "$WORK" "$asset"
}

remove_dir_contents_except() {
    # $1 = directory, $2 = name to keep
    dir="$1"
    keep="$2"
    [ -d "$dir" ] || return 0
    find "$dir" -mindepth 1 -maxdepth 1 ! -name "$keep" -exec rm -rf {} + 2>/dev/null || true
}

untrust_root_ca() {
    # Best effort: the app binary may be missing or unable to start (for example a broken
    # runtime), and the CA must not stay trusted after the app is gone.
    command -v certutil >/dev/null 2>&1 || return 0
    db="$HOME/.pki/nssdb"
    [ -d "$db" ] || return 0
    # The same certificate can sit under several nicknames, so delete until nothing remains.
    i=0
    while [ "$i" -lt 4 ]; do
        certutil -D -d "sql:$db" -n "Titanium Root Certificate Authority" >/dev/null 2>&1 || break
        i=$((i + 1))
    done
}

clear_loopback_proxy() {
    # Only touch a manual proxy that points at the local port Inspector binds.
    command -v gsettings >/dev/null 2>&1 || return 0
    mode=$(gsettings get org.gnome.system.proxy mode 2>/dev/null | tr -d "'\"" || true)
    host=$(gsettings get org.gnome.system.proxy.http host 2>/dev/null | tr -d "'\"" || true)
    [ "$mode" = "manual" ] || return 0
    case "$host" in
        # An unset host is NOT ours: clearing then would wipe an unrelated manual proxy.
        127.0.0.1|localhost|::1)
            gsettings set org.gnome.system.proxy mode none >/dev/null 2>&1 || true
            gsettings set org.gnome.system.proxy.http enabled false >/dev/null 2>&1 || true
            ;;
    esac
}

do_uninstall() {
    if [ "$PRODUCT" = "cli" ]; then
        rm -f "$HOME/.local/bin/titanium" "$HOME/.local/bin/twp"
        rm -rf "$HOME/.local/lib/titanium-cli"
        say "Removed the Titanium CLI from $HOME/.local/lib/titanium-cli"
        say "Settings and Plus files in $HOME/.local/share/TitaniumCli were kept."
        return 0
    fi

    app_dir="$HOME/.local/share/TitaniumInspector"
    if [ ! -d "$app_dir" ]; then
        err "No installed Inspector found at $app_dir"
        return 1
    fi

    exe="$app_dir/TitaniumInspector"
    if [ -x "$exe" ] && "$exe" --uninstall; then
        return 0
    fi

    # The binary could not run (missing runtime, corrupt payload). Clean up anyway rather
    # than leaving a trusted root CA and dead launchers behind.
    say "The installed binary could not run; removing its files directly."
    clear_loopback_proxy
    untrust_root_ca
    rm -f "$HOME/.local/bin/titanium-inspector"
    rm -f "$HOME/.local/share/applications/titanium-inspector.desktop"
    rm -f "$HOME/.local/share/applications/TitaniumInspector.desktop"
    rm -f "$HOME/.config/autostart/titanium-inspector-clear-proxy.desktop"
    for size in 16x16 32x32 48x48 128x128 256x256 512x512; do
        rm -f "$HOME/.local/share/icons/hicolor/$size/apps/titanium-inspector.png"
    done
    remove_dir_contents_except "$app_dir" session-cache
    say "Removed $app_dir (captured sessions kept in session-cache)."
}

main() {
    while [ $# -gt 0 ]; do
        case "$1" in
            inspector|cli) PRODUCT="$1" ;;
            --channel) shift; [ $# -gt 0 ] || die "--channel needs a value"; CHANNEL="$1" ;;
            --channel=*) CHANNEL="${1#*=}" ;;
            --version) shift; [ $# -gt 0 ] || die "--version needs a value"; VERSION="$1" ;;
            --version=*) VERSION="${1#*=}" ;;
            --from-file) shift; [ $# -gt 0 ] || die "--from-file needs a path"; FROM_FILE="$1" ;;
            --from-file=*) FROM_FILE="${1#*=}" ;;
            --uninstall) UNINSTALL=1 ;;
            -h|--help) usage; return 0 ;;
            *) die "unknown argument: $1 (try --help)" ;;
        esac
        shift
    done

    case "$CHANNEL" in
        stable|beta) ;;
        *) die "unknown channel: $CHANNEL (use stable or beta)" ;;
    esac

    if [ "$PRODUCT" != "inspector" ] && [ "$PRODUCT" != "cli" ]; then
        die "unknown product: $PRODUCT"
    fi

    if [ "$(id -u)" = "0" ] && [ -z "${TITANIUM_ALLOW_ROOT_INSTALL:-}" ]; then
        die "Do not run this installer as root. It installs into your home folder. For a system-wide install use the .deb or .rpm package."
    fi

    if [ "$UNINSTALL" = "1" ]; then
        do_uninstall
        return $?
    fi

    require_tools

    if [ -n "$FROM_FILE" ]; then
        [ -f "$FROM_FILE" ] || die "no such file: $FROM_FILE"
        WORK=$(mktemp -d "${TMPDIR:-/tmp}/ti-install.XXXXXX")
        # An INT/TERM trap that does not exit lets the script carry on after Ctrl+C.
        trap 'rm -rf "$WORK"' EXIT
        trap 'rm -rf "$WORK"; exit 130' INT TERM
        cp -f "$FROM_FILE" "$WORK/$(basename "$FROM_FILE")"
        asset=$(basename "$FROM_FILE")
        say "Installing from $FROM_FILE (checksum and signature verification skipped)"
    else
        require_glibc
        rid=$(detect_arch)
        asset=$(asset_name "$rid" "$PRODUCT")
        base=$(resolve_base_url)
        # fetch_release installs the cleanup trap itself, as soon as its temp folder exists.
        fetch_release "$base" "$asset"
    fi

    root=$(extract_payload "$WORK" "$asset")

    if [ "$PRODUCT" = "cli" ]; then
        install_cli "$root"
        say ""
        say "Installed the Titanium CLI to $HOME/.local/lib/titanium-cli"
        if [ -x "$HOME/.local/bin/titanium" ]; then
            ver=$("$HOME/.local/bin/titanium" version 2>/dev/null | head -n 1 || true)
            [ -n "$ver" ] && say "Version: $ver"
        fi
        path_hint
        say ""
        say "Uninstall with: curl -fsSL $SITE/install.sh | sh -s -- cli --uninstall"
    else
        install_inspector "$root"
        say ""
        if package_install_present; then
            say "The packaged version at /opt/titanium-inspector is the one on your app menu."
            say "This installer did not add a second launcher."
        else
            say "Installed Titanium Inspector to $HOME/.local/share/TitaniumInspector"
            say "Open it from your app menu (search for Titanium Inspector)."
            path_hint
        fi
        say ""
        say "Uninstall with: curl -fsSL $SITE/install.sh | sh -s -- --uninstall"
    fi
}

main "$@"
