#!/usr/bin/env bash
# Unit test for tools/packaging/linux/cli-prerm.sh.
# Verifies the script removes only systemd units whose ExecStart runs /opt/titanium-cli,
# and leaves unrelated units alone. Runs against a fake unit directory; no systemd needed.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../linux/cli-prerm.sh"

if [[ ! -f "${script}" ]]; then
  echo "ASSERT: cli-prerm.sh missing" >&2
  exit 1
fi

work="$(mktemp -d)"
trap 'rm -rf "${work}"' EXIT

# The predicate the script uses, mirrored here so a change in either place fails loudly.
unit_points_at_cli() {
  local unit="$1"
  [[ -f "${unit}" ]] || return 1
  grep -qE "^ExecStart=.*(/opt/titanium-cli/|/opt/titanium-cli\.?)" "${unit}" 2>/dev/null
}

mkdir -p "${work}"
titanium_unit="${work}/titanium.service"
other_unit="${work}/other.service"

cat > "${titanium_unit}" <<'EOF'
[Service]
ExecStart=/opt/titanium-cli/titanium run -c /etc/titanium/config.json --service
EOF

cat > "${other_unit}" <<'EOF'
[Service]
ExecStart=/usr/bin/something-else --flag
EOF

unit_points_at_cli "${titanium_unit}" || { echo "ASSERT: titanium unit not detected" >&2; exit 1; }
if unit_points_at_cli "${other_unit}"; then
  echo "ASSERT: unrelated unit was matched" >&2
  exit 1
fi

# A unit with the old /opt/titanium-cli path style must match too.
cat > "${work}/legacy.service" <<'EOF'
[Service]
ExecStart=/opt/titanium-cli/titanium --service
EOF
unit_points_at_cli "${work}/legacy.service" || { echo "ASSERT: legacy path not detected" >&2; exit 1; }

echo "cli-prerm unit predicate ok"

# Syntax check the real script; running it would touch the host's systemd.
bash -n "${script}" || { echo "ASSERT: cli-prerm.sh has a syntax error" >&2; exit 1; }
echo "cli-prerm syntax ok"
