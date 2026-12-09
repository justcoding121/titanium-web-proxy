#!/usr/bin/env bash
# deb/rpm pre-remove for the Titanium CLI. `titanium service install` writes systemd units
# whose ExecStart points into /opt/titanium-cli. Removing the package deletes that binary,
# so the units would stay enabled and fail on every boot. Stop and remove them first.
set +e

# deb: remove|purge|upgrade|...; rpm %preun: 0 = erase, 1 = upgrade. An upgrade keeps the units:
# /opt/titanium-cli/titanium is replaced in place and the service restarts on the new binary.
case "${1:-}" in
  remove|purge|0) ;;
  *) exit 0 ;;
esac

SYSTEM_UNIT_DIR="${TITANIUM_PRERM_SYSTEM_UNIT_DIR:-/etc/systemd/system}"
SYSTEMCTL="${TITANIUM_PRERM_SYSTEMCTL:-systemctl}"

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

unit_points_at_cli() {
  local unit="$1"
  [[ -f "${unit}" ]] || return 1
  # A quoted ExecStart="/opt/titanium-cli/titanium" must still match.
  grep -qE '^ExecStart=.*/opt/titanium-cli/' "${unit}" 2>/dev/null
}

# Remove every unit whose ExecStart runs this package. Matching on the file content beats
# guessing the service name, because `titanium service install --name X` allows any name.
purge_units() {
  local dir="$1"
  local systemctl_cmd="$2"
  local unit
  [[ -d "${dir}" ]] || return 0
  for unit in "${dir}"/*.service; do
    [[ -e "${unit}" ]] || continue
    unit_points_at_cli "${unit}" || continue
    "${systemctl_cmd}" disable --now "$(basename "${unit}")" >/dev/null 2>&1 || true
    rm -f "${unit}" 2>/dev/null || true
    # An enablement symlink left behind would point at a unit that no longer exists,
    # which is a boot-time failure on a chroot or container that has no systemctl.
    rm -f "${dir}"/*.wants/"$(basename "${unit}")" 2>/dev/null || true
  done
}

# System units first (root), then each logged-in user's units.
purge_units "${SYSTEM_UNIT_DIR}" "${SYSTEMCTL}"
if command -v "${SYSTEMCTL}" >/dev/null 2>&1; then
  "${SYSTEMCTL}" daemon-reload >/dev/null 2>&1 || true
fi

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

# User units live under each home; systemctl --user needs the user's runtime dir.
while read -r USER_NAME; do
  [[ -n "${USER_NAME}" ]] || continue
  home="$(getent passwd "${USER_NAME}" | cut -d: -f6)"
  home="${TITANIUM_PRERM_HOME:-${home}}"
  uid_num="$(id -u "${USER_NAME}" 2>/dev/null || true)"
  [[ -n "${home}" && -n "${uid_num}" ]] || continue
  user_units="${home}/.config/systemd/user"
  [[ -d "${user_units}" ]] || continue

  for unit in "${user_units}"/*.service; do
    [[ -e "${unit}" ]] || continue
    unit_points_at_cli "${unit}" || continue
    run_as_user "${USER_NAME}" \
      env XDG_RUNTIME_DIR="/run/user/${uid_num}" \
      "${SYSTEMCTL}" --user disable --now "$(basename "${unit}")" >/dev/null 2>&1 || true
    rm -f "${unit}" 2>/dev/null || true
    rm -f "${user_units}"/*.wants/"$(basename "${unit}")" 2>/dev/null || true
  done

  run_as_user "${USER_NAME}" \
    env XDG_RUNTIME_DIR="/run/user/${uid_num}" \
    "${SYSTEMCTL}" --user daemon-reload >/dev/null 2>&1 || true
done < <(desktop_users)

# The binary is about to disappear; leave nothing that points at it.
exit 0
