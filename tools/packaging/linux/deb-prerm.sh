#!/usr/bin/env bash
# deb/rpm pre-remove. The Inspector process may already be dead (kill -9, crash,
# or this script stops it). Clear proxy settings anyway so browsers do not hang
# on 127.0.0.1 after the package is gone.
# Stop the process first: a live process still has the original snapshot and
# would put the proxy back on SIGTERM if we cleared first.
set +e

EXE="${TITANIUM_PRERM_EXE:-/opt/titanium-inspector/TitaniumInspector}"

# deb passes remove|purge|upgrade|deconfigure|failed-upgrade; rpm %preun passes 0 (erase) or 1 (upgrade).
case "${1:-}" in
  remove|purge|0) REMOVING=1; UPGRADING=0 ;;
  upgrade|1) REMOVING=0; UPGRADING=1 ;;
  *) REMOVING=0; UPGRADING=0 ;;
esac

# Prefer runuser so a Debian install that did not pull in sudo still works.
run_as_user() {
  local user="$1"
  shift
  if command -v runuser >/dev/null 2>&1; then
    runuser -u "$user" -- "$@"
  elif command -v sudo >/dev/null 2>&1; then
    sudo -u "$user" -- "$@"
  else
    return 127
  fi
}

# Shared with deb-postinst.sh. An upgrade that stops a live Inspector records
# that fact so postinst can start the new binary once. A removal clears it.
upgrade_relaunch_marker() {
  if [[ -n "${TITANIUM_UPGRADE_RELAUNCH_MARKER:-}" ]]; then
    printf '%s\n' "${TITANIUM_UPGRADE_RELAUNCH_MARKER}"
    return 0
  fi
  if [[ -w /run ]]; then
    printf '%s\n' /run/titanium-inspector-relaunch
  else
    printf '%s\n' /tmp/titanium-inspector-relaunch
  fi
}

inspector_is_running() {
  pgrep -f "^${EXE}( |$)" >/dev/null 2>&1
}

marker="$(upgrade_relaunch_marker)"
if [[ "${UPGRADING}" == 1 ]]; then
  if inspector_is_running; then
    mkdir -p "$(dirname "${marker}")" 2>/dev/null || true
    : > "${marker}"
  else
    rm -f "${marker}"
  fi
elif [[ "${REMOVING}" == 1 ]]; then
  rm -f "${marker}"
fi

if [[ -x "${EXE}" ]]; then
  pkill -TERM -f "^${EXE}( |$)" >/dev/null 2>&1 || true
  sleep 1
  pkill -KILL -f "^${EXE}( |$)" >/dev/null 2>&1 || true
fi

# dpkg runs maintainer scripts with a cleaned environment, so SUDO_USER is often
# missing. Collect every interactive home owner (plus loginctl/who/SUDO_USER when
# present) and clear loopback GNOME proxy for each — headless CI only has
# /home/runner and no login session.
desktop_users() {
  local -a users=()
  local u home
  if [[ -n "${TITANIUM_PRERM_USERS+x}" ]]; then
    printf '%s\n' ${TITANIUM_PRERM_USERS}
    return 0
  fi
  if command -v loginctl >/dev/null 2>&1; then
    while read -r u; do
      [[ -n "$u" && "$u" != "root" ]] || continue
      users+=("$u")
    done < <(loginctl list-sessions --no-legend 2>/dev/null | awk '{print $3}' || true)
  fi
  while read -r u; do
    [[ -n "$u" && "$u" != "root" ]] || continue
    users+=("$u")
  done < <(who 2>/dev/null | awk '{print $1}' || true)
  if [[ -n "${SUDO_USER:-}" && "${SUDO_USER}" != "root" ]]; then
    users+=("${SUDO_USER}")
  fi
  if [[ -d /home ]]; then
    for home in /home/*; do
      [[ -d "${home}" ]] || continue
      u="$(basename "${home}")"
      [[ "${u}" != "root" ]] || continue
      users+=("${u}")
    done
  fi
  printf '%s\n' "${users[@]}" | awk 'NF && !seen[$0]++'
}

ensure_user_runtime_dir() {
  local user="$1" uid_num="$2" runtime="$3"
  # Headless CI often has no logind session; dconf needs a writable runtime dir.
  if [[ -d "${runtime}" ]]; then
    return 0
  fi
  mkdir -p "${runtime}" 2>/dev/null || true
  chown "${uid_num}:${uid_num}" "${runtime}" 2>/dev/null || chown "${user}" "${runtime}" 2>/dev/null || true
  chmod 700 "${runtime}" 2>/dev/null || true
}

write_clear_helper() {
  local path="$1"
  cat > "${path}" <<'EOF'
#!/usr/bin/env bash
# Mirror LinuxSystemProxyBackend.ClearGnomeLoopbackManualProxy.
set +e
command -v gsettings >/dev/null 2>&1 || exit 0
mode="$(gsettings get org.gnome.system.proxy mode 2>/dev/null | tr -d "'\"" || true)"
host="$(gsettings get org.gnome.system.proxy.http host 2>/dev/null | tr -d "'\"" || true)"
[[ "${mode}" == "manual" ]] || exit 0
case "${host}" in
  127.0.0.1|localhost|::1|"")
    gsettings set org.gnome.system.proxy mode none >/dev/null 2>&1 || true
    gsettings set org.gnome.system.proxy.http enabled false >/dev/null 2>&1 || true
    ;;
esac
EOF
  chmod 755 "${path}"
}

clear_user_loopback_gnome() {
  local user="$1" uid_num home runtime helper
  uid_num="$(id -u "${user}" 2>/dev/null || true)"
  home="$(getent passwd "${user}" | cut -d: -f6)"
  if [[ -z "${uid_num}" || -z "${home}" ]]; then
    return 0
  fi
  home="${TITANIUM_PRERM_HOME:-${home}}"
  local action="--clear-system-proxy"
  # Full uninstall only when the package is really going away, and never for a user who
  # also has a home-folder install (install.sh / AppImage "Install"); that copy still needs the CA.
  if [[ "${REMOVING}" == 1 && ! -x "${home}/.local/share/TitaniumInspector/TitaniumInspector" ]]; then
    action="--uninstall"
  fi
  runtime="/run/user/${uid_num}"
  ensure_user_runtime_dir "${user}" "${uid_num}" "${runtime}"
  helper="$(mktemp)"
  write_clear_helper "${helper}"
  chown "${uid_num}:${uid_num}" "${helper}" 2>/dev/null || true

  # Always use dbus-run-session so clears hit the same dconf writer path as the
  # install-smoke driver (xvfb-run dbus-run-session). A stale /run/user/UID/bus
  # can leave the smoke-visible mode=manual untouched.
  if [[ -x "${EXE}" ]]; then
    # --uninstall (removal only) also untrusts the root CA and removes this user's launchers.
    if command -v dbus-run-session >/dev/null 2>&1; then
      run_as_user "${user}" \
        env HOME="${home}" XDG_RUNTIME_DIR="${runtime}" \
        dbus-run-session -- "${EXE}" "${action}" >/dev/null 2>&1 || true
    else
      run_as_user "${user}" \
        env HOME="${home}" XDG_RUNTIME_DIR="${runtime}" \
        "${EXE}" "${action}" >/dev/null 2>&1 || true
    fi
  fi
  if command -v dbus-run-session >/dev/null 2>&1; then
    run_as_user "${user}" \
      env HOME="${home}" XDG_RUNTIME_DIR="${runtime}" \
      dbus-run-session -- "${helper}" >/dev/null 2>&1 || true
  else
    run_as_user "${user}" \
      env HOME="${home}" XDG_RUNTIME_DIR="${runtime}" \
      "${helper}" >/dev/null 2>&1 || true
  fi
  rm -f "${helper}"
}

while read -r USER_NAME; do
  [[ -n "${USER_NAME}" ]] || continue
  clear_user_loopback_gnome "${USER_NAME}"
done < <(desktop_users)

# Machine-wide trust entry. The per-user call above cannot touch it.
if [[ "${REMOVING}" == 1 && -x "${EXE}" ]]; then
  "${EXE}" --uninstall --system >/dev/null 2>&1 || true
fi

# Machine Chromium policies are root-owned. The user-level clear uses sudo -n
# and cannot prompt during package removal.
rm -f \
  /etc/opt/chrome/policies/managed/titanium-inspector-proxy.json \
  /etc/chromium/policies/managed/titanium-inspector-proxy.json \
  /etc/opt/edge/policies/managed/titanium-inspector-proxy.json \
  /etc/brave/policies/managed/titanium-inspector-proxy.json \
  /etc/opera/policies/managed/titanium-inspector-proxy.json

# On remove/purge/erase only (not upgrade): drop the MIME defaults postinst appended so
# a leftover handler does not keep claiming .deb/.rpm after uninstall.
if [[ "${REMOVING}" == 1 ]]; then
  apps="${TITANIUM_PRERM_MIMEAPPS:-/etc/xdg/mimeapps.list}"
  if [[ -f "${apps}" ]]; then
    tmp="$(mktemp)"
    grep -v 'titanium-inspector-package.desktop' "${apps}" > "${tmp}" 2>/dev/null || true
    # mktemp creates 0600 and mv keeps that mode, which would leave the shared
    # MIME defaults unreadable by users: xdg-mime then silently ignores our
    # entries and falls back to App Center.
    chmod 644 "${apps}" 2>/dev/null || true
    mv "${tmp}" "${apps}" 2>/dev/null || rm -f "${tmp}"
    # Also normalise a file that was already unreadable before this run.
    chmod 644 "${apps}" 2>/dev/null || true
  fi
fi

# The AppStream refresh that drops the app from software centres lives in postrm, after the
# metadata file is gone. Running it here (before the files are removed) re-indexed the copy that
# was still installed, so Software kept listing Inspector after an uninstall.

# Disable the login cleanup only when the package is really going away. An upgrade
# must keep the timer; postinst enables it again, but a disable here races that
# and leaves the next boot without the proxy restore.
if [[ "${REMOVING}" == 1 ]] && command -v systemctl >/dev/null 2>&1; then
  systemctl disable --global titanium-inspector-clear-proxy.timer >/dev/null 2>&1 || true
  systemctl disable --global titanium-inspector-clear-proxy.service >/dev/null 2>&1 || true
fi

# The package owns /etc/xdg/autostart/titanium-inspector-clear-proxy.desktop, but dpkg and rpm
# treat anything under /etc as a config file and keep it on remove. That left a login entry whose
# Exec pointed at the deleted helper, so it failed at every login after the package was gone.
# Delete it explicitly on a real removal (never on upgrade, where the new package re-installs it).
if [[ "${REMOVING}" == 1 ]]; then
  rm -f /etc/xdg/autostart/titanium-inspector-clear-proxy.desktop
fi

exit 0
