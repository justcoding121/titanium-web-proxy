#!/bin/sh
# deb/rpm post-remove, after the payload is gone.
#
# Two jobs:
#  1. Drop the app from software centres. The AppStream index is per user
#     (~/.cache/appstream), so refreshing as root alone leaves every desktop user's copy
#     stale. This runs after removal on purpose: doing it in prerm re-indexed the still
#     installed metainfo file, so Software kept listing Inspector after an uninstall.
#  2. rmdir the directories rpm leaves behind. rpm's erase does not prune an empty
#     /opt/titanium-inspector, /usr/lib/titanium-inspector or /usr/share/doc/titanium-inspector,
#     so a reinstall started on top of stale (if harmless) directories. rmdir only succeeds on
#     an empty directory, so leftover user files and /opt itself are never deleted.
#
# deb passes remove|purge|upgrade|deconfigure|abort-*; rpm %postun passes 0 (erase) or 1 (upgrade).
set +e

case "${1:-}" in
  remove|purge|0) REMOVING=1 ;;
  *) REMOVING=0 ;;
esac

# Prefer runuser so a Debian install that did not pull in sudo still works.
run_as_user() {
  _run_as_user=$1
  shift
  if command -v runuser >/dev/null 2>&1; then
    runuser -u "$_run_as_user" -- "$@"
  elif command -v sudo >/dev/null 2>&1; then
    sudo -u "$_run_as_user" -- "$@"
  else
    return 127
  fi
}

# Software centres and the per-user caches only need the erase path; an upgrade must keep its
# entry, and refreshing mid-upgrade would drop the app from the list until the next scan.
if [ "${REMOVING}" = "1" ] && command -v appstreamcli >/dev/null 2>&1; then
  appstreamcli refresh --force >/dev/null 2>&1 || true
  {
    if command -v loginctl >/dev/null 2>&1; then
      loginctl list-sessions --no-legend 2>/dev/null | awk '{print $3}'
    fi
    who 2>/dev/null | awk '{print $1}'
    for home in /home/*; do
      [ -d "${home}" ] || continue
      basename "${home}"
    done
  } | awk 'NF && $0 != "root" && !seen[$0]++' |
  while read -r appstream_user; do
    appstream_uid="$(id -u "${appstream_user}" 2>/dev/null)" || continue
    appstream_home="$(getent passwd "${appstream_user}" 2>/dev/null | cut -d: -f6)"
    [ -n "${appstream_uid}" ] || continue
    [ -n "${appstream_home}" ] || continue
    run_as_user "${appstream_user}" \
      env HOME="${appstream_home}" XDG_RUNTIME_DIR="/run/user/${appstream_uid}" \
      appstreamcli refresh --force >/dev/null 2>&1 || true
  done
fi

if [ "${REMOVING}" = "1" ]; then
  rmdir /opt/titanium-inspector 2>/dev/null
  rmdir /usr/lib/titanium-inspector 2>/dev/null
  rmdir /usr/share/doc/titanium-inspector 2>/dev/null
fi

exit 0
