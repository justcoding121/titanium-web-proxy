#!/bin/sh
set -e
# $1 is "configure" for a first install and "configure" with a previous version for an upgrade;
# dpkg passes the previously-configured version as $2. An upgrade therefore has a non-empty $2.
FRESH_INSTALL=0
if [ "$1" = "configure" ] && [ -z "${2:-}" ]; then
  FRESH_INSTALL=1
fi

# Make double-clicking a downloaded package offer Update for Titanium packages.
# Other packages are forwarded to App Center by open-downloaded-package.sh.
update-desktop-database /usr/share/applications >/dev/null 2>&1 || true
# Refresh the AppStream cache so a software centre lists the app without waiting for
# its own next refresh. The cache is per-user (~/.cache/appstream), so a root-level
# refresh alone leaves every desktop user's copy stale and the app still missing.
refresh_appstream_for_users() {
  command -v appstreamcli >/dev/null 2>&1 || return 0
  appstreamcli refresh --force >/dev/null 2>&1 || true
  # This script runs under /bin/sh (dash), so no process substitution or arrays:
  # pipe the session users through a while-read loop instead.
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
apps="${TITANIUM_PRERM_MIMEAPPS:-/etc/xdg/mimeapps.list}"
if ! grep -q 'titanium-inspector-package.desktop' "$apps" 2>/dev/null; then
  mkdir -p "$(dirname "$apps")"
  if ! grep -q '\[Default Applications\]' "$apps" 2>/dev/null; then
    printf '\n[Default Applications]\n' >> "$apps"
  fi
  printf 'application/vnd.debian.binary-package=titanium-inspector-package.desktop\napplication/x-rpm=titanium-inspector-package.desktop\n' >> "$apps"
fi
# This file is read by every user's xdg-mime, which runs unprivileged. When it did
# not exist, the shell's umask/root context can leave it 0600; xdg-mime then fails
# to read it, silently ignores the handler and falls back to App Center.
chmod 644 "$apps" 2>/dev/null || true
# Enable the login cleanup for every user. It no-ops while Inspector is running.
if command -v systemctl >/dev/null 2>&1; then
  systemctl enable --global titanium-inspector-clear-proxy.service >/dev/null 2>&1 || true
  systemctl enable --global titanium-inspector-clear-proxy.timer >/dev/null 2>&1 || true
fi
# An upgrade's pre-remove belongs to the package being replaced, so it can
# leave Chromium Preferences pointed at the old port. Run the new cleanup now
# for the desktop user instead of waiting for the next login.
user="${SUDO_USER:-}"
if [ -z "$user" ] && [ -n "${PKEXEC_UID:-}" ]; then
  user=$(id -nu "$PKEXEC_UID" 2>/dev/null || true)
fi
if [ -n "$user" ] && [ "$user" != root ]; then
  uid=$(id -u "$user" 2>/dev/null || true)
  home=$(getent passwd "$user" 2>/dev/null | cut -d: -f6)
  clear_bin=/usr/lib/titanium-inspector/titanium-inspector-clear
  if [ -n "$uid" ] && [ -n "$home" ] && [ -x "$clear_bin" ]; then
    sudo -u "$user" \
      env HOME="$home" XDG_RUNTIME_DIR="/run/user/$uid" \
      DBUS_SESSION_BUS_ADDRESS="unix:path=/run/user/$uid/bus" \
      "$clear_bin" >/dev/null 2>&1 || true
  fi

  # Offer to start the app after a fresh install, matching the Windows MSI's "Launch Titanium
  # Inspector" checkbox (checked by default) and the macOS convention of opening the app you just
  # installed. Never on an upgrade: the user was already running it, and a second window would
  # appear under an install they did not ask to restart.
  #
  # A package script cannot show a dialog, so this defers to the desktop with xdg-open, which asks
  # the session to launch the entry. Only when a user session bus exists, because there is no
  # desktop to open it on otherwise. TITANIUM_SKIP_POSTINSTALL_LAUNCH=1 lets automated installs opt
  # out (the install smoke test does).
  if [ "${FRESH_INSTALL}" = "1" ] &&
     [ "${TITANIUM_SKIP_POSTINSTALL_LAUNCH:-}" != "1" ] &&
     [ -S "/run/user/$uid/bus" ] &&
     [ -x /usr/bin/xdg-open ]; then
    sudo -u "$user" -H \
      env HOME="$home" XDG_RUNTIME_DIR="/run/user/$uid" \
      DBUS_SESSION_BUS_ADDRESS="unix:path=/run/user/$uid/bus" \
      xdg-open /usr/share/applications/titanium-inspector.desktop >/dev/null 2>&1 || true
  fi
fi
