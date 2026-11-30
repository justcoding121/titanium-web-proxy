#!/usr/bin/env bash
# Install Titanium Inspector into a user-local prefix and register a desktop entry.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PREFIX="${PREFIX:-${HOME}/.local}"
APP_DIR="${PREFIX}/share/TitaniumInspector"
BIN_DIR="${PREFIX}/bin"
APPS_DIR="${PREFIX}/share/applications"
HICOLOR_ROOT="${PREFIX}/share/icons/hicolor"
DESKTOP_SRC="${SCRIPT_DIR}/TitaniumInspector.desktop.in"
EXE_NAME="TitaniumInspector"
ICON_ID="titanium-inspector"

if [[ ! -x "${SCRIPT_DIR}/${EXE_NAME}" && ! -f "${SCRIPT_DIR}/${EXE_NAME}" ]]; then
  echo "error: ${EXE_NAME} not found next to install.sh (extract the full zip first)" >&2
  exit 1
fi

if [[ ! -f "${DESKTOP_SRC}" ]]; then
  echo "error: missing ${DESKTOP_SRC}" >&2
  exit 1
fi

mkdir -p "${APP_DIR}" "${BIN_DIR}" "${APPS_DIR}" "${HICOLOR_ROOT}"

echo "Installing payload to ${APP_DIR} ..."
# Refresh the install dir, but keep captured sessions older builds stored inside it.
if [[ -d "${APP_DIR}" ]]; then
  find "${APP_DIR}" -mindepth 1 -maxdepth 1 ! -name session-cache -exec rm -rf {} +
else
  mkdir -p "${APP_DIR}"
fi
cp -a "${SCRIPT_DIR}/." "${APP_DIR}/"
chmod +x "${APP_DIR}/${EXE_NAME}" "${APP_DIR}/install.sh" "${APP_DIR}/uninstall.sh" 2>/dev/null || true

# Prefer shared helper when present (repo checkout or zip that ships desktop-icons.sh).
ICON_OK=0
if [[ -f "${SCRIPT_DIR}/desktop-icons.sh" ]]; then
  # shellcheck source=../desktop-icons.sh
  source "${SCRIPT_DIR}/desktop-icons.sh"
  PAYLOAD_DIR="${APP_DIR}" SCRIPT_DIR="${SCRIPT_DIR}" \
    install_hicolor_icons "${HICOLOR_ROOT}" "${ICON_ID}" "${APP_DIR}/app.ico" \
    && ICON_OK=1 || true
elif [[ -f "${SCRIPT_DIR}/../desktop-icons.sh" ]]; then
  # shellcheck source=../desktop-icons.sh
  source "${SCRIPT_DIR}/../desktop-icons.sh"
  PAYLOAD_DIR="${APP_DIR}" SCRIPT_DIR="${SCRIPT_DIR}" \
    install_hicolor_icons "${HICOLOR_ROOT}" "${ICON_ID}" "${APP_DIR}/app.ico" \
    && ICON_OK=1 || true
fi

if [[ "${ICON_OK}" -ne 1 ]]; then
  # Zip-local prebuilt PNGs (release) or ImageMagick fallback.
  for size in 16 32 48 128 256 512; do
    mkdir -p "${HICOLOR_ROOT}/${size}x${size}/apps"
    dest="${HICOLOR_ROOT}/${size}x${size}/apps/${ICON_ID}.png"
    if [[ -f "${SCRIPT_DIR}/${ICON_ID}-${size}.png" ]]; then
      cp -f "${SCRIPT_DIR}/${ICON_ID}-${size}.png" "${dest}"
    elif [[ -f "${SCRIPT_DIR}/${ICON_ID}.png" ]]; then
      cp -f "${SCRIPT_DIR}/${ICON_ID}.png" "${dest}"
    elif [[ -f "${APP_DIR}/app.ico" ]] && command -v convert >/dev/null 2>&1; then
      convert "${APP_DIR}/app.ico" -thumbnail "${size}x${size}" "${dest}" 2>/dev/null || true
    fi
  done
  if [[ ! -f "${HICOLOR_ROOT}/256x256/apps/${ICON_ID}.png" && -f "${APP_DIR}/app.ico" ]]; then
    mkdir -p "${HICOLOR_ROOT}/256x256/apps"
    if command -v convert >/dev/null 2>&1; then
      convert "${APP_DIR}/app.ico" -thumbnail 256x256 \
        "${HICOLOR_ROOT}/256x256/apps/${ICON_ID}.png" 2>/dev/null || true
    else
      cp -f "${APP_DIR}/app.ico" "${HICOLOR_ROOT}/256x256/apps/${ICON_ID}.ico"
    fi
  fi
fi

ICON_LINE="${ICON_ID}"
if [[ ! -f "${HICOLOR_ROOT}/256x256/apps/${ICON_ID}.png" ]]; then
  if [[ -f "${HICOLOR_ROOT}/256x256/apps/${ICON_ID}.ico" ]]; then
    ICON_LINE="${HICOLOR_ROOT}/256x256/apps/${ICON_ID}.ico"
  else
    ICON_LINE=""
  fi
fi

ln -sfn "${APP_DIR}/${EXE_NAME}" "${BIN_DIR}/titanium-inspector"

DESKTOP_OUT="${APPS_DIR}/TitaniumInspector.desktop"
EXEC_LINE="${APP_DIR}/${EXE_NAME}"
sed -e "s|@EXEC@|${EXEC_LINE}|g" -e "s|@ICON@|${ICON_LINE}|g" "${DESKTOP_SRC}" > "${DESKTOP_OUT}"
chmod 644 "${DESKTOP_OUT}"

# User XDG autostart for dead-app proxy cleanup (zip / AppImage / musl; no systemd required).
AUTOSTART_DIR="${HOME}/.config/autostart"
CLEAR_BIN="${APP_DIR}/titanium-inspector-clear"
if [[ -x "${CLEAR_BIN}" || -f "${CLEAR_BIN}" ]]; then
  chmod +x "${CLEAR_BIN}" 2>/dev/null || true
  mkdir -p "${AUTOSTART_DIR}"
  cat > "${AUTOSTART_DIR}/titanium-inspector-clear-proxy.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Titanium Inspector proxy cleanup
Comment=Drop leftover loopback proxy settings when Inspector is not running
Exec=${CLEAR_BIN}
NoDisplay=true
Terminal=false
X-GNOME-Autostart-enabled=true
X-GNOME-Autostart-Phase=Initialization
EOF
  chmod 644 "${AUTOSTART_DIR}/titanium-inspector-clear-proxy.desktop"
fi

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database "${APPS_DIR}" >/dev/null 2>&1 || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1 && [[ -d "${HICOLOR_ROOT}" ]]; then
  gtk-update-icon-cache -f -t "${HICOLOR_ROOT}" >/dev/null 2>&1 || true
fi

echo "Installed Titanium Inspector."
echo "  App dir:    ${APP_DIR}"
echo "  Launcher:   ${DESKTOP_OUT}"
echo "  PATH link:  ${BIN_DIR}/titanium-inspector"
echo "Uninstall with: ${APP_DIR}/uninstall.sh"
echo "  or: PREFIX=${PREFIX} ${SCRIPT_DIR}/uninstall.sh"
