#!/usr/bin/env bash
# Lint, template, and package the three charts. The packaged appVersion matches
# RELEASE_VERSION exactly, including a prerelease suffix. A beta container
# publish only tags :8.0.12-beta, so a chart that still says 8.0.12 cannot pull.
# Stable keeps Chart.yaml appVersion (beta -> stable does not bump it again).
# Writes SHA256SUMS beside the .tgz files the publish job will push unchanged.
# Usage: helm-static.sh <out-dir>
#        helm-static.sh --self-test
set -euo pipefail

# True when helm package must pass --app-version. Stable releases omit it so
# the Chart.yaml value (the release version itself) is what gets packaged.
release_uses_explicit_app_version() {
  [[ "$1" == *-* ]]
}

# release-tag audits an already published release. The checkout may already be
# the next cut, so a newer Chart.yaml is not a failure there. A candidate build
# (run-artifacts, or any other source) must match exactly.
checkout_chart_acceptable() {
  local chart_ver="$1" expected="$2" source="$3"
  [[ "$source" == "release-tag" || "$chart_ver" == "$expected" ]]
}

self_test() {
  checkout_chart_acceptable 1.0.10 1.0.9 release-tag \
    || { echo "ASSERT: release-tag rejected a newer checkout chart" >&2; exit 1; }
  if checkout_chart_acceptable 1.0.10 1.0.9 run-artifacts; then
    echo "ASSERT: mismatched candidate chart stayed green" >&2
    exit 1
  fi
  checkout_chart_acceptable 1.0.10 1.0.10 run-artifacts \
    || { echo "ASSERT: matching candidate chart was rejected" >&2; exit 1; }
  release_uses_explicit_app_version 8.0.12-beta \
    || { echo "ASSERT: beta must package appVersion 8.0.12-beta" >&2; exit 1; }
  if release_uses_explicit_app_version 8.0.12; then
    echo "ASSERT: stable must keep Chart.yaml appVersion" >&2
    exit 1
  fi
  echo "helm-static self-test ok"
}

assert_published_chart() {
  local expected="$1"
  local tag="${RELEASE_TAG:-}"
  if [[ -z "$tag" || "$tag" == "null" ]]; then
    tag="$(gh api "repos/${GITHUB_REPOSITORY}/releases" \
      --jq '[.[] | select(.prerelease==true)][0].tag_name' 2>/dev/null || true)"
  fi
  if [[ -z "$tag" || "$tag" == "null" ]]; then
    echo "ASSERT: no published release to check chart $expected" >&2
    exit 1
  fi
  local name="titanium-${expected}.tgz"
  local found=""
  if command -v gh >/dev/null 2>&1; then
    found="$(gh release view "$tag" --json assets --jq '.assets[].name' 2>/dev/null | grep -Fx "$name" || true)"
  fi
  if [[ -z "$found" ]]; then
    echo "ASSERT: $tag is missing $name" >&2
    exit 1
  fi
  echo "published $name is on $tag"
}

if [[ "${1:-}" == "--self-test" ]]; then
  self_test
  exit 0
fi

out="${1:?out dir}"
version="${RELEASE_VERSION:?RELEASE_VERSION}"
prefix="${version%%-*}"
mkdir -p "$out"
root="$(cd "$(dirname "$0")/../../.." && pwd)"
cd "$root"

lint_one() {
  local chart="$1"
  shift
  helm lint --strict "$chart"
  if [[ "$#" -gt 0 ]]; then
    helm lint --strict "$chart" -f "$1"
    helm template smoke "$chart" -f "$1" >/dev/null
  else
    helm template smoke "$chart" >/dev/null
  fi
}

lint_one deploy/helm/titanium deploy/helm/titanium/ci/smoke-values.yaml
lint_one deploy/helm/titanium-gateway deploy/helm/titanium-gateway/ci/kind-values.yaml
lint_one deploy/helm/titanium-manager deploy/helm/titanium-manager/ci/smoke-values.yaml

# 8.0.N ships chart 1.0.N so a missed bump cannot overwrite the previous OCI chart.
expected_chart="1.0.${prefix##*.}"
for chart_yaml in deploy/helm/titanium/Chart.yaml \
  deploy/helm/titanium-gateway/Chart.yaml \
  deploy/helm/titanium-manager/Chart.yaml; do
  chart_ver="$(awk '/^version:/ { print $2; exit }' "$chart_yaml")"
  if ! checkout_chart_acceptable "$chart_ver" "$expected_chart" "${SOURCE:-}"; then
    echo "ASSERT: $chart_yaml version '$chart_ver' should be $expected_chart for product $prefix" >&2
    exit 1
  fi
done
if [[ "${SOURCE:-}" == "release-tag" ]]; then
  echo "release-tag: checkout chart is not required to match published $expected_chart"
  assert_published_chart "$expected_chart"
fi
# Stable reuses the beta chart semver (8.0.N → 1.0.N). Ignore prerelease
# releases so a GA dry-run/cut does not fail on the beta's titanium-1.0.N.tgz.
# Beta cuts still scan every non-draft release so a missed bump cannot overwrite.
# source=release-tag is a check of an already published release, so the chart
# archive is supposed to be there.
if [[ "${SOURCE:-}" == "release-tag" ]]; then
  echo "skip published-chart overwrite guard (SOURCE=release-tag)"
elif [[ -n "${GH_TOKEN:-}" ]] && command -v gh >/dev/null 2>&1; then
  if [[ "$version" == *-* ]]; then
    jq_filter='[.[] | select(.draft==false) | .assets[].name | select(test("^titanium-[0-9]+\\.[0-9]+\\.[0-9]+\\.tgz$"))][0]'
  else
    jq_filter='[.[] | select(.draft==false and .prerelease==false) | .assets[].name | select(test("^titanium-[0-9]+\\.[0-9]+\\.[0-9]+\\.tgz$"))][0]'
  fi
  published="$(gh api "repos/${GITHUB_REPOSITORY}/releases?per_page=20" \
    --jq "$jq_filter" 2>/dev/null || true)"
  if [[ -n "$published" ]]; then
    published_ver="${published#titanium-}"
    published_ver="${published_ver%.tgz}"
    if [[ "$published_ver" == "$expected_chart" ]]; then
      echo "ASSERT: chart $expected_chart is already on a published GitHub Release ($published)" >&2
      exit 1
    fi
  fi
fi

rm -f "$out"/*.tgz
package_one() {
  local chart="$1"
  if release_uses_explicit_app_version "$version"; then
    helm package "$chart" -d "$out" --app-version "$version"
  else
    helm package "$chart" -d "$out"
  fi
}
package_one deploy/helm/titanium
package_one deploy/helm/titanium-gateway
package_one deploy/helm/titanium-manager

for tgz in "$out"/*.tgz; do
  listing="$(tar -tf "$tgz")"
  member="$(printf '%s\n' "$listing" | awk '/\/Chart.yaml$/ { print; exit }')"
  if [[ -z "$member" ]]; then
    echo "ASSERT: $tgz has no Chart.yaml" >&2
    exit 1
  fi
  chart="$(tar -xOf "$tgz" "$member")"
  app="$(printf '%s\n' "$chart" | awk '/^appVersion:/ { gsub(/"/, "", $2); print $2; exit }')"
  # Exact match: a beta tarball must say 8.0.12-beta, not the stable Chart.yaml value.
  if [[ "$app" != "$version" ]]; then
    echo "ASSERT: $(basename "$tgz") appVersion '$app' != release $version" >&2
    exit 1
  fi
done

(
  cd "$out"
  : > SHA256SUMS
  for tgz in *.tgz; do
    if command -v sha256sum >/dev/null 2>&1; then
      sha256sum "$tgz" >> SHA256SUMS
    else
      shasum -a 256 "$tgz" >> SHA256SUMS
    fi
  done
)

echo "packaged charts for $version (appVersion $version)"
ls -la "$out"
