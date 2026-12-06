#!/usr/bin/env bash
# Sub-plan 11 Part C item 1: per-role Nagle A/B on one build. A = product default (NoDelay on both roles),
# B = TCP_NODELAY off for one role (client-facing, origin-facing, or both). Same probe binary on both sides,
# so the only difference is the environment variable the probe reads.
#
#   part-c-item1.sh OUT PROBE [PAIRS] [COUNTER_PAIRS]
set -uo pipefail
OUT="${1:?usage: part-c-item1.sh OUT PROBE [PAIRS] [COUNTER_PAIRS]}"
PROBE="${2:?PROBE}"
PAIRS="${3:-6}"
CPAIRS="${4:-3}"
HERE="$(cd "$(dirname "$0")" && pwd)"
mkdir -p "$OUT"
for v in client origin both; do
  case "$v" in
    client) E="TWP_RPS_CLIENT_NODELAY=0" ;;
    origin) E="TWP_RPS_ORIGIN_NODELAY=0" ;;
    both)   E="TWP_RPS_CLIENT_NODELAY=0 TWP_RPS_ORIGIN_NODELAY=0" ;;
  esac
  PROBE_A="$PROBE" PROBE_B="$PROBE" ENV_A="" ENV_B="$E" COUNTERS=0 bash "$HERE/part-c-ab.sh" "$OUT/$v/rps" "$PAIRS"
  PROBE_A="$PROBE" PROBE_B="$PROBE" ENV_A="" ENV_B="$E" COUNTERS=1 bash "$HERE/part-c-ab.sh" "$OUT/$v/counters" "$CPAIRS"
done
echo "item1 all done" | tee "$OUT/DONE"
