#!/usr/bin/env bash
# Unit test for tools/packaging/linux/deb-prerm.sh and the upgrade half of deb-postinst.sh.
# Runs the real scripts against stubs so the upgrade guard is proved:
# an upgrade must only clear the proxy, keep the cleanup timer, and record a live
# Inspector so postinst can start it once. A removal also untrusts the root CA
# and disables the timer. No systemd, no root, and no real desktop session needed.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../linux/deb-prerm.sh"

if [[ ! -f "${script}" ]]; then
  echo "ASSERT: deb-prerm.sh missing" >&2
  exit 1
fi

if [[ "${1:-}" == "--self-test" ]]; then
  shift
fi

work="$(mktemp -d)"
trap 'rm -rf "${work}"' EXIT

mkdir -p "${work}/bin" "${work}/home" "${work}/opt"
export EXE_LOG="${work}/exe.log"
: > "${EXE_LOG}"

cat > "${work}/opt/TitaniumInspector" <<'EOF'
#!/usr/bin/env bash
echo "$*" >> "${EXE_LOG}"
EOF
chmod +x "${work}/opt/TitaniumInspector"

# Fake sudo / runuser: drop the user switch, then run the rest. runuser is preferred
# by the maintainer scripts, so it has to exist here or a real runuser is used.
cat > "${work}/bin/run-as-user" <<'EOF'
#!/usr/bin/env bash
while [[ $# -gt 0 ]]; do
  case "$1" in
    -H) shift ;;
    -u) shift 2 ;;
    --) shift; break ;;
    *) break ;;
  esac
done
exec "$@"
EOF
cp "${work}/bin/run-as-user" "${work}/bin/sudo"
cp "${work}/bin/run-as-user" "${work}/bin/runuser"
chmod +x "${work}/bin/run-as-user" "${work}/bin/sudo" "${work}/bin/runuser"

# pgrep reports a live Inspector only when the flag file exists.
cat > "${work}/bin/pgrep" <<'EOF'
#!/usr/bin/env bash
if [[ -n "${INSPECTOR_RUNNING_FLAG:-}" && -f "${INSPECTOR_RUNNING_FLAG}" ]]; then
  echo 4242
  exit 0
fi
exit 1
EOF
chmod +x "${work}/bin/pgrep"

cat > "${work}/bin/systemctl" <<'EOF'
#!/usr/bin/env bash
if [[ -n "${SYSTEMCTL_LOG:-}" ]]; then
  printf '%s\n' "$*" >> "${SYSTEMCTL_LOG}"
fi
exit 0
EOF
chmod +x "${work}/bin/systemctl"

# env that records each KEY=value as one field, so a split XAUTHORITY fails the test.
cat > "${work}/bin/env" <<'EOF'
#!/usr/bin/env bash
if [[ "$*" == *show-environment* ]]; then
  printf 'DISPLAY=:99\n'
  printf 'WAYLAND_DISPLAY=wayland-0\n'
  printf 'XAUTHORITY=%s\n' "${FAKE_XAUTHORITY:-/tmp/xauth}"
  exit 0
fi
if [[ -n "${ENV_LOG:-}" ]]; then
  printf '%s\n' "---" >> "${ENV_LOG}"
fi
while [[ $# -gt 0 ]]; do
  case "$1" in
    *=*)
      if [[ -n "${ENV_LOG:-}" ]]; then
        printf '%s\n' "$1" >> "${ENV_LOG}"
      fi
      # shellcheck disable=SC2163 # the argument is already KEY=value
      export "$1"
      shift
      ;;
    *) break ;;
  esac
done
exec "$@"
EOF
chmod +x "${work}/bin/env"

cat > "${work}/bin/systemd-run" <<'EOF'
#!/usr/bin/env bash
if [[ -n "${LAUNCH_LOG:-}" ]]; then
  printf '%s\n' "$*" >> "${LAUNCH_LOG}"
fi
exit 0
EOF
chmod +x "${work}/bin/systemd-run"

# id for the synthetic desktop user. Every other invocation is the real id,
# so the prerm home lookup keeps working.
cat > "${work}/bin/id" <<'EOF'
#!/usr/bin/env bash
if [[ "${1:-}" == "-u" && "${2:-}" == "inspectoruser" ]]; then
  echo 4242
  exit 0
fi
if [[ "${1:-}" == "-un" && "${2:-}" == "inspectoruser" ]]; then
  echo inspectoruser
  exit 0
fi
if [[ -x /usr/bin/id ]]; then
  exec /usr/bin/id "$@"
fi
exec /bin/id "$@"
EOF
chmod +x "${work}/bin/id"

# Fake desktop session tools so the script never reads the real machine state.
cat > "${work}/bin/loginctl" <<'EOF'
#!/usr/bin/env bash
exit 0
EOF
cat > "${work}/bin/who" <<'EOF'
#!/usr/bin/env bash
exit 0
EOF
cat > "${work}/bin/gsettings" <<'EOF'
#!/usr/bin/env bash
exit 0
EOF
chmod +x "${work}/bin/loginctl" "${work}/bin/who" "${work}/bin/gsettings"

# getent passwd <user> -> the sandboxed home, so nothing outside $work is read.
cat > "${work}/bin/getent" <<EOF
#!/usr/bin/env bash
if [[ "\${1:-}" == "passwd" ]]; then
  echo "\${2:-user}:x:$(id -u):$(id -g)::${work}/home:/bin/bash"
fi
EOF
chmod +x "${work}/bin/getent"

export PATH="${work}/bin:${PATH}"
export TITANIUM_PRERM_EXE="${work}/opt/TitaniumInspector"
export TITANIUM_PRERM_USERS="$(id -un)"
export TITANIUM_PRERM_HOME="${work}/home"
export TITANIUM_UPGRADE_RELAUNCH_MARKER="${work}/relaunch-marker"
export INSPECTOR_RUNNING_FLAG="${work}/inspector-running"
export SYSTEMCTL_LOG="${work}/systemctl.log"
export ENV_LOG="${work}/env.log"
export LAUNCH_LOG="${work}/launch.log"
export FAKE_XAUTHORITY="${work}/xa dir/auth file"
mkdir -p "${work}/xa dir"
: > "${SYSTEMCTL_LOG}"
: > "${ENV_LOG}"
: > "${LAUNCH_LOG}"

reset_log() { : > "${EXE_LOG}"; }

# 1. An upgrade (deb 'upgrade', rpm %preun 1) must only clear the system proxy:
#    untrusting the CA on every update would turn Decrypt off.
for arg in upgrade 1; do
  reset_log
  bash "${script}" "${arg}" || { echo "ASSERT: deb-prerm exited non-zero for '${arg}'" >&2; exit 1; }
  grep -qx -- '--clear-system-proxy' "${EXE_LOG}" || {
    echo "ASSERT: '${arg}' did not clear the proxy" >&2
    cat "${EXE_LOG}" >&2
    exit 1
  }
  if grep -q -- '--uninstall' "${EXE_LOG}"; then
    echo "ASSERT: '${arg}' ran --uninstall; an upgrade must keep the root CA and launchers" >&2
    cat "${EXE_LOG}" >&2
    exit 1
  fi
  if grep -q -- '--system' "${EXE_LOG}"; then
    echo "ASSERT: '${arg}' removed the machine-wide CA; an upgrade must keep it" >&2
    cat "${EXE_LOG}" >&2
    exit 1
  fi
done

# 2. A removal must untrust the CA for the user and machine-wide.
for arg in remove 0; do
  reset_log
  bash "${script}" "${arg}" || { echo "ASSERT: deb-prerm exited non-zero for '${arg}'" >&2; exit 1; }
  grep -qx -- '--uninstall' "${EXE_LOG}" || {
    echo "ASSERT: '${arg}' did not run --uninstall for the user" >&2
    cat "${EXE_LOG}" >&2
    exit 1
  }
  grep -qx -- '--uninstall --system' "${EXE_LOG}" || {
    echo "ASSERT: '${arg}' did not remove the machine-wide trust entry" >&2
    cat "${EXE_LOG}" >&2
    exit 1
  }
done

# 3. A user who also has a home-folder install keeps it: that copy still needs the CA,
#    so removal only clears the proxy for that user.
reset_log
mkdir -p "${work}/home/.local/share/TitaniumInspector"
cp "${work}/opt/TitaniumInspector" "${work}/home/.local/share/TitaniumInspector/TitaniumInspector"
bash "${script}" remove || { echo "ASSERT: deb-prerm failed with a home install present" >&2; exit 1; }
grep -qx -- '--clear-system-proxy' "${EXE_LOG}" || {
  echo "ASSERT: a home-folder install lost its proxy clear" >&2
  cat "${EXE_LOG}" >&2
  exit 1
}
grep -qx -- '--uninstall --system' "${EXE_LOG}" || {
  echo "ASSERT: the machine-wide trust entry survived removal" >&2
  cat "${EXE_LOG}" >&2
  exit 1
}
rm -rf "${work}/home/.local/share"

# 4. Removing must leave /etc/xdg/mimeapps.list readable by unprivileged users.
#    prerm rewrites the file through mktemp (0600) + mv, which used to leave it
#    0600: xdg-mime then could not read it, ignored the handler and fell back to
#    App Center, so double-clicking a downloaded .deb never offered Update.
mimeapps="${work}/mimeapps.list"
printf '[Default Applications]\napplication/vnd.debian.binary-package=titanium-inspector-package.desktop\napplication/x-rpm=titanium-inspector-package.desktop\nimage/png=other.desktop\n' > "${mimeapps}"
chmod 600 "${mimeapps}"
TITANIUM_PRERM_MIMEAPPS="${mimeapps}" bash "${script}" remove || {
  echo "ASSERT: deb-prerm failed while rewriting mimeapps" >&2
  exit 1
}
if grep -q 'titanium-inspector-package.desktop' "${mimeapps}"; then
  echo "ASSERT: removal left the package handler in mimeapps" >&2
  cat "${mimeapps}" >&2
  exit 1
fi
grep -qx 'image/png=other.desktop' "${mimeapps}" || {
  echo "ASSERT: removal dropped unrelated MIME defaults" >&2
  cat "${mimeapps}" >&2
  exit 1
}
mode="$(stat -c '%a' "${mimeapps}")"
if [[ "${mode}" != "644" ]]; then
  echo "ASSERT: mimeapps left mode ${mode}; xdg-mime needs it world-readable (644)" >&2
  exit 1
fi

# 5. An upgrade must not disable the login cleanup timer. A removal must.
#    An upgrade of a live Inspector writes the relaunch marker; a quiet one does not.
postinst="${here}/../linux/deb-postinst.sh"
for arg in upgrade 1; do
  : > "${SYSTEMCTL_LOG}"
  rm -f "${INSPECTOR_RUNNING_FLAG}" "${TITANIUM_UPGRADE_RELAUNCH_MARKER}"
  bash "${script}" "${arg}" || { echo "ASSERT: deb-prerm exited non-zero for timer check '${arg}'" >&2; exit 1; }
  if grep -q 'disable --global' "${SYSTEMCTL_LOG}"; then
    echo "ASSERT: '${arg}' disabled the cleanup timer; an upgrade must keep it" >&2
    cat "${SYSTEMCTL_LOG}" >&2
    exit 1
  fi
  if [[ -e "${TITANIUM_UPGRADE_RELAUNCH_MARKER}" ]]; then
    echo "ASSERT: '${arg}' wrote a relaunch marker while Inspector was not running" >&2
    exit 1
  fi
done

echo 1 > "${INSPECTOR_RUNNING_FLAG}"
rm -f "${TITANIUM_UPGRADE_RELAUNCH_MARKER}"
bash "${script}" upgrade || { echo "ASSERT: deb-prerm failed while Inspector was running" >&2; exit 1; }
if [[ ! -f "${TITANIUM_UPGRADE_RELAUNCH_MARKER}" ]]; then
  echo "ASSERT: upgrade did not record that Inspector was running" >&2
  exit 1
fi
rm -f "${INSPECTOR_RUNNING_FLAG}"

: > "${SYSTEMCTL_LOG}"
bash "${script}" remove || { echo "ASSERT: deb-prerm failed while checking timer disable" >&2; exit 1; }
grep -q 'disable --global titanium-inspector-clear-proxy.timer' "${SYSTEMCTL_LOG}" || {
  echo "ASSERT: removal did not disable the cleanup timer" >&2
  cat "${SYSTEMCTL_LOG}" >&2
  exit 1
}
grep -q 'disable --global titanium-inspector-clear-proxy.service' "${SYSTEMCTL_LOG}" || {
  echo "ASSERT: removal did not disable the cleanup service" >&2
  cat "${SYSTEMCTL_LOG}" >&2
  exit 1
}
if [[ -e "${TITANIUM_UPGRADE_RELAUNCH_MARKER}" ]]; then
  echo "ASSERT: removal left the relaunch marker behind" >&2
  exit 1
fi

# 6. postinst starts Inspector once after an upgrade that recorded a live session,
#    passes display variables as single arguments, and stays quiet when asked to skip.
runtime="${work}/runtime"
mkdir -p "${runtime}"
touch "${runtime}/bus"
mimeapps="${work}/postinst-mimeapps.list"
: > "${mimeapps}"

run_postinst() {
  : > "${ENV_LOG}"
  : > "${LAUNCH_LOG}"
  sh "${postinst}" "$@"
}

assert_launched() {
  local label="$1"
  grep -qFx "XAUTHORITY=${FAKE_XAUTHORITY}" "${ENV_LOG}" || {
    echo "ASSERT: ${label} split XAUTHORITY or did not pass it" >&2
    cat "${ENV_LOG}" >&2
    exit 1
  }
  if [[ ! -s "${LAUNCH_LOG}" ]]; then
    echo "ASSERT: ${label} did not start Inspector" >&2
    exit 1
  fi
}

assert_not_launched() {
  local label="$1"
  if [[ -s "${LAUNCH_LOG}" ]]; then
    echo "ASSERT: ${label} started Inspector" >&2
    cat "${LAUNCH_LOG}" >&2
    exit 1
  fi
}

export SUDO_USER=inspectoruser
export TITANIUM_POSTINST_RUNTIME_DIR="${runtime}"
export TITANIUM_PRERM_MIMEAPPS="${mimeapps}"

echo 1 > "${TITANIUM_UPGRADE_RELAUNCH_MARKER}"
run_postinst configure 8.0.11 || { echo "ASSERT: postinst upgrade failed" >&2; exit 1; }
assert_launched "upgrade with a live Inspector"
if [[ -e "${TITANIUM_UPGRADE_RELAUNCH_MARKER}" ]]; then
  echo "ASSERT: postinst left the relaunch marker in place" >&2
  exit 1
fi

echo 1 > "${TITANIUM_UPGRADE_RELAUNCH_MARKER}"
TITANIUM_SKIP_POSTINSTALL_LAUNCH=1 run_postinst configure 8.0.11 || {
  echo "ASSERT: postinst upgrade with skip failed" >&2
  exit 1
}
assert_not_launched "upgrade with TITANIUM_SKIP_POSTINSTALL_LAUNCH"
if [[ -e "${TITANIUM_UPGRADE_RELAUNCH_MARKER}" ]]; then
  echo "ASSERT: skipped upgrade left the relaunch marker" >&2
  exit 1
fi

run_postinst configure 8.0.11 || { echo "ASSERT: quiet upgrade failed" >&2; exit 1; }
assert_not_launched "upgrade when Inspector was not running"

run_postinst configure || { echo "ASSERT: fresh postinst failed" >&2; exit 1; }
assert_launched "fresh install"

echo 1 > "${TITANIUM_UPGRADE_RELAUNCH_MARKER}"
run_postinst 2 || { echo "ASSERT: rpm upgrade postinst failed" >&2; exit 1; }
assert_launched "rpm upgrade"

echo "inspector-prerm ok"
