#!/usr/bin/env bash
# Sub-plan 11 Part C: the three arms on one build and one box, paired against the managed arm.
#   A = Titanium managed TlsStream (--managed-stack)
#   B = native peer (peer probe mode), then B = Titanium on the platform SslStream
# part-c-ab.sh alternates the order per pair, so drift cancels inside each pair.
#
#   PEER_MODE=<native-peer probe mode> part-c-arms.sh OUT PROBE [PAIRS]
set -uo pipefail
OUT="${1:?usage: PEER_MODE=<mode> part-c-arms.sh OUT PROBE [PAIRS]}"
PROBE="${2:?PROBE}"
PAIRS="${3:-5}"
PEER_MODE="${PEER_MODE:?PEER_MODE (the native-peer probe mode)}"
HERE="$(cd "$(dirname "$0")" && pwd)"
mkdir -p "$OUT"
PROBE_A="$PROBE" PROBE_B="$PROBE" MODE_B="$PEER_MODE" ARGS_B="" COUNTERS=0 \
  bash "$HERE/part-c-ab.sh" "$OUT/managed-vs-peer" "$PAIRS"
PROBE_A="$PROBE" PROBE_B="$PROBE" ARGS_B="" COUNTERS=0 \
  bash "$HERE/part-c-ab.sh" "$OUT/managed-vs-platform" "$PAIRS"
echo "arms done" | tee "$OUT/DONE"
