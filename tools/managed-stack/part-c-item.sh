#!/usr/bin/env bash
# Sub-plan 11 Part C items 2 and 3: baseline build against candidate build on the managed arm, on the
# headline row and on the rows whose writes the item changes.
#
#   part-c-item.sh OUT PROBE_BASE PROBE_CAND [PAIRS] [COUNTER_PAIRS] [ROWS]
#
# ROWS is a space separated subset of: headline large post (default: all three).
#   headline   reverse-http1-tls, tiny keep-alive GET (the Part A row; must not regress)
#   large      the same with a 128 KiB origin response (known length above the 64 KiB coalesce limit, so the
#              headers and the body are separate writes without deferral)
#   post       the same with a 1 KiB POST body and a tiny response (request headers and body on the origin leg)
set -uo pipefail
OUT="${1:?usage: part-c-item.sh OUT PROBE_BASE PROBE_CAND [PAIRS] [COUNTER_PAIRS] [ROWS]}"
BASE="${2:?PROBE_BASE}"
CAND="${3:?PROBE_CAND}"
PAIRS="${4:-6}"
CPAIRS="${5:-3}"
ROWS="${6:-headline large post}"
HERE="$(cd "$(dirname "$0")" && pwd)"
mkdir -p "$OUT"
for row in $ROWS; do
  case "$row" in
    headline) ARGS="--managed-stack" ;;
    large)    ARGS="--managed-stack --response-bytes 131072" ;;
    post)     ARGS="--managed-stack --method POST --request-bytes 1024" ;;
    *) echo "unknown row $row"; exit 2 ;;
  esac
  PROBE_A="$BASE" PROBE_B="$CAND" PROBE_ARGS="$ARGS" COUNTERS=0 bash "$HERE/part-c-ab.sh" "$OUT/$row/rps" "$PAIRS"
  PROBE_A="$BASE" PROBE_B="$CAND" PROBE_ARGS="$ARGS" COUNTERS=1 bash "$HERE/part-c-ab.sh" "$OUT/$row/counters" "$CPAIRS"
done
echo "item done" | tee "$OUT/DONE"
