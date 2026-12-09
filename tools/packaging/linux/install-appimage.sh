#!/usr/bin/env bash
# Install a downloaded Titanium Inspector AppImage into the user's home folder.
#
# This is a thin wrapper over the published installer so there is one code path. The
# installer lives at website/public/install.sh and is served at
# https://titaniumproxy.com/install.sh.
#
# Usage: ./install-appimage.sh /path/to/TitaniumInspector-*.AppImage
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
INSTALLER="${HERE}/../../../website/public/install.sh"

if [[ "${1:-}" == "--cli" ]]; then
  echo "error: the CLI no longer ships an AppImage." >&2
  echo "       Install it with: curl -fsSL https://titaniumproxy.com/install.sh | sh -s -- cli" >&2
  echo "       Or use the .deb, .rpm, or portable zip." >&2
  exit 1
fi

APPIMAGE="${1:-}"
if [[ -z "${APPIMAGE}" || ! -f "${APPIMAGE}" ]]; then
  echo "usage: $0 /path/to/TitaniumInspector-*.AppImage" >&2
  exit 1
fi

if [[ ! -f "${INSTALLER}" ]]; then
  echo "error: installer not found at ${INSTALLER}" >&2
  echo "       This wrapper ships in the repository; use the published one-line installer instead:" >&2
  echo "       curl -fsSL https://titaniumproxy.com/install.sh | sh" >&2
  exit 1
fi

APPIMAGE="$(cd "$(dirname "${APPIMAGE}")" && pwd)/$(basename "${APPIMAGE}")"
chmod +x "${APPIMAGE}"

# Arguments after the path are forwarded; the path itself is consumed above.
shift
exec sh "${INSTALLER}" inspector --from-file "${APPIMAGE}" "$@"
