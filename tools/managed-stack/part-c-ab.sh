#!/usr/bin/env bash
# Sub-plan 11 Part C: paired, alternated A/B of one reverse-proxy row with packet and syscall counters.
#
#   part-c-ab.sh OUT PAIRS
#
# Environment:
#   PROBE_A / PROBE_B   RpsLoadProbe executables for the two sides (A = baseline, B = candidate).
#                       They may be the same file when the sides differ only by ENV_A / ENV_B.
#   ENV_A / ENV_B       space separated KEY=VALUE pairs exported for that side only (default empty)
#   MODE                probe mode (default reverse-http1-tls); MODE_A / MODE_B override it per side
#                       (for example MODE_B=<the native-peer probe mode> ARGS_B= to pair against the native peer)
#   PROBE_ARGS          extra probe arguments for both sides (default --managed-stack); ARGS_A / ARGS_B override it
#   COUNTERS            0 = RPS run, /proc/net/snmp only (default); 1 = also `perf stat` on the proxy
#                       tree for the same window (the tracepoints cost time, so RPS comes from COUNTERS=0)
#   DUR / WARM / COOL   measure seconds (20), warm-up seconds (5), idle gap between runs (8)
#
# Each run starts the probe, waits for its `measure c=32` line, then reads TCP OutSegs/InSegs for exactly
# DUR seconds (and perf stat when COUNTERS=1). The request count for the same window comes from the CSV.
# Order alternates per pair (A,B then B,A) so linear drift cancels. Output: OUT/pair-NN/<A|B>/...
# Analyse with tools/managed-stack/part-c-analyze.py OUT.
set -uo pipefail
export PATH="$HOME/.dotnet:$PATH"
export DOTNET_ROOT="$HOME/.dotnet"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

OUT="${1:?usage: part-c-ab.sh OUT PAIRS}"
PAIRS="${2:?usage: part-c-ab.sh OUT PAIRS}"
PROBE_A="${PROBE_A:?PROBE_A}"
PROBE_B="${PROBE_B:?PROBE_B}"
ENV_A="${ENV_A:-}"
ENV_B="${ENV_B:-}"
MODE="${MODE:-reverse-http1-tls}"
PROBE_ARGS="${PROBE_ARGS---managed-stack}"
MODE_A="${MODE_A-$MODE}"; MODE_B="${MODE_B-$MODE}"
ARGS_A="${ARGS_A-$PROBE_ARGS}"; ARGS_B="${ARGS_B-$PROBE_ARGS}"
COUNTERS="${COUNTERS:-0}"
DUR="${DUR:-20}"
WARM="${WARM:-5}"
COOL="${COOL:-8}"
CONC=32

mkdir -p "$OUT"; OUT="$(cd "$OUT" && pwd)"
say() { echo "[$(date +%H:%M:%S)] $*" | tee -a "$OUT/session.log"; }

{
  echo "host=$(hostname) kernel=$(uname -r) nproc=$(nproc)"
  echo "governor=$(cat /sys/devices/system/cpu/cpu0/cpufreq/scaling_governor)"
  echo "perf_event_paranoid=$(cat /proc/sys/kernel/perf_event_paranoid)"
  echo "probe_a=$PROBE_A env_a=[$ENV_A]"
  echo "probe_b=$PROBE_B env_b=[$ENV_B]"
  echo "mode_a=$MODE_A args_a=[$ARGS_A] mode_b=$MODE_B args_b=[$ARGS_B] counters=$COUNTERS dur=$DUR warm=$WARM pairs=$PAIRS"
  echo "TITANIUM_SOAK_SECONDS=${TITANIUM_SOAK_SECONDS:-<unset>}"
  echo "started=$(date -Is)"
} > "$OUT/guards.txt"

tree_pids() {
  local p="$1" kids k
  echo "$p"
  kids="$(pgrep -P "$p" 2>/dev/null || true)"
  for k in $kids; do tree_pids "$k"; done
}

snmp() { # -> "OutSegs InSegs RetransSegs"
  awk '/^Tcp:/ { if (!h) { for (i = 1; i <= NF; i++) c[$i] = i; h = 1 } else { print $c["OutSegs"], $c["InSegs"], $c["RetransSegs"] } }' /proc/net/snmp
}

run_one() { # SIDE PROBE ENVSTR DIR MODE ARGS
  local side="$1" probe="$2" envstr="$3" dir="$4" mode="$5" pargs="$6"
  mkdir -p "$dir"
  # shellcheck disable=SC2086
  env $envstr "$probe" --ramp --mode "$mode" --concurrency "$CONC" --warmup-sec "$WARM" --duration-sec "$DUR" \
    --repeats 1 --no-stop-on-slo-fail --results-dir "$dir/csv" $pargs > "$dir/probe.log" 2>&1 &
  local ppid=$! n=0
  while ! grep -q "attach: split" "$dir/probe.log" 2>/dev/null; do
    kill -0 "$ppid" 2>/dev/null || { say "$side: probe died before attach"; return 1; }
    sleep 0.5; n=$((n + 1)); [ "$n" -gt 400 ] && { say "$side: attach timeout"; kill "$ppid"; return 1; }
  done
  local proxy
  proxy="$(sed -n 's/.*proxy pid=\([0-9]*\).*/\1/p' "$dir/probe.log" | head -1)"
  n=0
  while ! grep -q "measure c=$CONC" "$dir/probe.log" 2>/dev/null; do
    kill -0 "$ppid" 2>/dev/null || { say "$side: probe died before measure"; return 1; }
    sleep 0.02; n=$((n + 1)); [ "$n" -gt 40000 ] && { say "$side: measure timeout"; kill "$ppid"; return 1; }
  done
  local s0 s1 t0 t1
  s0="$(snmp)"; t0="$(date +%s.%N)"
  if [ "$COUNTERS" = 1 ]; then
    local pids
    pids="$(tree_pids "$proxy" | sort -un | paste -sd, -)"
    sudo -n perf stat -p "$pids" -x, -e 'raw_syscalls:sys_enter' -e 'syscalls:sys_enter_recvfrom' \
      -e 'syscalls:sys_enter_sendto' -e 'syscalls:sys_enter_epoll_wait' -e 'syscalls:sys_enter_futex' \
      -- sleep "$DUR" > "$dir/perf-stat.csv" 2>&1
  else
    sleep "$DUR"
  fi
  s1="$(snmp)"; t1="$(date +%s.%N)"
  { echo "before $s0"; echo "after $s1"; echo "wall $(echo "$t1 - $t0" | bc)"; } > "$dir/snmp.txt"
  wait "$ppid" 2>/dev/null
  local rc=$?
  say "$side done rc=$rc"
  return 0
}

for pair in $(seq 1 "$PAIRS"); do
  if [ $((pair % 2)) -eq 1 ]; then order="A B"; else order="B A"; fi
  for side in $order; do
    if [ "$side" = A ]; then probe="$PROBE_A"; e="$ENV_A"; m="$MODE_A"; a="$ARGS_A"; else probe="$PROBE_B"; e="$ENV_B"; m="$MODE_B"; a="$ARGS_B"; fi
    say "pair $pair side $side"
    run_one "$side" "$probe" "$e" "$OUT/pair-$(printf '%02d' "$pair")/$side" "$m" "$a"
    sleep "$COOL"
  done
done
say "session done"
