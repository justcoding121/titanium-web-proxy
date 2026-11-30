#!/usr/bin/env bash
# Install a downloaded Titanium Inspector (or CLI) AppImage into the user's home folder.
#
# This is a thin wrapper over the published installer so there is one code path. The
# installer lives at website/public/install.sh and is served at
# https://titaniumproxy.com/install.sh.
#
# Usage: ./install-appimage.sh /path/to/Titanium{Inspector,Cli}-*.AppImage
#        ./install-appimage.sh --cli /path/to/Titanium.Cli-*.AppImage
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
INSTALLER="${HERE}/../../../website/public/install.sh"

PRODUCT="inspector"
if [[ "${1:-}" == "--cli" ]]; then
  PRODUCT="cli"
  shift
fi

APPIMAGE="${1:-}"
if [[ -z "${APPIMAGE}" || ! -f "${APPIMAGE}" ]]; then
  echo "usage: $0 [--cli] /path/to/TitaniumInspector-*.AppImage" >&2
  exit 1
fi

if [[ ! -f "${INSTALLER}" ]]; then
  echo "error: installer not found at ${INSTALLER}" >&2
  echo "       This wrapper ships in the repository; use the published one-line installer instead:" >&2
  echo "       curl -fsSL https://titaniumproxy.com/install.sh | sh -s -- ${PRODUCT}" >&2
  exit 1
fi

APPIMAGE="$(cd "$(dirname "${APPIMAGE}")" && pwd)/$(basename "${APPIMAGE}")"
chmod +x "${APPIMAGE}"

# Arguments after the path are forwarded; the path itself is consumed above.
shift
exec sh "${INSTALLER}" "${PRODUCT}" --from-file "${APPIMAGE}" "$@"
