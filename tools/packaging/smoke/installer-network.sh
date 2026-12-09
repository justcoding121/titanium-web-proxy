#!/usr/bin/env bash
# Exercises the published one-line installer end to end: the signing key, the
# SHA256SUMS signature and the checksum are downloaded and verified, the payload
# installs, and a failed install leaves no temp folder behind.
#
# Usage:
#   installer-network.sh [version]          # default: a published beta
#   installer-network.sh --self-test
#
# Needs network access to github.com and a published release with every asset.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
script="$here/../../../website/public/install.sh"

[[ -f "$script" ]] || { echo "ASSERT: install.sh missing" >&2; exit 1; }

if [[ "${1:-}" == "--self-test" ]]; then
  sh -n "$script"
  bash -n "$script"
  echo "installer-network self-test ok"
  exit 0
fi

version="${1:-}"
if [[ -z "$version" ]]; then
  # The installer can only be exercised against a release that is already published. The
  # version under test is not published yet when this runs (the release is created after the
  # promotion PR merges), so a hardcoded "$version" made this leg unsatisfiable before its own
  # release existed. Use the newest published beta instead: the mechanics under test - key,
  # signed SHA256SUMS, checksum, payload layout, uninstall and failure cleanup - do not depend
  # on which release supplies the bytes.
  version="$(
    gh api "repos/${GITHUB_REPOSITORY:-justcoding121/titanium-web-proxy}/releases" \
      --jq '[.[] | select(.draft==false and .prerelease==true)][0].tag_name' 2>/dev/null || true
  )"
  version="${version#v}"
fi
version="${version:-8.0.10-beta}"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT INT TERM
export HOME="$work/home"
export TMPDIR="$work/tmp"
mkdir -p "$HOME" "$TMPDIR"

# The script refuses a root shell; CI containers may run as root.
if [[ "$(id -u)" == "0" ]]; then
  export TITANIUM_ALLOW_ROOT_INSTALL=1
fi
# Force the launcher path even where a deb/rpm is also installed.
export TITANIUM_IGNORE_PACKAGE_INSTALL=1

echo "Installing the CLI $version through the published installer into $HOME"
sh "$script" cli --version "$version"

"$HOME/.local/bin/titanium" version | grep -q "${version%%-*}" \
  || { echo "ASSERT: wrong CLI version after install" >&2; exit 1; }

sh "$script" cli --uninstall
[[ ! -e "$HOME/.local/lib/titanium-cli" ]] || { echo "ASSERT: uninstall left the payload" >&2; exit 1; }

# A version that does not exist must fail, and must not leave the temp folder or its
# GnuPG home behind (the trap used to be set only after the download returned).
if sh "$script" cli --version 0.0.0-missing >/dev/null 2>&1; then
  echo "ASSERT: a missing release installed something" >&2
  exit 1
fi
leftover="$(ls -A "$TMPDIR" 2>/dev/null || true)"
[[ -z "$leftover" ]] || { echo "ASSERT: failed install left $leftover in TMPDIR" >&2; exit 1; }

echo "installer-network ok"
