#!/usr/bin/env python3
"""Sub-plan 11 Part D: who calls a hot leaf. part-d-parents.py perf.data SUBSTRING...
Prints, for each substring matched against the leaf frame, the two nearest named parents and their share of active CPU
(samples under sched_yield or LowLevelLifoSemaphore::Wait excluded)."""
import os, re, subprocess, sys, collections
data = sys.argv[1]; pats = sys.argv[2:]
p = subprocess.Popen(["perf", "script", "-i", data, "-F", "ip,sym,dso", "--no-demangle"], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, errors="replace")
EXC = re.compile(r"sched_yield|LowLevelLifoSemaphore::Wait")
LINE = re.compile(r"^\s*([0-9a-f]+)\s+(.*?)\s*(\(([^()]*)\))?\s*$")
res = {pt: collections.Counter() for pt in pats}; cnt = {pt: 0 for pt in pats}
total = act = 0; frames = []
def nm(s): return re.sub(r"\(.*", "", s)[-110:]
def flush():
    global total, act
    if not frames: return
    total += 1
    if any(EXC.search(s) for s in frames): return
    act += 1
    for pt in pats:
        if pt in frames[0]:
            cnt[pt] += 1
            par = [f for f in frames[1:] if f != "[unknown]"][:2]
            res[pt][" <- ".join(nm(x) for x in par)] += 1
for line in p.stdout:
    if not line.strip() or not line.startswith((" ", "\t")):
        flush(); frames = []; continue
    m = LINE.match(line.rstrip("\n"))
    if m: frames.append(m.group(2))
flush()
for pt in pats:
    print(f"\n### leaf contains '{pt}': {100*cnt[pt]/act:.2f}% of active")
    for k, v in res[pt].most_common(8): print(f"  {100*v/act:5.2f}  {k}")