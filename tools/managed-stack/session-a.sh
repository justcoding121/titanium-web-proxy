#!/usr/bin/env bash
# Sub-plan 11 Part A: three arms on one box in one session, plus syscall counts and recvfrom
# attribution. Diagnosis only; nothing here changes product behaviour.
#
#   arm P  nginx-reverse-http1-tls               native peer on the same wire        (floor)
#   arm S  reverse-http1-tls                     Titanium, platform SslStream
#   arm M  reverse-http1-tls --managed-stack      Titanium, managed TlsStream
#
# Load shape: reverse H1 TLS terminate -> H1 cleartext, tiny keep-alive GET, c=32, loopback only.
#
#   ROOT/profile/<arm>   profile-arm.sh raw capture (perf.data.gz, nettrace, counters, CSV)
#   ROOT/counts/<arm>    perf stat on the proxy tree, exactly one measure window
#   ROOT/attr/<arm>      paired enter/exit recvfrom record (proportions), call-graph record
#                        (call sites), ss/fd snapshots and tid map (leg mapping)
#
# PHASE=profile|count|attr|all (default all).
# Requires: nginx on PATH, perf, sudo -n, dotnet on PATH via $HOME/.dotnet.
set -uo pipefail
export PATH="$HOME/.dotnet:$PATH"
export DOTNET_ROOT="$HOME/.dotnet"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

ROOT="${1:?usage: session-a.sh ROOT}"
REPO="${REPO:-$HOME/work/twp}"
PROBE="$REPO/tools/RpsLoadProbe/bin/Release/net10.0/RpsLoadProbe"
PROFILE="$REPO/tools/RpsLoadProbe/profile-arm.sh"
CONC=32
PHASE="${PHASE:-all}"

mkdir -p "$ROOT"; ROOT="$(cd "$ROOT" && pwd)"
say() { echo "[$(date +%H:%M:%S)] $*" | tee -a "$ROOT/session.log"; }

{
  echo "host=$(hostname) kernel=$(uname -r) nproc=$(nproc)"
  echo "governor=$(cat /sys/devices/system/cpu/cpu0/cpufreq/scaling_governor)"
  echo "perf_event_paranoid=$(cat /proc/sys/kernel/perf_event_paranoid)"
  echo "kptr_restrict=$(cat /proc/sys/kernel/kptr_restrict)"
  echo "dotnet_sdk=$("$HOME/.dotnet/dotnet" --version)"
  echo "dotnet_runtimes=$("$HOME/.dotnet/dotnet" --list-runtimes | tr '\n' ';')"
  echo "nginx=$(nginx -v 2>&1)"
  echo "nginx_pkgs=$(dpkg-query -W -f='${Package}=${Version} ' nginx nginx-common 2>/dev/null)"
  echo "nginx_path=$(command -v nginx)"
  echo "git_head=$(cd "$REPO" && git rev-parse HEAD)"
  echo "git_status=$(cd "$REPO" && git status --porcelain | paste -sd';' -)"
  echo "probe_build=$(stat -c %y "$PROBE")"
  echo "TITANIUM_SOAK_SECONDS=${TITANIUM_SOAK_SECONDS:-<unset>}"
  echo "started=$(date -Is)"
} > "$ROOT/guards.txt"

tree_pids() {
  local p="$1" kids k
  echo "$p"
  kids="$(pgrep -P "$p" 2>/dev/null || true)"
  for k in $kids; do tree_pids "$k"; done
}

start_probe() { # DIR MODE DURATION [probe args...]
  local dir="$1" mode="$2" dur="$3"; shift 3
  mkdir -p "$dir"
  "$PROBE" --ramp --mode "$mode" --concurrency "$CONC" --warmup-sec 5 --duration-sec "$dur" \
    --repeats 1 --no-stop-on-slo-fail --results-dir "$dir/csv" "$@" > "$dir/probe.log" 2>&1 &
  PROBE_PID=$!
}

wait_attach() { # DIR -> proxy pid
  local dir="$1" n=0
  while ! grep -q "attach: split" "$dir/probe.log" 2>/dev/null; do
    kill -0 "$PROBE_PID" 2>/dev/null || return 1
    sleep 0.5; n=$((n + 1)); [ "$n" -gt 400 ] && return 1
  done
  sed -n 's/.*proxy pid=\([0-9]*\).*/\1/p' "$dir/probe.log" | head -1
}

wait_measure() { # DIR [POLL]
  local dir="$1" step="${2:-0.02}" n=0
  while ! grep -q "measure c=$CONC" "$dir/probe.log" 2>/dev/null; do
    kill -0 "$PROBE_PID" 2>/dev/null || return 1
    sleep "$step"; n=$((n + 1)); [ "$n" -gt 40000 ] && return 1
  done
  return 0
}

run_profile() { # NAME MODE [probe args...]
  local name="$1" mode="$2"; shift 2
  say "profile $name (mode=$mode $*)"
  bash "$PROFILE" --probe "$PROBE" --mode "$mode" --concurrency "$CONC" --capture-sec 20 \
    --warmup-sec 5 --out "$ROOT/profile/$name" "$@" >> "$ROOT/session.log" 2>&1
  say "profile $name rc=$?"
}

# Counters: the perf stat window starts on the measure line and runs for exactly the measure
# duration, so the counted syscalls and the CSV request count describe the same interval.
run_count() { # NAME MODE [probe args...]
  local name="$1" mode="$2"; shift 2
  local dir="$ROOT/counts/$name" DUR=20
  mkdir -p "$dir"
  say "count $name (mode=$mode $*)"
  start_probe "$dir" "$mode" "$DUR" "$@"
  wait_attach "$dir" > /dev/null || { say "count $name: attach failed"; return 1; }
  sleep 2
  local proxy pids
  proxy="$(sed -n 's/.*proxy pid=\([0-9]*\).*/\1/p' "$dir/probe.log" | head -1)"
  pids="$(tree_pids "$proxy" | sort -un | paste -sd, -)"
  echo "proxy=$proxy pids=$pids" > "$dir/pids.txt"
  wait_measure "$dir" 0.02 || { say "count $name: measure never started"; return 1; }
  local t0 t1
  t0="$(date +%s.%N)"
  sudo -n perf stat -p "$pids" -x, -e 'raw_syscalls:sys_enter' -e 'syscalls:sys_enter_recvfrom' \
    -e 'syscalls:sys_enter_sendto' -e 'syscalls:sys_enter_read' -e 'syscalls:sys_enter_write' \
    -e 'syscalls:sys_enter_epoll_wait' -e 'syscalls:sys_enter_futex' \
    -- sleep "$DUR" > "$dir/perf-stat.csv" 2>&1
  t1="$(date +%s.%N)"
  printf 'duration_arg=%s\nt_start=%s\nt_end=%s\nwall_sec=%s\n' "$DUR" "$t0" "$t1" \
    "$(echo "$t1 - $t0" | bc)" > "$dir/window.txt"
  wait "$PROBE_PID" 2>/dev/null
  say "count $name done"
}

# Attribution. Two records on purpose:
#   io.data     enter+exit in one pass, no call graph -> exact fd/size/flags/return, no drops
#   stack.data  enter with --call-graph fp            -> call-site labels (drops are harmless)
run_attr() { # NAME MODE [probe args...]
  local name="$1" mode="$2"; shift 2
  local dir="$ROOT/attr/$name"
  mkdir -p "$dir"
  say "attr $name (mode=$mode $*)"
  export DOTNET_PerfMapEnabled=1
  export DOTNET_EnableWriteXorExecute=0

  start_probe "$dir" "$mode" 40 "$@"
  wait_attach "$dir" > /dev/null || { say "attr $name: attach failed"; return 1; }
  sleep 2
  local proxy pids
  proxy="$(sed -n 's/.*proxy pid=\([0-9]*\).*/\1/p' "$dir/probe.log" | head -1)"
  pids="$(tree_pids "$proxy" | sort -un | paste -sd, -)"
  echo "proxy=$proxy pids=$pids" > "$dir/pids.txt"
  wait_measure "$dir" 0.05 || { say "attr $name: measure never started"; return 1; }
  sleep 2

  sudo -n perf record -p "$pids" -e 'syscalls:sys_enter_recvfrom' -e 'syscalls:sys_exit_recvfrom' \
    -m 2048 -o "$dir/io.data" -- sleep 3 > "$dir/io.log" 2>&1
  sudo -n perf script -i "$dir/io.data" > "$dir/io.script.txt" 2>/dev/null

  (
    for i in $(seq 1 20); do
      echo "SNAP $i $(date +%s.%N)"
      echo "LISTEN"; ss -ltnpe 2>/dev/null
      echo "ALL"; ss -tnpe 2>/dev/null
      sleep 0.1
    done
  ) > "$dir/snapshots.txt" 2>&1 &
  local snap=$!
  (
    for i in $(seq 1 10); do
      for p in $(echo "$pids" | tr ',' ' '); do
        for t in /proc/"$p"/task/*; do echo "$(basename "$t") $p"; done
      done
      sleep 0.15
    done
  ) > "$dir/tidmap.txt" 2>/dev/null &
  local tm=$!

  sudo -n perf record -p "$pids" -e 'syscalls:sys_enter_recvfrom' --call-graph fp,64 -m 2048 \
    -o "$dir/stack.data" -- sleep 2 > "$dir/stack.log" 2>&1
  sudo -n perf script -i "$dir/stack.data" > "$dir/stack.script.txt" 2>/dev/null

  kill "$snap" "$tm" 2>/dev/null; wait "$snap" "$tm" 2>/dev/null
  wait "$PROBE_PID" 2>/dev/null
  say "attr $name done"
}

command -v nginx > /dev/null || { say "nginx missing"; exit 1; }

if [ "$PHASE" = all ] || [ "$PHASE" = profile ]; then
  run_profile nginx-platform nginx-reverse-http1-tls
  run_profile twp-platform reverse-http1-tls
  run_profile twp-managed reverse-http1-tls --probe-arg --managed-stack
fi
if [ "$PHASE" = all ] || [ "$PHASE" = count ]; then
  run_count nginx-platform nginx-reverse-http1-tls
  run_count twp-platform reverse-http1-tls
  run_count twp-managed reverse-http1-tls --managed-stack
fi
if [ "$PHASE" = all ] || [ "$PHASE" = attr ]; then
  run_attr nginx-platform nginx-reverse-http1-tls
  run_attr twp-platform reverse-http1-tls
  run_attr twp-managed reverse-http1-tls --managed-stack
fi
say "session done phase=$PHASE"
