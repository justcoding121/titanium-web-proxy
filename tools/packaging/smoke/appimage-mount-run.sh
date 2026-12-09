#!/usr/bin/env bash
# Run an Inspector AppImage through the real FUSE mount, the way a user starts it.
#
# Every other smoke test exports APPIMAGE_EXTRACT_AND_RUN=1, which bypasses FUSE
# entirely. This one deliberately does not, so a broken mount runtime or a missing
# fusermount is caught before a release ships.
#
# Usage: appimage-mount-run.sh <inspector.AppImage>
set -euo pipefail

img="${1:?inspector AppImage path}"
img="$(cd "$(dirname "$img")" && pwd)/$(basename "$img")"
[[ -f "$img" ]] || { echo "ASSERT: AppImage missing: $img" >&2; exit 1; }
chmod +x "$img"

if ! command -v fusermount3 >/dev/null 2>&1 && ! command -v fusermount >/dev/null 2>&1; then
  echo "ASSERT: no fusermount on this runner; the mount path cannot be tested" >&2
  echo "        install fuse3 (apt-get install fuse3) so this leg is meaningful" >&2
  exit 1
fi

# Confirm the guard: this must NOT be set, or the test is meaningless.
if [[ -n "${APPIMAGE_EXTRACT_AND_RUN:-}" ]]; then
  echo "ASSERT: APPIMAGE_EXTRACT_AND_RUN is set; refusing to run a test that would bypass FUSE" >&2
  exit 1
fi

work="$(mktemp -d)"
log="${work}/run.log"
pid=""
cleanup() {
  if [[ -n "$pid" ]]; then
    # setsid puts the image and its children in one process group; kill the group so the
    # mount and the app both go away and the assertion below is not left running.
    kill -- -"$pid" 2>/dev/null || kill "$pid" 2>/dev/null || true
    wait "$pid" 2>/dev/null || true
  fi
  rm -rf "$work"
}
trap cleanup EXIT INT TERM

echo "Mounting and starting $(basename "$img") without APPIMAGE_EXTRACT_AND_RUN"
if command -v xvfb-run >/dev/null 2>&1; then
  # Headless: the GUI needs a display to stay up. setsid gives the whole tree one pid.
  setsid xvfb-run -a "$img" >"$log" 2>&1 &
else
  setsid "$img" >"$log" 2>&1 &
fi
pid=$!

sleep 12

if ! kill -0 "$pid" 2>/dev/null; then
  echo "ASSERT: Inspector exited during startup from the FUSE mount" >&2
  echo "--- log ---" >&2
  cat "$log" >&2 || true
  echo "--- mounts seen ---" >&2
  find /tmp -maxdepth 1 -name '.mount_*' -type d 2>/dev/null >&2 || echo "(none)" >&2
  exit 1
fi

mounts="$(find /tmp -maxdepth 1 -name '.mount_*' -type d 2>/dev/null | wc -l)"
# The whole point of this test is the FUSE mount, so require one. A run through
# APPIMAGE_EXTRACT_AND_RUN or a fallback extract leaves no mount at all.
if [[ "${mounts}" -lt 1 ]]; then
  echo "ASSERT: no /tmp/.mount_* directory; the image did not run through FUSE" >&2
  echo "--- log ---" >&2
  cat "$log" >&2 || true
  exit 1
fi
echo "Inspector stayed up for 12s from the mount (mounts visible: ${mounts})"

kill -- -"$pid" 2>/dev/null || kill "$pid" 2>/dev/null || true
wait "$pid" 2>/dev/null || true
pid=""
echo "appimage mount run ok"
