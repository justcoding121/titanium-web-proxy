#!/bin/sh
set -e
# Refresh the AppStream cache so a software centre lists the CLI after install.
# The cache is per-user (~/.cache/appstream), so a root-level refresh alone leaves
# every desktop user's copy stale and the package still missing from the list.
# This mirrors the inspector's deb-postinst.sh; the inspector copy also installs
# the package-file handler, which is specific to the desktop app.
refresh_appstream_for_users() {
  command -v appstreamcli >/dev/null 2>&1 || return 0
  appstreamcli refresh --force >/dev/null 2>&1 || true
  command -v loginctl >/dev/null 2>&1 || return 0
  loginctl list-sessions --no-legend 2>/dev/null | awk '{print $3}' | sort -u |
  while read -r u; do
    [ -n "$u" ] || continue
    [ "$u" != "root" ] || continue
    uid_num="$(id -u "$u" 2>/dev/null || true)"
    home="$(getent passwd "$u" 2>/dev/null | cut -d: -f6)"
    [ -n "$uid_num" ] || continue
    [ -n "$home" ] || continue
    sudo -u "$u" -H env HOME="$home" XDG_RUNTIME_DIR="/run/user/$uid_num" \
      appstreamcli refresh --force >/dev/null 2>&1 || true
  done
}
refresh_appstream_for_users
