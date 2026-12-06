#!/usr/bin/env bash
# Paired platform/managed A/B of one HTTP/3 arm at c=64, with UDP packet metrics.
#
#   b2-ab.sh OUT ARM PAIRS
#
# ARM is a probe mode such as reverse-http1-plain-to-http3, reverse-h2c-to-h3,
# reverse-http3-cleartext or reverse-http3-to-h2c.
#
# For every run this records the probe's own rps line, /proc/net/snmp6 UDP counters read over
# exactly the measure window, and a tcpdump packet-size histogram for a short slice of that
# window (the slice is not used for the datagram count, only for the size distribution).
set -uo pipefail
export PATH="$HOME/.dotnet:$PATH"
export DOTNET_ROOT="$HOME/.dotnet"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

OUT="${1:?usage: b2-ab.sh OUT ARM PAIRS}"
ARM="${2:?usage: b2-ab.sh OUT ARM PAIRS}"
PAIRS="${3:-3}"
DOTNET="$HOME/.dotnet/dotnet"

# PROBE_A / PROBE_B select the probe binary for each side, so the two sides can be two builds of the
# same tree (a baseline worktree and the candidate). Both default to the current tree's Release probe.
PROBE_A="${PROBE_A:-$HOME/work/twp/tools/RpsLoadProbe/bin/Release/net10.0/RpsLoadProbe.dll}"
PROBE_B="${PROBE_B:-$PROBE_A}"

# ARGS_A / ARGS_B are extra probe arguments for that side. The default is the platform stack on the A side
# against the managed stack on the B side; setting ARGS_A=--managed-stack as well pairs two builds of the
# managed stack, which is the before/after of a managed-stack change.
ARGS_A="${ARGS_A---managed-stack}"
ARGS_B="${ARGS_B---managed-stack}"
DUR=6
WARM=2
CONC=64
SNAP=2

mkdir -p "$OUT"; OUT="$(cd "$OUT" && pwd)"
say() { echo "[$(date +%H:%M:%S)] $*" | tee -a "$OUT/session.log"; }

{
  echo "host=$(hostname) kernel=$(uname -r) nproc=$(nproc)"
  echo "governor=$(cat /sys/devices/system/cpu/cpu0/cpufreq/scaling_governor)"
  echo "arm=$ARM pairs=$PAIRS conc=$CONC dur=$DUR warm=$WARM"
  echo "commit=$(git -C "$HOME/work/twp" rev-parse --short HEAD)"
  echo "started=$(date -Is)"
} > "$OUT/guards.txt"

idle_gate() {
  local attempt=0 l1 busy
  while [ "$attempt" -lt 40 ]; do
    busy=0
    for p in RpsLoadProbe dotnet-trace dotnet-dump dotnet-gcdump BenchmarkDotNet tcpdump; do
      pgrep -f "$p" >/dev/null 2>&1 && busy=1
    done
    l1=$(cut -d' ' -f1 /proc/loadavg)
    if [ "$busy" -eq 0 ] && awk -v l="$l1" 'BEGIN { exit !(l < 2.0) }'; then
      say "  idle ok load1=$l1"
      return 0
    fi
    attempt=$((attempt + 1))
    sleep 5
  done
  say "  REFUSED load1=$l1 busy=$busy"
  return 1
}

# Udp6InDatagrams, Udp6RcvbufErrors, Udp6InErrors for the whole UDP stack on this host.
snmp6() {
  local in=0 rcv=0 err=0 key val
  while read -r key val; do
    case "$key" in
      Udp6InDatagrams) in=$val ;;
      Udp6RcvbufErrors) rcv=$val ;;
      Udp6InErrors) err=$val ;;
    esac
  done < /proc/net/snmp6
  echo "$in $rcv $err"
}

run_one() { # SIDE PROBE ARGS DIR
  local side="$1" probe="$2" args="$3" dir="$4"
  mkdir -p "$dir"
  # shellcheck disable=SC2086
  "$DOTNET" "$probe" --ramp --mode "$ARM" $args \
    --concurrency "$CONC" --warmup-sec "$WARM" --duration-sec "$DUR" \
    --repeats 1 --no-stop-on-slo-fail --results-dir "$dir/csv" > "$dir/probe.log" 2>&1 &
  local ppid=$! n=0
  while ! grep -q "measure c=$CONC" "$dir/probe.log" 2>/dev/null; do
    kill -0 "$ppid" 2>/dev/null || { say "$side: probe died before measure"; return 1; }
    sleep 0.05; n=$((n + 1)); [ "$n" -gt 4000 ] && { say "$side: measure timeout"; kill "$ppid"; return 1; }
  done

  # snmp6 over the whole measure window.
  local before after t0
  before="$(snmp6)"; t0="$(date +%s.%N)"

  # Size histogram from a slice of the window. Immediate mode, big ring, so the slice is not
  # distorted by buffering. Drops are reported and the histogram is discarded if any.
  local pcap="$dir/packets.pcap"
  sudo -n tcpdump -i lo -n -q --immediate-mode -s 96 -B 262144 \
    -w "$pcap" 'udp' > "$dir/tcpdump.log" 2>&1 &
  local tpid=$!
  sleep "$SNAP"
  sudo -n kill -TERM "$tpid" 2>/dev/null
  wait "$tpid" 2>/dev/null

  sleep $((DUR - SNAP))
  after="$(snmp6)"
  wait "$ppid" 2>/dev/null
  echo "before $before" > "$dir/snmp6.txt"
  echo "after $after" >> "$dir/snmp6.txt"
  echo "t0 $t0" >> "$dir/snmp6.txt"
  grep -E "^    rps=" "$dir/probe.log" | tail -1 >> "$dir/snmp6.txt"
  grep -oE "[0-9]+ packets dropped by kernel" "$dir/tcpdump.log" > "$dir/dropped.txt" 2>/dev/null || echo "0 packets dropped by kernel" > "$dir/dropped.txt"
  say "$side done: $(grep -E '^    rps=' "$dir/probe.log" | tail -1 | cut -c1-100)"
  return 0
}

for pair in $(seq 1 "$PAIRS"); do
  if [ $((pair % 2)) -eq 1 ]; then order="A B"; else order="B A"; fi
  for side in $order; do
    if [ "$side" = A ]; then probe="$PROBE_A"; args="$ARGS_A"; else probe="$PROBE_B"; args="$ARGS_B"; fi
    dir="$OUT/$ARM-$side-p$pair"
    say "pair $pair side $side"
    idle_gate || continue
    run_one "$side" "$probe" "$args" "$dir"
    sleep 6
  done
done
say "session done"
