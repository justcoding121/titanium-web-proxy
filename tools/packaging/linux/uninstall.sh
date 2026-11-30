#!/usr/bin/env bash
# Remove a user-local Titanium Inspector install created by install.sh.
set -euo pipefail

PREFIX="${PREFIX:-${HOME}/.local}"
APP_DIR="${PREFIX}/share/TitaniumInspector"
BIN_DIR="${PREFIX}/bin"
APPS_DIR="${PREFIX}/share/applications"
HICOLOR_ROOT="${PREFIX}/share/icons/hicolor"
ICON_ID="titanium-inspector"

echo "Removing Titanium Inspector from ${PREFIX} ..."
if [[ -x "${APP_DIR}/TitaniumInspector" ]]; then
  # Also untrusts the root CA and drops the launchers, which the file list below covers too.
  "${APP_DIR}/TitaniumInspector" --uninstall || true
fi
rm -f "${BIN_DIR}/titanium-inspector"
rm -f "${APPS_DIR}/TitaniumInspector.desktop"
rm -f "${APPS_DIR}/titanium-inspector.desktop"
rm -f "${HOME}/.config/autostart/titanium-inspector-clear-proxy.desktop"
for size in 16 32 48 128 256 512; do
  rm -f "${HICOLOR_ROOT}/${size}x${size}/apps/${ICON_ID}.png"
done
rm -f "${HICOLOR_ROOT}/256x256/apps/${ICON_ID}.ico"
# Remove the payload but keep captured sessions; deleting them is the user's call.
if [[ -d "${APP_DIR}" ]]; then
  find "${APP_DIR}" -mindepth 1 -maxdepth 1 ! -name session-cache -exec rm -rf {} +
  if [[ -d "${APP_DIR}/session-cache" ]]; then
    echo "Kept captured sessions in ${APP_DIR}/session-cache"
    echo "  Delete that folder to reclaim the space."
  fi
  rmdir "${APP_DIR}" 2>/dev/null || true
fi

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database "${APPS_DIR}" >/dev/null 2>&1 || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1 && [[ -d "${HICOLOR_ROOT}" ]]; then
  gtk-update-icon-cache -f -t "${HICOLOR_ROOT}" >/dev/null 2>&1 || true
fi

echo "Uninstalled Titanium Inspector."
