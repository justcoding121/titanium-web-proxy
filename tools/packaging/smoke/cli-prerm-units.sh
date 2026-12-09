#!/usr/bin/env bash
# Unit test for tools/packaging/linux/cli-prerm.sh.
# Runs the real script against a fake unit directory and a fake systemctl, so an upgrade
# guard or a broken predicate actually fails here. No systemd and no root needed.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../linux/cli-prerm.sh"

if [[ ! -f "${script}" ]]; then
  echo "ASSERT: cli-prerm.sh missing" >&2
  exit 1
fi

# The workflow calls this with --self-test for consistency with the other smoke scripts;
# this script has no network or image dependency, so it just runs.
if [[ "${1:-}" == "--self-test" ]]; then
  shift
fi

work="$(mktemp -d)"
trap 'rm -rf "${work}"' EXIT

mkdir -p "${work}/bin" "${work}/home"

# Fake systemctl: record the arguments so the test can prove units were disabled.
cat > "${work}/bin/systemctl" <<'EOF'
#!/usr/bin/env bash
echo "$*" >> "${SYSTEMCTL_LOG}"
EOF
chmod +x "${work}/bin/systemctl"
export SYSTEMCTL_LOG="${work}/systemctl.log"
: > "${SYSTEMCTL_LOG}"

# Fake sudo / runuser. The script prefers runuser -u user -- command.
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

export PATH="${work}/bin:${PATH}"
export TITANIUM_PRERM_SYSTEMCTL="${work}/bin/systemctl"
export TITANIUM_PRERM_SYSTEM_UNIT_DIR="${work}/system"
export TITANIUM_PRERM_USERS=""

seed() {
  rm -rf "${work}/system"
  mkdir -p "${work}/system"
  cat > "${work}/system/titanium.service" <<'EOF'
[Service]
ExecStart=/opt/titanium-cli/titanium run -c /etc/titanium/config.json --service
EOF
  # A quoted ExecStart must still match.
  cat > "${work}/system/quoted.service" <<'EOF'
[Service]
ExecStart="/opt/titanium-cli/titanium" --service
EOF
  cat > "${work}/system/other.service" <<'EOF'
[Service]
ExecStart=/usr/bin/something-else --flag
EOF
  : > "${SYSTEMCTL_LOG}"
}

for arg in upgrade 1 failed-upgrade; do
  seed
  bash "${script}" "${arg}" || { echo "ASSERT: cli-prerm exited non-zero for '${arg}'" >&2; exit 1; }
  for unit in titanium.service quoted.service other.service; do
    [[ -f "${work}/system/${unit}" ]] || {
      echo "ASSERT: '${arg}' removed ${unit}; an upgrade must keep service units" >&2
      exit 1
    }
  done
  if grep -q disable "${SYSTEMCTL_LOG}"; then
    echo "ASSERT: '${arg}' disabled a unit; an upgrade must keep service units" >&2
    cat "${SYSTEMCTL_LOG}" >&2
    exit 1
  fi
done

for arg in remove purge 0; do
  seed
  bash "${script}" "${arg}" || { echo "ASSERT: cli-prerm exited non-zero for '${arg}'" >&2; exit 1; }
  for unit in titanium.service quoted.service; do
    [[ ! -e "${work}/system/${unit}" ]] || {
      echo "ASSERT: '${arg}' left ${unit} behind" >&2
      exit 1
    }
  done
  [[ -f "${work}/system/other.service" ]] || {
    echo "ASSERT: '${arg}' removed an unrelated unit" >&2
    exit 1
  }
  for unit in titanium.service quoted.service; do
    grep -q "disable --now ${unit}" "${SYSTEMCTL_LOG}" || {
      echo "ASSERT: '${arg}' did not disable ${unit}" >&2
      cat "${SYSTEMCTL_LOG}" >&2
      exit 1
    }
  done
  if grep -q "other.service" "${SYSTEMCTL_LOG}"; then
    echo "ASSERT: '${arg}' touched an unrelated unit" >&2
    exit 1
  fi
done

# A dangling enablement symlink must not survive either.
seed
mkdir -p "${work}/system/multi-user.target.wants"
ln -sf "${work}/system/titanium.service" "${work}/system/multi-user.target.wants/titanium.service"
bash "${script}" remove || { echo "ASSERT: cli-prerm failed with an enabled unit" >&2; exit 1; }
[[ ! -e "${work}/system/multi-user.target.wants/titanium.service" ]] || {
  echo "ASSERT: the enablement symlink survived removal" >&2
  exit 1
}

echo "cli-prerm ok"
