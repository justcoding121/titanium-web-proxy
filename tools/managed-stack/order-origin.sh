#!/usr/bin/env bash
# Sub-plan 11 Part B: order evidence for the origin-leg empty receive. Records sendto and recvfrom
# enter/exit on the proxy tree for 1.5 s of steady load and prints, for the origin sockets, what
# follows each productive response read: the next syscall on that socket and the gap to it.
# Diagnosis only. Usage: order-origin.sh OUTDIR [probe args...]
set -uo pipefail
export PATH="$HOME/.dotnet:$PATH" DOTNET_ROOT="$HOME/.dotnet" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
OUT="${1:?usage: order-origin.sh OUTDIR [probe args...]}"; shift
REPO="${REPO:-$HOME/work/twp}"
PROBE="$REPO/tools/RpsLoadProbe/bin/Release/net10.0/RpsLoadProbe"
mkdir -p "$OUT"
capture() {
"$PROBE" --ramp --mode reverse-http1-tls --concurrency 32 --warmup-sec 5 --duration-sec 20 \
  --repeats 1 --no-stop-on-slo-fail --results-dir "$OUT/csv" "$@" > "$OUT/probe.log" 2>&1 &
PP=$!
n=0
until grep -q "attach: split" "$OUT/probe.log" 2>/dev/null; do
  kill -0 "$PP" 2>/dev/null || exit 1; sleep 0.5; n=$((n + 1)); [ "$n" -gt 400 ] && exit 1
done
proxy="$(sed -n 's/.*proxy pid=\([0-9]*\).*/\1/p' "$OUT/probe.log" | head -1)"
tree() { echo "$1"; for k in $(pgrep -P "$1" 2>/dev/null); do tree "$k"; done; }
pids="$(tree "$proxy" | sort -un | paste -sd, -)"
n=0
until grep -q "measure c=32" "$OUT/probe.log" 2>/dev/null; do
  kill -0 "$PP" 2>/dev/null || exit 1; sleep 0.05; n=$((n + 1)); [ "$n" -gt 4000 ] && exit 1
done
sleep 2
( ss -ltnpe; ss -tnpe ) > "$OUT/ss.txt" 2>&1
sudo -n perf record -p "$pids" -e 'syscalls:sys_enter_recvfrom,syscalls:sys_exit_recvfrom,syscalls:sys_enter_sendto,syscalls:sys_exit_sendto' \
  -m 2048 -o "$OUT/io.data" -- sleep 1.5 > "$OUT/io.log" 2>&1
sudo -n perf script -i "$OUT/io.data" > "$OUT/io.script.txt" 2>/dev/null
wait "$PP" 2>/dev/null
}
[ -n "${ANALYZE_ONLY:-}" ] || capture "$@"
python3 - "$OUT" <<'PY'
import re, sys, collections
out = sys.argv[1]
# fd -> role is not needed for order: every fd that ever returns 189 bytes is an origin socket
pend = {}
ev = collections.defaultdict(list)  # fd -> [(t, kind, ret)]
for l in open(out + "/io.script.txt"):
    m = re.search(r'\s(\d+) \[\d+\] ([\d.]+):\s+syscalls:sys_enter_(recvfrom|sendto): fd: (0x[0-9a-f]+)', l)
    if m:
        pend[m.group(1)] = (m.group(4), float(m.group(2)), m.group(3)); continue
    m = re.search(r'\s(\d+) \[\d+\] ([\d.]+):\s+syscalls:sys_exit_(?:recvfrom|sendto): (0x[0-9a-f]+)', l)
    if m and m.group(1) in pend:
        fd, t, k = pend.pop(m.group(1))
        r = int(m.group(3), 16)
        if r >= 2**63: r -= 2**64
        ev[fd].append((t, k, r))
seqs = collections.Counter()
gaps = collections.defaultdict(list)
for fd, es in ev.items():
    es.sort()
    if not any(k == 'recvfrom' and r == 189 for _, k, r in es):
        continue
    for i in range(len(es) - 3):
        t0, k0, r0 = es[i]
        if k0 == 'recvfrom' and r0 == 189:
            nxt = es[i + 1: i + 4]
            name = ' > '.join(('%s%s' % (k, '=EAGAIN' if r == -11 else '=%d' % r if k == 'recvfrom' else '')) for _, k, r in nxt)
            seqs[name] += 1
            gaps[name].append((nxt[0][0] - t0) * 1e6)
tot = sum(seqs.values())
print("origin-socket sequences that follow one productive 189-byte response read (next 3 syscalls on that fd):")
for name, c in seqs.most_common(6):
    g = sorted(gaps[name])
    print("  %5.1f%%  %-60s  median gap to first %.0f us" % (100.0 * c / tot, name, g[len(g) // 2]))
print("total=%d" % tot)
PY
