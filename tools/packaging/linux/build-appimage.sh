#!/usr/bin/env bash
# Wrap a self-contained publish directory as an AppImage (glibc linux-x64 / linux-arm64).
# Runs on x86_64 GHA runners for both target arches: download host appimagetool, set ARCH=target.
set -euo pipefail

PRODUCT="${1:?cli|inspector}"
PAYLOAD_DIR="${2:?payload dir}"
OUT_APPIMAGE="${3:?output .AppImage path}"
VERSION="${4:-0.0.0}"
ARCH_HINT="${5:-x86_64}" # target arch: x86_64 | aarch64

# Resolve output path BEFORE any cd into temp dirs (relative paths must stay in caller CWD).
CALLER_PWD="$(pwd)"
if [[ "${OUT_APPIMAGE}" != /* ]]; then
  OUT_ABS="${CALLER_PWD}/${OUT_APPIMAGE}"
else
  OUT_ABS="${OUT_APPIMAGE}"
fi
OUT_DIR="$(dirname "${OUT_ABS}")"
OUT_LEAF="$(basename "${OUT_ABS}")"
mkdir -p "${OUT_DIR}"

PAYLOAD_DIR="$(cd "${PAYLOAD_DIR}" && pwd)"
ROOT="$(cd "$(dirname "$0")/../../.." && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "${WORK}"' EXIT

case "${PRODUCT}" in
  cli)
    EXE_NAME="titanium"
    DESKTOP_NAME="Titanium CLI"
    ICON_ID="titanium-cli"
    ICON_ICO="${ROOT}/src/Titanium.Cli/Assets/app.ico"
    ;;
  inspector)
    EXE_NAME="TitaniumInspector"
    DESKTOP_NAME="Titanium Inspector"
    ICON_ID="titanium-inspector"
    ICON_ICO="${ROOT}/src/Titanium.Inspector/Assets/app.ico"
    ;;
  *)
    echo "error: product must be cli or inspector" >&2
    exit 1
    ;;
esac

if [[ ! -f "${PAYLOAD_DIR}/${EXE_NAME}" && ! -f "${PAYLOAD_DIR}/${EXE_NAME}.exe" ]]; then
  echo "error: ${EXE_NAME} missing under ${PAYLOAD_DIR}" >&2
  exit 1
fi

APPDIR="${WORK}/AppDir"
mkdir -p "${APPDIR}/usr/bin" "${APPDIR}/usr/share/applications" "${APPDIR}/usr/share/icons/hicolor/256x256/apps"

rsync -a "${PAYLOAD_DIR}/" "${APPDIR}/usr/bin/"
chmod +x "${APPDIR}/usr/bin/${EXE_NAME}" 2>/dev/null || true

cat > "${APPDIR}/AppRun" <<EOF
#!/bin/sh
HERE="\$(dirname "\$(readlink -f "\$0")")"
exec "\${HERE}/usr/bin/${EXE_NAME}" "\$@"
EOF
chmod +x "${APPDIR}/AppRun"

# One main category only (appimagetool warns on multiple)
{
  cat <<EOF
[Desktop Entry]
Type=Application
Name=${DESKTOP_NAME}
Exec=${EXE_NAME}
Icon=${ICON_ID}
Categories=Development;
EOF
  # Match the WM_CLASS the Avalonia window presents so the dock shows the bundled
  # icon instead of a generic gear when the app runs from the AppImage. A terminal
  # command has no window, so it gets no StartupWMClass.
  if [[ "${PRODUCT}" = "inspector" ]]; then
    echo 'StartupWMClass=TitaniumInspector'
  fi
  echo "Terminal=$([ "${PRODUCT}" = "cli" ] && echo true || echo false)"
} > "${APPDIR}/usr/share/applications/${ICON_ID}.desktop"
cp "${APPDIR}/usr/share/applications/${ICON_ID}.desktop" "${APPDIR}/${ICON_ID}.desktop"

ICON_PNG="${APPDIR}/usr/share/icons/hicolor/256x256/apps/${ICON_ID}.png"
# shellcheck source=../desktop-icons.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/desktop-icons.sh"
install_hicolor_icons "${APPDIR}/usr/share/icons/hicolor" "${ICON_ID}" \
  "${PAYLOAD_DIR}/app.ico" "${ICON_ICO}" || true
# appimagetool requires the icon named in the desktop file to exist
if [[ ! -f "${ICON_PNG}" ]]; then
  if command -v convert >/dev/null 2>&1; then
    convert -size 256x256 xc:'#2563eb' -fill white -gravity center \
      -pointsize 48 -annotate 0 'T' "${ICON_PNG}"
  else
    # Minimal valid 1x1 PNG
    printf '\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR\x00\x00\x00\x01\x00\x00\x00\x01\x08\x02\x00\x00\x00\x90wS\xde\x00\x00\x00\x0cIDATx\x9cc\xf8\x0f\x00\x00\x01\x01\x00\x05\x18\xd8N\x00\x00\x00\x00IEND\xaeB`\x82' \
      > "${ICON_PNG}"
  fi
fi
cp -f "${ICON_PNG}" "${APPDIR}/${ICON_ID}.png"
cp -f "${ICON_PNG}" "${APPDIR}/.DirIcon"

# AppStream metadata so a software centre that indexes AppImages lists the app
# with its name, icon and screenshot instead of a bare executable. appimagetool
# validates this file when it is present, so keep it valid.
METAINFO="${ROOT}/tools/packaging/linux/${ICON_ID}.metainfo.xml"
if [[ -f "${METAINFO}" ]]; then
  mkdir -p "${APPDIR}/usr/share/metainfo"
  cp -f "${METAINFO}" "${APPDIR}/usr/share/metainfo/"
fi

HOST_ARCH="$(uname -m)"
case "${HOST_ARCH}" in
  x86_64|amd64) TOOL_ARCH=x86_64 ;;
  aarch64|arm64) TOOL_ARCH=aarch64 ;;
  *) TOOL_ARCH=x86_64 ;;
esac

# Pinned appimagetool. The "continuous" tag is a moving target, which makes a release
# unreproducible and is a supply-chain risk, so pin the version and verify the digest.
APPIMAGETOOL_VERSION="1.9.1"
case "${TOOL_ARCH}" in
  x86_64) APPIMAGETOOL_SHA256="ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0" ;;
  aarch64) APPIMAGETOOL_SHA256="f0837e7448a0c1e4e650a93bb3e85802546e60654ef287576f46c71c126a9158" ;;
  *) echo "error: no pinned appimagetool digest for ${TOOL_ARCH}" >&2; exit 1 ;;
esac

TOOL_URL="https://github.com/AppImage/appimagetool/releases/download/${APPIMAGETOOL_VERSION}/appimagetool-${TOOL_ARCH}.AppImage"
TOOL_IMG="${WORK}/appimagetool.AppImage"

# Pinned type 2 runtime. appimagetool otherwise embeds the runtime from its own release, which
# couples the produced AppImage to the tool build; pinning keeps the runtime reproducible and
# auditable. A hash change here means someone replaced the upstream asset: update the pin
# deliberately after reviewing the diff, never to make a build pass.
#
# The runtime is the AppImage's own entry point, so it must match the TARGET arch, not the
# build host. This script is documented to run on an x86_64 runner for both arches, and the
# release jobs do exactly that, so selecting by TOOL_ARCH (the host) produced arm64 images
# carrying an x86_64 runtime: they built fine and failed at run time with
# "./foo.AppImage: cannot execute binary file: Exec format error" (exit 126).
TYPE2_RUNTIME_VERSION="20251108"
case "${ARCH_HINT}" in
  x86_64|amd64) TYPE2_RUNTIME_ARCH=x86_64 ;;
  aarch64|arm64) TYPE2_RUNTIME_ARCH=aarch64 ;;
  *) echo "error: no pinned type2 runtime digest for target arch ${ARCH_HINT}" >&2; exit 1 ;;
esac
case "${TYPE2_RUNTIME_ARCH}" in
  x86_64) TYPE2_RUNTIME_SHA256="2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d" ;;
  aarch64) TYPE2_RUNTIME_SHA256="00cbdfcf917cc6c0ff6d3347d59e0ca1f7f45a6df1a428a0d6d8a78664d87444" ;;
  *) echo "error: no pinned type2 runtime digest for ${TYPE2_RUNTIME_ARCH}" >&2; exit 1 ;;
esac
# appimagetool still runs on the host (TOOL_ARCH); only the embedded runtime follows the target.
RUNTIME_URL="https://github.com/AppImage/type2-runtime/releases/download/${TYPE2_RUNTIME_VERSION}/runtime-${TYPE2_RUNTIME_ARCH}"
RUNTIME_FILE="${WORK}/runtime-${TYPE2_RUNTIME_ARCH}"
echo "Fetching type2 runtime ${TYPE2_RUNTIME_VERSION} (${TYPE2_RUNTIME_ARCH})"
curl -fsSL "${RUNTIME_URL}" -o "${RUNTIME_FILE}"
ACTUAL_RUNTIME_SHA256="$(sha256sum "${RUNTIME_FILE}" | awk '{print $1}')"
if [[ "${ACTUAL_RUNTIME_SHA256}" != "${TYPE2_RUNTIME_SHA256}" ]]; then
  echo "error: type2 runtime checksum mismatch" >&2
  echo "  expected ${TYPE2_RUNTIME_SHA256}" >&2
  echo "  actual   ${ACTUAL_RUNTIME_SHA256}" >&2
  rm -f "${RUNTIME_FILE}"
  exit 1
fi

echo "Fetching appimagetool ${APPIMAGETOOL_VERSION} (${TOOL_ARCH}) for target ARCH=${ARCH_HINT}"
echo "Output: ${OUT_ABS}"
curl -fsSL "${TOOL_URL}" -o "${TOOL_IMG}"
ACTUAL_SHA256="$(sha256sum "${TOOL_IMG}" | awk '{print $1}')"
if [[ "${ACTUAL_SHA256}" != "${APPIMAGETOOL_SHA256}" ]]; then
  echo "error: appimagetool checksum mismatch" >&2
  echo "  expected ${APPIMAGETOOL_SHA256}" >&2
  echo "  actual   ${ACTUAL_SHA256}" >&2
  rm -f "${TOOL_IMG}"
  exit 1
fi
chmod +x "${TOOL_IMG}"

cd "${WORK}"
export APPIMAGE_EXTRACT_AND_RUN=1
"${TOOL_IMG}" --appimage-extract >/dev/null
if [[ -x "${WORK}/squashfs-root/AppRun" ]]; then
  TOOL="${WORK}/squashfs-root/AppRun"
elif [[ -x "${WORK}/squashfs-root/usr/bin/appimagetool" ]]; then
  TOOL="${WORK}/squashfs-root/usr/bin/appimagetool"
else
  echo "error: failed to extract appimagetool" >&2
  find "${WORK}/squashfs-root" -maxdepth 3 -type f 2>/dev/null | head >&2 || true
  exit 1
fi

export ARCH="${ARCH_HINT}"
export VERSION
cd "${WORK}"
"${TOOL}" --runtime-file "${RUNTIME_FILE}" "${APPDIR}" "${OUT_ABS}"

test -f "${OUT_ABS}"
chmod +x "${OUT_ABS}"
echo "Built ${OUT_ABS} ($(du -h "${OUT_ABS}" | awk '{print $1}'))"
