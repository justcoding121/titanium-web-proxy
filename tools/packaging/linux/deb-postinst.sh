#!/bin/sh
set -e
# Fresh install detection, for both package managers:
#   dpkg passes $1="configure" and $2=<previously configured version> on an upgrade.
#   rpm  passes $1=1 on a first install and $1=2 on an upgrade (no $2).
# A first install launches once. An upgrade relaunches only when prerm recorded
# that Inspector was running before it stopped the process (deb-prerm.sh).
FRESH_INSTALL=0
UPGRADE=0
if [ "$1" = "configure" ] && [ -z "${2:-}" ]; then
  FRESH_INSTALL=1
elif [ "$1" = "configure" ] && [ -n "${2:-}" ]; then
  UPGRADE=1
elif [ "$1" = "1" ] && [ -z "${2:-}" ]; then
  FRESH_INSTALL=1
elif [ "$1" = "2" ]; then
  UPGRADE=1
fi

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

# Shared with deb-prerm.sh. prerm writes this when an upgrade stops a live
# Inspector; this script consumes it and starts the new binary once.
upgrade_relaunch_marker() {
  if [ -n "${TITANIUM_UPGRADE_RELAUNCH_MARKER:-}" ]; then
    printf '%s\n' "${TITANIUM_UPGRADE_RELAUNCH_MARKER}"
    return 0
  fi
  if [ -w /run ]; then
    printf '%s\n' /run/titanium-inspector-relaunch
  else
    printf '%s\n' /tmp/titanium-inspector-relaunch
  fi
}

# DISPLAY, WAYLAND_DISPLAY and XAUTHORITY are separate argv elements. Joining
# them into one string and leaving it unquoted splits values that contain spaces
# (XAUTHORITY often does).
display_val=""
wayland_val=""
xauthority_val=""
home=""
uid=""
runtime_dir=""
user=""

run_user_session() {
  if [ -n "$xauthority_val" ]; then
    set -- "XAUTHORITY=$xauthority_val" "$@"
  fi
  if [ -n "$wayland_val" ]; then
    set -- "WAYLAND_DISPLAY=$wayland_val" "$@"
  fi
  if [ -n "$display_val" ]; then
    set -- "DISPLAY=$display_val" "$@"
  fi
  set -- \
    "HOME=$home" \
    "XDG_RUNTIME_DIR=$runtime_dir" \
    "DBUS_SESSION_BUS_ADDRESS=unix:path=${runtime_dir}/bus" \
    "$@"
  run_as_user "$user" env "$@"
}

marker="$(upgrade_relaunch_marker)"
relaunch_after_upgrade=0
if [ "$UPGRADE" = "1" ] && [ -f "$marker" ]; then
  relaunch_after_upgrade=1
fi
rm -f "$marker" 2>/dev/null || true

# TITANIUM_SKIP_POSTINSTALL_LAUNCH=1 lets automated installs and the
# double-click helper opt out. The helper starts exactly one window itself.
want_launch=0
if [ "${TITANIUM_SKIP_POSTINSTALL_LAUNCH:-}" != "1" ]; then
  if [ "$FRESH_INSTALL" = "1" ] || [ "$relaunch_after_upgrade" = "1" ]; then
    want_launch=1
  fi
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
    app_home="$(getent passwd "$u" 2>/dev/null | cut -d: -f6)"
    [ -n "$uid_num" ] || continue
    [ -n "$app_home" ] || continue
    run_as_user "$u" env HOME="$app_home" XDG_RUNTIME_DIR="/run/user/$uid_num" \
      appstreamcli refresh --force >/dev/null 2>&1 || true
  done
}
refresh_appstream_for_users
apps="${TITANIUM_PRERM_MIMEAPPS:-/etc/xdg/mimeapps.list}"
mkdir -p "$(dirname "$apps")"
if ! grep -q '\[Default Applications\]' "$apps" 2>/dev/null; then
  printf '\n[Default Applications]\n' >> "$apps"
fi
# xdg-mime uses the first matching line. Put our handler above any earlier
# default (such as a Software warm-up wrapper) without dropping those lines,
# so uninstall can fall back to them.
tmp="$(mktemp)"
awk '
  BEGIN { inserted = 0 }
  /^\[Default Applications\]$/ && !inserted {
    print
    print "application/vnd.debian.binary-package=titanium-inspector-package.desktop"
    print "application/x-rpm=titanium-inspector-package.desktop"
    inserted = 1
    next
  }
  /^application\/vnd\.debian\.binary-package=titanium-inspector-package\.desktop$/ { next }
  /^application\/x-rpm=titanium-inspector-package\.desktop$/ { next }
  { print }
' "$apps" > "$tmp"
mv "$tmp" "$apps"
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
# PackageKit (GNOME Software, Discover, pkcon) runs this as root with neither variable set.
# Fall back to an interactive desktop session so the cleanup and the launch target the person
# who actually installed the app instead of silently doing nothing.
#
# Selection matters here, and a physical login looks different from an RDP one:
#   * `sort -u | head -1` returns the lowest name, and gdm-greeter sorts before a real login.
#   * Presence of a session bus is not enough: the login screen has one too.
#   * logind's Class separates them. Only a real login is `user`; the greeter and its user-manager
#     sessions are `greeter` / `manager` / `manager-early`.
#   * An SSH or tty login is also Class=user but has no display, and on a physical desktop such a
#     session can exist next to the graphical one. Prefer a session whose Type is x11 or wayland,
#     and only then fall back to any Class=user session.
pick_session_user() {
  graphical=""
  any=""
  for session_id in $(loginctl list-sessions --no-legend 2>/dev/null | awk '{ print $1 }'); do
    name=$(loginctl show-session "$session_id" -p Name --value 2>/dev/null || true)
    [ -n "$name" ] && [ "$name" != "root" ] || continue
    [ "$(loginctl show-session "$session_id" -p Class --value 2>/dev/null)" = "user" ] || continue
    case "$(loginctl show-session "$session_id" -p Type --value 2>/dev/null)" in
      x11|wayland) [ -n "$graphical" ] || graphical="$name" ;;
      *) [ -n "$any" ] || any="$name" ;;
    esac
  done
  printf '%s' "${graphical:-$any}"
}

if { [ -z "$user" ] || [ "$user" = "root" ]; } && command -v loginctl >/dev/null 2>&1; then
  session_user=$(pick_session_user)
  if [ -n "$session_user" ]; then
    user="$session_user"
  fi
fi
if [ -n "$user" ] && [ "$user" != root ]; then
  uid=$(id -u "$user" 2>/dev/null || true)
  home=$(getent passwd "$user" 2>/dev/null | cut -d: -f6)
  runtime_dir="${TITANIUM_POSTINST_RUNTIME_DIR:-/run/user/$uid}"
  clear_bin=/usr/lib/titanium-inspector/titanium-inspector-clear
  if [ -n "$uid" ] && [ -n "$home" ] && [ -x "$clear_bin" ]; then
    run_as_user "$user" \
      env HOME="$home" XDG_RUNTIME_DIR="$runtime_dir" \
      DBUS_SESSION_BUS_ADDRESS="unix:path=${runtime_dir}/bus" \
      "$clear_bin" >/dev/null 2>&1 || true
  fi

  # Offer to start the app after a fresh install, matching the Windows MSI's "Launch Titanium
  # Inspector" checkbox (checked by default) and the macOS convention of opening the app you just
  # installed. On an upgrade, start it again only when it was running before prerm stopped it,
  # so `apt upgrade` / `dnf upgrade` does not leave a dead app and a disabled proxy.
  #
  # `xdg-open <file.desktop>` does NOT launch an entry: xdg-open resolves the file's MIME type,
  # and on a headless or minimal session it falls through to the text-browser branch and exits 3.
  # `gio launch` (or `gtk-launch`) is what starts the entry's Exec.
  #
  # The display has to come from the running desktop: a package script has none of its own. The
  # user's systemd manager (`systemctl --user show-environment`) is the reliable source, because it
  # holds DISPLAY, WAYLAND_DISPLAY and XAUTHORITY for X11 sessions and Wayland sessions alike.
  # logind's per-session Display property is only a fallback: on Wayland it is empty, so relying on
  # it skipped the launch on every GNOME Wayland desktop.
  session_ready=0
  if [ -n "$uid" ] && [ -S "${runtime_dir}/bus" ]; then
    session_ready=1
  elif [ -n "$uid" ] && [ -n "${TITANIUM_POSTINST_RUNTIME_DIR:-}" ] && [ -e "${runtime_dir}/bus" ]; then
    # Packaging tests point the runtime dir at a temp folder, where a real
    # socket is not available. Production keeps the socket check above.
    session_ready=1
  fi
  if [ "$want_launch" = "1" ] && [ -n "$home" ] && [ "$session_ready" = "1" ]; then
    display_val=""
    wayland_val=""
    xauthority_val=""
    if command -v systemctl >/dev/null 2>&1; then
      # sh has no here-string and this script runs under dash, so read into vars in one pass.
      manager_env=$(run_as_user "$user" env XDG_RUNTIME_DIR="$runtime_dir" \
        systemctl --user show-environment 2>/dev/null || true)
      for key in DISPLAY XAUTHORITY WAYLAND_DISPLAY; do
        value=$(printf '%s\n' "$manager_env" | sed -n "s/^${key}=//p" | head -1)
        if [ -n "$value" ]; then
          case "$key" in
            DISPLAY) display_val=$value ;;
            XAUTHORITY) xauthority_val=$value ;;
            WAYLAND_DISPLAY) wayland_val=$value ;;
          esac
        fi
      done
    fi
    has_display=0
    if [ -n "$display_val" ] || [ -n "$wayland_val" ]; then
      has_display=1
    fi
    if [ "$has_display" = "0" ] && command -v loginctl >/dev/null 2>&1; then
      # Non-systemd or pre-graphical desktops: logind may know an X display when nothing else does.
      for session_id in $(loginctl list-sessions --no-legend 2>/dev/null |
        awk -v u="$user" '$3 == u { print $1 }'); do
        candidate=$(loginctl show-session "$session_id" -p Display --value 2>/dev/null || true)
        if [ -n "$candidate" ]; then
          display_val=$candidate
          has_display=1
          break
        fi
      done
    fi
    if [ "$has_display" = "0" ] && command -v xset >/dev/null 2>&1 && command -v timeout >/dev/null 2>&1; then
      # A physical X11 login can leave DISPLAY out of both the user manager environment and
      # logind. Ask X itself which displays exist: every live X server has a socket under
      # /tmp/.X11-unix. Probing a hardcoded ":0 :1 :2" list would miss a display like :10, and
      # the display number is an implementation detail of the display manager, not always 0.
      #
      # The timeout is mandatory, not defensive: on a Wayland desktop /tmp/.X11-unix also holds
      # sockets the compositor does not serve for outside clients, and `xset` against one can
      # block indefinitely. A package script that hangs holds the package manager's lock, so
      # every probe is bounded and a failure just moves on.
      for socket in /tmp/.X11-unix/X*; do
        [ -S "$socket" ] || continue
        candidate=":${socket##*/X}"
        if run_as_user "$user" env HOME="$home" XDG_RUNTIME_DIR="$runtime_dir" \
             XAUTHORITY="$home/.Xauthority" DISPLAY="$candidate" \
             timeout 3 xset q >/dev/null 2>&1; then
          display_val=$candidate
          xauthority_val="$home/.Xauthority"
          has_display=1
          break
        fi
      done
    fi
    if [ "$has_display" = "1" ]; then
      # Bounded like the probe: a postinst that hangs holds the package manager lock.
      # Launch through the user's systemd manager, not as a child of this scriptlet.
      #
      # PackageKit (App Center, GNOME Software, Discover) runs the transaction as its own systemd
      # unit, and a child started from here inherits that unit's cgroup. When the transaction ends
      # systemd tears the cgroup down and kills everything left in it, so the app opened, appeared
      # for a moment, and closed again — which looked exactly like "the deb does not launch". A
      # `systemd-run --user` scope puts the app in user@1000.service's slice instead, where it
      # outlives the transaction. This was verified by killing a simulated transaction unit and
      # watching the app survive.
      launched=0
      if command -v systemd-run >/dev/null 2>&1; then
        # KillMode=none is not cosmetic. With the default (control-group), stopping this unit
        # kills every process left in its cgroup. The app runs as the unit's main process, and
        # its own Help -> Uninstall spawns `sudo dpkg --purge` as a CHILD of the app. When the
        # app then exits, systemd tears the cgroup down and SIGKILLs dpkg mid-purge, which left
        # the package half-removed (dpkg state "rF") and the app still listed in the menu.
        # KillMode=none lets the package manager finish after the app that started it is gone.
        #
        # --collect reaps the unit once it stops. If a future systemd rejects KillMode=none the
        # first invocation fails, and the retry below still launches the app (degraded: the app
        # would again die with the transaction, which is the pre-fix behaviour, not a new one).
        if command -v timeout >/dev/null 2>&1; then
          if run_user_session timeout 10 systemd-run --user --collect --quiet \
               --unit=titanium-inspector-launch --property=Type=simple \
               --property=KillMode=none -- /opt/titanium-inspector/TitaniumInspector >/dev/null 2>&1; then
            launched=1
          elif run_user_session timeout 10 systemd-run --user --collect --quiet \
               --unit=titanium-inspector-launch --property=Type=simple \
               -- /opt/titanium-inspector/TitaniumInspector >/dev/null 2>&1; then
            launched=1
          fi
        else
          if run_user_session systemd-run --user --collect --quiet \
               --unit=titanium-inspector-launch --property=Type=simple \
               --property=KillMode=none -- /opt/titanium-inspector/TitaniumInspector >/dev/null 2>&1; then
            launched=1
          elif run_user_session systemd-run --user --collect --quiet \
               --unit=titanium-inspector-launch --property=Type=simple \
               -- /opt/titanium-inspector/TitaniumInspector >/dev/null 2>&1; then
            launched=1
          fi
        fi
      fi

      # Fall back to asking the desktop to start the entry. That is correct on a normal shell
      # install but not under PackageKit, whose cgroup teardown kills it.
      if [ "$launched" = "0" ]; then
        if command -v gio >/dev/null 2>&1; then
          if command -v timeout >/dev/null 2>&1; then
            run_user_session timeout 10 gio launch /usr/share/applications/titanium-inspector.desktop >/dev/null 2>&1 || true
          else
            run_user_session gio launch /usr/share/applications/titanium-inspector.desktop >/dev/null 2>&1 || true
          fi
        elif [ -n "$display_val" ] && command -v gtk-launch >/dev/null 2>&1; then
          if command -v timeout >/dev/null 2>&1; then
            run_user_session timeout 10 gtk-launch titanium-inspector >/dev/null 2>&1 || true
          else
            run_user_session gtk-launch titanium-inspector >/dev/null 2>&1 || true
          fi
        fi
      fi
    fi
  fi
fi
