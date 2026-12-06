#!/usr/bin/env python3
"""Sub-plan 11 Part D: active-CPU shares from a profile-arm.sh perf.data(.gz).

    part-d-active-cpu.py perf.data[.gz]

Every sample whose stack contains sched_yield or LowLevelLifoSemaphore::Wait is dropped first, and all shares are of
what is left. Prints leaf buckets, the libcoreclr leaves that perf cannot name with their first named parent, and the
managed leaf frames. Needs perf and the /tmp/perf-<pid>.map files from the capture still in place."""
import gzip, os, re, subprocess, sys, collections, tempfile
src = sys.argv[1]
data = src
if src.endswith(".gz"):
    data = os.path.join(tempfile.gettempdir(), "partd-perf.data")
    if not os.path.exists(data):
        with gzip.open(src, "rb") as f, open(data, "wb") as o:
            while True:
                b = f.read(1 << 22)
                if not b: break
                o.write(b)
p = subprocess.Popen(["perf", "script", "-i", data, "-F", "ip,sym,dso", "--no-demangle"],
                     stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, errors="replace")
EXC = re.compile(r"sched_yield|LowLevelLifoSemaphore::Wait")
LINE = re.compile(r"^\s*([0-9a-f]+)\s+(.*?)\s*(\(([^()]*)\))?\s*$")
total = excl = 0
leaf = collections.Counter(); unk = collections.Counter(); unkpar = collections.Counter()
incl = collections.Counter(); buckets = collections.Counter()
def bucket(sym, dso):
    d = dso or ""
    if d.startswith("[kernel") or d == "" and False: return "kernel"
    if "libcoreclr" in d: return "libcoreclr (runtime)"
    if "libcrypto" in d or "libssl" in d or "Cryptography.Native" in d: return "OpenSSL"
    if "libc.so" in d or "ld-linux" in d or "libSystem.Native" in d: return "libc/native"
    if "[Titanium.Web.Proxy" in sym or "[Titanium." in sym: return "Titanium managed"
    if re.search(r"\[System[.\w]*\]|stub |\[JIT\]|perf-\d+\.map", sym + d): return ".NET libs / stubs"
    return "other"
frames = []
def flush():
    global total, excl
    if not frames: return
    total += 1
    if any(EXC.search(s) for _, s, _ in frames):
        excl += 1; return
    ip, sym, dso = frames[0]
    leaf[(sym, dso)] += 1
    if dso and dso.startswith("["):  # kernel module e.g. [kernel.kallsyms] shows as bracket
        buckets["kernel"] += 1
    else:
        buckets[bucket(sym, dso)] += 1
    if sym == "[unknown]":
        unk[(ip, dso)] += 1
        par = next((s for _, s, _ in frames[1:] if s != "[unknown]"), "?")
        unkpar[(dso, par[:140])] += 1
    for n in set(s for _, s, _ in frames): incl[n] += 1
for line in p.stdout:
    if not line.strip() or not line.startswith((" ", "\t")):
        flush(); frames = []; continue
    m = LINE.match(line.rstrip("\n"))
    if not m: continue
    frames.append((m.group(1), m.group(2), m.group(4) or ""))
flush()
act = total - excl
def pct(n): return 100.0 * n / act
print(f"samples total={total} excluded={excl} ({100*excl/total:.1f}%) active={act}")
print("\n== LEAF BUCKETS, % of active ==")
for k, v in buckets.most_common(): print(f"{pct(v):6.2f}  {k}")
print("\n== UNKNOWN LEAF by (dso, ip) top 12 ==")
for (ip, d), v in unk.most_common(12): print(f"{pct(v):6.2f}  {d} {ip}")
print("\n== UNKNOWN LEAF by (dso, first named parent) top 20 ==")
for (d, par), v in unkpar.most_common(20): print(f"{pct(v):6.2f}  {os.path.basename(d)} <- {par}")
print("\n== managed leaf (Titanium or CoreLib/Sockets) top 40 ==")
n = 0
for (sym, d), v in leaf.most_common():
    if sym.startswith(("instance", "bool", "void", "object", "class", "valuetype", "int", "static", "string", "uint", "native", "stub", "byte", "!!")) or "[Titanium" in sym or "[System" in sym:
        print(f"{pct(v):6.2f}  {re.sub(r'[(].*', '', sym)[:150]}"); n += 1
        if n >= 40: break