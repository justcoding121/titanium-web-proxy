#!/usr/bin/env bash
# deb/rpm pre-remove for the Titanium CLI. `titanium service install` writes systemd units
# whose ExecStart points into /opt/titanium-cli. Removing the package deletes that binary,
# so the units would stay enabled and fail on every boot. Stop and remove them first.
set +e

unit_points_at_cli() {
  local unit="$1"
  [[ -f "${unit}" ]] || return 1
  grep -qE "^ExecStart=.*(/opt/titanium-cli/|/opt/titanium-cli\.?" "${unit}" 2>/dev/null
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
    ${systemctl_cmd} disable --now "$(basename "${unit}")" >/dev/null 2>&1 || true
    rm -f "${unit}" 2>/dev/null || true
  done
}

# System units first (root), then each logged-in user's units.
purge_units /etc/systemd/system "systemctl"
if command -v systemctl >/dev/null 2>&1; then
  systemctl daemon-reload >/dev/null 2>&1 || true
fi

desktop_users() {
  local -a users=()
  local u home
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
  uid_num="$(id -u "${USER_NAME}" 2>/dev/null || true)"
  [[ -n "${home}" && -n "${uid_num}" ]] || continue
  user_units="${home}/.config/systemd/user"
  [[ -d "${user_units}" ]] || continue

  for unit in "${user_units}"/*.service; do
    [[ -e "${unit}" ]] || continue
    unit_points_at_cli "${unit}" || continue
    sudo -u "${USER_NAME}" -H \
      env XDG_RUNTIME_DIR="/run/user/${uid_num}" \
      systemctl --user disable --now "$(basename "${unit}")" >/dev/null 2>&1 || true
    rm -f "${unit}" 2>/dev/null || true
  done

  sudo -u "${USER_NAME}" -H \
    env XDG_RUNTIME_DIR="/run/user/${uid_num}" \
    systemctl --user daemon-reload >/dev/null 2>&1 || true
done < <(desktop_users)

# The binary is about to disappear; leave nothing that points at it.
exit 0
