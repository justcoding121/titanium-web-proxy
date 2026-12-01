#!/usr/bin/env bash
# deb/rpm CLI package upgrade then remove (expects PREV_* packages from a published release).
#
# Usage:
#   cli-package-lifecycle.sh deb <prev.deb> <candidate.deb> <rid> [proof.json]
#   cli-package-lifecycle.sh rpm <prev.rpm> <candidate.rpm> <rid> [proof.json]
#   cli-package-lifecycle.sh --self-test
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../../.." && pwd)"

self_test() {
  bash -n "$0"
  echo "cli-package-lifecycle self-test ok"
}

if [[ "${1:-}" == "--self-test" ]]; then
  self_test
  exit 0
fi

kind="${1:?deb or rpm}"
shift
prev="${1:?prev package}"
candidate="${2:?candidate package}"
rid="${3:?rid}"
proof="${4:-}"

prev="$(cd "$(dirname "$prev")" && pwd)/$(basename "$prev")"
candidate="$(cd "$(dirname "$candidate")" && pwd)/$(basename "$candidate")"

if [[ ! -f "$prev" || ! -f "$candidate" ]]; then
  echo "ASSERT: prev or candidate package missing" >&2
  exit 1
fi

deb_version_file() { dpkg-deb -f "$1" Version 2>/dev/null; }
rpm_version_file() { rpm -qp --queryformat '%{VERSION}' "$1" 2>/dev/null; }

append_proof() {
  local phase="$1" from_v="$2" to_v="$3" after_v="$4" restored="$5"
  [[ -n "$proof" ]] || return 0
  bash "$here/append-lifecycle-proof.sh" "$proof" cli "$rid" "$kind" "$phase" \
    "$from_v" "$to_v" "$after_v" "$restored"
}

# titanium service install requires a config file; without one it always fails and the unit
# assertions below would silently never run.
write_service_config() {
  local cfg="$1"
  sudo mkdir -p "$(dirname "$cfg")"
  sudo tee "$cfg" >/dev/null <<'YAML'
schemaVersion: "7.0"
listeners:
  - host: "127.0.0.1"
    port: 18765
    decryptSsl: false
YAML
}

case "$kind" in
  deb)
    from_v="$(deb_version_file "$prev")"
    to_v="$(deb_version_file "$candidate")"
    if [[ -z "$from_v" || -z "$to_v" ]]; then
      echo "ASSERT: could not read deb Version fields" >&2
      exit 1
    fi
    sudo dpkg -i "$prev" >&2 || sudo apt-get install -y -f >&2
    prev_installed="$(dpkg-query -W -f='${Version}' titanium-cli 2>/dev/null || true)"
    if [[ -z "$prev_installed" ]]; then
      echo "ASSERT: titanium-cli not registered after prev deb install" >&2
      exit 1
    fi

    # The published "previous" release is the newest stable, which can be NEWER than the beta
    # being built. Installing an older package over it is a downgrade: dpkg refuses, apt -f
    # restores, and the running prerm belongs to the stable package, not the candidate. In that
    # case the upgrade/uninstall unit assertions below would be testing the wrong package's
    # script, so only the version-independent checks run.
    newer_than_candidate=0
    if dpkg --compare-versions "$prev_installed" gt "$to_v"; then
      newer_than_candidate=1
      echo "note: previous stable $prev_installed is newer than candidate $to_v; a downgrade is not an upgrade test" >&2
    fi

    # Install the service with the PREV package, before the upgrade, so the upgrade has
    # something to destroy. This is the case the prerm upgrade guard exists for.
    service_unit=""
    if [[ "$newer_than_candidate" -eq 0 ]] && command -v systemctl >/dev/null 2>&1; then
      write_service_config /etc/titanium/smoke.yaml
      if sudo /opt/titanium-cli/titanium service install -c /etc/titanium/smoke.yaml --no-start >&2; then
        if [[ ! -f /etc/systemd/system/titanium.service ]]; then
          echo "ASSERT: service install did not write /etc/systemd/system/titanium.service" >&2
          exit 1
        fi
        service_unit=/etc/systemd/system/titanium.service
      elif [[ "${GITHUB_ACTIONS:-}" == "true" ]]; then
        echo "ASSERT: service install failed (it must work on a CI runner with systemd)" >&2
        exit 1
      else
        echo "note: service install unavailable in this environment; skipping unit assertion" >&2
      fi
    fi

    sudo dpkg -i "$candidate" >&2 || sudo apt-get install -y -f >&2
    installed="$(dpkg-query -W -f='${Version}' titanium-cli)"
    if [[ "$installed" != "$to_v" ]]; then
      echo "ASSERT: dpkg-query version '$installed' != candidate '$to_v'" >&2
      exit 1
    fi
    test -x /opt/titanium-cli/titanium
    /opt/titanium-cli/titanium version >&2

    # The upgrade guard: an apt/dpkg upgrade must keep the service the user installed.
    if [[ -n "$service_unit" && ! -f "$service_unit" ]]; then
      echo "ASSERT: CLI deb upgrade removed $service_unit" >&2
      exit 1
    fi
    if [[ -n "$service_unit" ]] && ! systemctl is-enabled titanium.service >/dev/null 2>&1; then
      echo "ASSERT: CLI deb upgrade disabled titanium.service" >&2
      exit 1
    fi

    # Reinstall the candidate: the installed package's own prerm runs with 'upgrade', which is
    # the path an in-app 'titanium update' takes and the one the broken regex used to miss.
    sudo dpkg -i "$candidate" >&2 || sudo apt-get install -y -f >&2
    if [[ -n "$service_unit" && ! -f "$service_unit" ]]; then
      echo "ASSERT: CLI deb reinstall removed $service_unit" >&2
      exit 1
    fi
    if [[ -n "$service_unit" ]] && ! systemctl is-enabled titanium.service >/dev/null 2>&1; then
      echo "ASSERT: CLI deb reinstall disabled titanium.service" >&2
      exit 1
    fi

    append_proof upgrade "$from_v" "$to_v" "$installed" false

    # The candidate's own prerm, run directly against a real installed unit. This is the
    # guarantee that matters and it holds whether or not the publish "prev" happened to be
    # newer: an unguarded prerm deletes a live service unit on upgrade, and a guarded one
    # only removes it on erase. cli-prerm-units.sh covers removal as a unit; this proves the
    # script *inside the built package* carries that guard.
    pkg_prerm="$(dpkg-deb --ctrl-tarfile "$candidate" 2>/dev/null | tar -xO ./preun 2>/dev/null || true)"
    if [[ -z "$pkg_prerm" ]]; then
      pkg_prerm="$(dpkg-deb --ctrl-tarfile "$candidate" 2>/dev/null | tar -xO ./prerm 2>/dev/null || true)"
    fi
    if [[ -z "$pkg_prerm" ]]; then
      echo "ASSERT: candidate .deb ships no preun/prerm script" >&2
      exit 1
    fi
    printf '%s\n' "$pkg_prerm" | grep -q 'remove|purge|0' \
      || { echo "ASSERT: candidate prerm has no upgrade guard (deb remove/purge, rpm 0)" >&2; exit 1; }
    # The pattern lives inside `grep -qE '^ExecStart=...'`, so it is not at the start of a line:
    # match the anchored regex as it appears in the script rather than requiring a line-initial
    # '^ExecStart=', which would never be true and made this assert always fail.
    printf '%s\n' "$pkg_prerm" | grep -qF '^ExecStart=.*/opt/titanium-cli/' \
      || { echo "ASSERT: candidate prerm ExecStart predicate is not anchored on the CLI path" >&2; exit 1; }

    sudo dpkg -r titanium-cli >&2
    if [[ -x /opt/titanium-cli/titanium ]]; then
      echo "ASSERT: CLI deb left /opt/titanium-cli/titanium after dpkg -r" >&2
      exit 1
    fi
    # Only meaningful when the removal ran the candidate's prerm. On a downgrade the stable
    # package's script did the removal, and asserting on it would be testing 8.0.9, not this build.
    if [[ "$newer_than_candidate" -eq 0 && -n "$service_unit" && -f "$service_unit" ]]; then
      echo "ASSERT: CLI deb left $service_unit pointing at a removed binary" >&2
      exit 1
    fi
    sudo rm -rf /etc/titanium
    append_proof uninstall "$from_v" "$to_v" "" true
    echo "cli deb package lifecycle ok ($from_v -> $to_v, removed)"
    ;;
  rpm)
    from_v="$(rpm_version_file "$prev")"
    to_v="$(rpm_version_file "$candidate")"
    if [[ -z "$from_v" || -z "$to_v" ]]; then
      echo "ASSERT: could not read rpm VERSION fields" >&2
      exit 1
    fi
    stage="$(mktemp -d)"
    # Distinct names: prev and candidate share basename Titanium.Cli-<rid>.rpm.
    cp -f "$prev" "$stage/prev.rpm"
    cp -f "$candidate" "$stage/candidate.rpm"

    # fpm only emits a %preun when the build passed --before-remove. Without one, rpm upgrades
    # and erases leave the service units behind and the assertions below prove nothing.
    if command -v rpm >/dev/null 2>&1; then
      if ! rpm -qp --scripts "$stage/candidate.rpm" 2>/dev/null | grep -q preuninstall; then
        echo "ASSERT: candidate rpm has no preun script" >&2
        exit 1
      fi
    else
      docker run --rm -v "$stage:/pkg:ro" "fedora:41" \
        bash -c "rpm -qp --scripts /pkg/candidate.rpm | grep -q preuninstall \
          || { echo 'ASSERT: candidate rpm has no preun script' >&2; exit 1; }"
    fi

    docker run --rm -v "$stage:/pkg:ro" "fedora:41" \
      bash -c "set -euo pipefail
        dnf install -y -q libicu /pkg/prev.rpm
        prev_i=\$(rpm -q --queryformat '%{VERSION}' titanium-cli)
        test -n \"\$prev_i\"
        dnf install -y -q /pkg/candidate.rpm
        want='$to_v'
        got=\$(rpm -q --queryformat '%{VERSION}' titanium-cli)
        test \"\$got\" = \"\$want\"
        test -x /opt/titanium-cli/titanium
        /opt/titanium-cli/titanium version
        # No systemd in this container, so write the units by hand: the prerm matches on the
        # ExecStart content, which is exactly what a real 'titanium service install' writes.
        # fedora:41 does not ship /etc/systemd/system, so the redirect would fail under set -e
        # ("No such file or directory") before the prerm was ever exercised.
        mkdir -p /etc/systemd/system
        printf '[Service]\nExecStart=/opt/titanium-cli/titanium run -c /etc/titanium/x.yaml --service\n' > /etc/systemd/system/titanium.service
        printf '[Service]\nExecStart=/usr/bin/other\n' > /etc/systemd/system/other.service
        dnf reinstall -y -q /pkg/candidate.rpm
        test -f /etc/systemd/system/titanium.service || { echo 'ASSERT: rpm upgrade removed the unit' >&2; exit 1; }
        test -f /etc/systemd/system/other.service || { echo 'ASSERT: rpm upgrade removed an unrelated unit' >&2; exit 1; }
        rpm -e titanium-cli
        test ! -x /opt/titanium-cli/titanium
        test ! -f /etc/systemd/system/titanium.service || { echo 'ASSERT: rpm -e left the unit' >&2; exit 1; }
        test -f /etc/systemd/system/other.service || { echo 'ASSERT: rpm -e removed an unrelated unit' >&2; exit 1; }
        echo \"cli rpm package lifecycle ok ($from_v -> $to_v, removed)\""
    append_proof upgrade "$from_v" "$to_v" "$to_v" false
    append_proof uninstall "$from_v" "$to_v" "" true
    ;;
  *)
    echo "ASSERT: unknown kind $kind (deb|rpm)" >&2
    exit 1
    ;;
esac