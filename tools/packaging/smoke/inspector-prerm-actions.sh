#!/usr/bin/env bash
# Unit test for tools/packaging/linux/deb-prerm.sh.
# Runs the real script against a stub Inspector binary so the upgrade guard is proved:
# an upgrade must only clear the proxy, while a removal also untrusts the root CA.
# No systemd, no root, and no real desktop session needed.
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

# Fake sudo: drop -u <user> and -H, then run the rest.
cat > "${work}/bin/sudo" <<'EOF'
#!/usr/bin/env bash
while [[ $# -gt 0 ]]; do
  case "$1" in
    -H) shift ;;
    -u) shift 2 ;;
    *) break ;;
  esac
done
exec "$@"
EOF
chmod +x "${work}/bin/sudo"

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

echo "inspector-prerm ok"
