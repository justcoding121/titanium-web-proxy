#!/bin/sh
# Smoke test for website/public/install.sh.
# Installs from a local package into a throwaway HOME and checks the result.
#
# Usage: installer-script.sh <package (.AppImage for inspector, .zip for cli)> [inspector|cli]
set -eu

img="${1:?path to a built package}"
product="${2:-inspector}"
script="$(cd "$(dirname "$0")/../../.." && pwd)/website/public/install.sh"

[ -f "$script" ] || { echo "ASSERT: install.sh missing" >&2; exit 1; }
[ -f "$img" ] || { echo "ASSERT: package missing: $img" >&2; exit 1; }

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT INT TERM
export HOME="$tmp/home"
mkdir -p "$HOME"

# The script refuses a root shell; the CI runner is not root, but be explicit.
if [ "$(id -u)" = "0" ]; then
  export TITANIUM_ALLOW_ROOT_INSTALL=1
fi

# Exercise the launcher path even when this host also has the deb/rpm installed;
# otherwise the installer defers to the package and the assertions below test nothing.
export TITANIUM_IGNORE_PACKAGE_INSTALL=1

echo "Installing $product from $(basename "$img") into $HOME"
if [ "$product" = "cli" ]; then
  sh "$script" cli --from-file "$img" >"$tmp/log" 2>&1 || { cat "$tmp/log" >&2; exit 1; }
else
  sh "$script" --from-file "$img" >"$tmp/log" 2>&1 || { cat "$tmp/log" >&2; exit 1; }
fi

if [ "$product" = "cli" ]; then
  [ -x "$HOME/.local/lib/titanium-cli/titanium" ] || { echo "ASSERT: CLI payload missing" >&2; exit 1; }
  [ -L "$HOME/.local/bin/titanium" ] || { echo "ASSERT: titanium symlink missing" >&2; exit 1; }
  if [ -f "$HOME/.local/lib/titanium-cli/twp" ]; then
    [ -L "$HOME/.local/bin/twp" ] || { echo "ASSERT: twp symlink missing" >&2; exit 1; }
  fi
  # The identity/Plus directory must not be used as the payload directory.
  if [ -d "$HOME/.local/share/TitaniumCli/titanium" ]; then
    echo "ASSERT: CLI payload was written into the identity directory" >&2
    exit 1
  fi
  sh "$script" cli --uninstall >/dev/null 2>&1 || true
  [ ! -e "$HOME/.local/lib/titanium-cli" ] || { echo "ASSERT: CLI uninstall left the payload" >&2; exit 1; }
  [ ! -e "$HOME/.local/bin/titanium" ] || { echo "ASSERT: CLI uninstall left the titanium symlink" >&2; exit 1; }
  [ ! -e "$HOME/.local/bin/twp" ] || { echo "ASSERT: CLI uninstall left the twp symlink" >&2; exit 1; }
  echo "installer cli ok"
  exit 0
fi

entry="$HOME/.local/share/applications/titanium-inspector.desktop"
[ -f "$entry" ] || { echo "ASSERT: desktop entry missing" >&2; exit 1; }
if command -v desktop-file-validate >/dev/null 2>&1; then
  desktop-file-validate "$entry" || { echo "ASSERT: desktop entry is invalid" >&2; exit 1; }
fi
[ -x "$HOME/.local/share/TitaniumInspector/TitaniumInspector" ] || {
  echo "ASSERT: payload missing" >&2; exit 1; }
[ -x "$HOME/.local/bin/titanium-inspector" ] || { echo "ASSERT: wrapper missing" >&2; exit 1; }

# Captured sessions from an older build must survive a reinstall.
cache="$HOME/.local/share/TitaniumInspector/session-cache/20260101-000000-000"
mkdir -p "$cache"
echo captured > "$cache/1.har"
sh "$script" --from-file "$img" >/dev/null 2>&1 || { echo "ASSERT: reinstall failed" >&2; exit 1; }
[ -f "$cache/1.har" ] || { echo "ASSERT: reinstall deleted captured sessions" >&2; exit 1; }

# A crashed Inspector must not leave browsers pointed at a dead loopback port, so the
# installer adds an XDG autostart cleanup entry when the payload ships the helper.
autostart="$HOME/.config/autostart/titanium-inspector-clear-proxy.desktop"
if [ -f "$HOME/.local/share/TitaniumInspector/titanium-inspector-clear" ]; then
  [ -f "$autostart" ] || { echo "ASSERT: autostart clear-proxy entry missing" >&2; exit 1; }
fi

sh "$script" --uninstall >/dev/null 2>&1 || true
[ ! -e "$HOME/.local/bin/titanium-inspector" ] || { echo "ASSERT: uninstall left the wrapper" >&2; exit 1; }
[ ! -e "$entry" ] || { echo "ASSERT: uninstall left the desktop entry" >&2; exit 1; }
[ ! -e "$autostart" ] || { echo "ASSERT: uninstall left the autostart entry" >&2; exit 1; }
[ -f "$cache/1.har" ] || { echo "ASSERT: uninstall deleted captured sessions" >&2; exit 1; }

echo "installer inspector ok"
