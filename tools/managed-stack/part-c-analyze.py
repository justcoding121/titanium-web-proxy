#!/usr/bin/env python3
"""Analyse a part-c-ab.sh session: medians per side, paired deltas with a 95% interval, packets and syscalls
per request.

    part-c-analyze.py OUT [--cpus N] [--concurrency 32]

Reads OUT/pair-NN/<A|B>/csv/*.csv (RpsLoadProbe), snmp.txt (TCP OutSegs/InSegs before and after the measure
window) and perf-stat.csv (only on COUNTERS=1 sessions). Per request values divide a window's counter delta by
the same window's `ok` count. Paired delta is B/A - 1 in percent per pair; the interval is the Student-t 95%
interval of the mean of the pair deltas.
"""
from __future__ import annotations

import argparse
import statistics
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "RpsLoadProbe"))
import rps_csv  # noqa: E402

EVENTS = {
    "raw_syscalls:sys_enter": "sys",
    "syscalls:sys_enter_recvfrom": "recvfrom",
    "syscalls:sys_enter_sendto": "sendto",
    "syscalls:sys_enter_epoll_wait": "epoll_wait",
    "syscalls:sys_enter_futex": "futex",
}


def load_run(d: Path, conc: int, cpus: int):
    rows = []
    for c in sorted((d / "csv").glob("*.csv")):
        rows += rps_csv.load_rows(c)
    rows = [r for r in rows if r["concurrency"] == conc]
    if not rows:
        return None
    r = max(rows, key=lambda x: x["rps"])
    out = {
        "rps": r["rps"], "ok": r["ok"], "errors": r["errors"], "p99_ms": r["p99_ms"],
        "rss_mb": None if r["rss_bytes"] is None else r["rss_bytes"] / 1048576,
        "cpu_us": rps_csv.cpu_us_per_request(r["cpu_pct"], r["rps"], cpus),
    }
    s = d / "snmp.txt"
    if s.exists():
        vals = {}
        for line in s.read_text().splitlines():
            k, _, rest = line.partition(" ")
            vals[k] = rest.split()
        b, a = vals.get("before"), vals.get("after")
        if b and a and r["ok"] > 0:
            out["out_segs_req"] = (int(a[0]) - int(b[0])) / r["ok"]
            out["in_segs_req"] = (int(a[1]) - int(b[1])) / r["ok"]
            out["retrans"] = int(a[2]) - int(b[2])
    p = d / "perf-stat.csv"
    if p.exists() and r["ok"] > 0:
        for line in p.read_text().splitlines():
            f = line.split(",")
            if len(f) > 2 and f[2] in EVENTS and f[0].strip().isdigit():
                out[EVENTS[f[2]] + "_req"] = int(f[0]) / r["ok"]
    return out


def med(vals):
    vals = [v for v in vals if v is not None]
    return statistics.median(vals) if vals else None


def fmt(v, nd=3):
    return "n/a" if v is None else f"{v:,.{nd}f}"


def main(argv):
    ap = argparse.ArgumentParser()
    ap.add_argument("out")
    ap.add_argument("--cpus", type=int, default=12)
    ap.add_argument("--concurrency", type=int, default=32)
    a = ap.parse_args(argv)
    root = Path(a.out)
    runs: dict[int, dict[str, dict]] = {}
    for pd in sorted(root.glob("pair-*")):
        n = int(pd.name.split("-")[1])
        for side in ("A", "B"):
            if (pd / side).exists():
                r = load_run(pd / side, a.concurrency, a.cpus)
                if r:
                    runs.setdefault(n, {})[side] = r
    pairs = {n: s for n, s in runs.items() if "A" in s and "B" in s}
    print(f"pairs with both sides: {len(pairs)} of {len(runs)}")
    metrics = ["rps", "cpu_us", "p99_ms", "rss_mb", "out_segs_req", "in_segs_req", "sendto_req", "recvfrom_req",
               "epoll_wait_req", "sys_req", "errors"]
    print(f"{'metric':<16}{'A median':>14}{'B median':>14}{'paired delta mean %':>22}{'95% interval %':>26}  pairs")
    for m in metrics:
        av = [s["A"].get(m) for s in pairs.values()]
        bv = [s["B"].get(m) for s in pairs.values()]
        deltas = [(s["B"][m] / s["A"][m] - 1) * 100 for s in pairs.values()
                  if s["A"].get(m) not in (None, 0) and s["B"].get(m) is not None]
        if not any(v is not None for v in av + bv):
            continue
        nd = 0 if m in ("rps", "errors") else 3
        if deltas:
            mean, lo, hi = rps_csv.mean_ci95(deltas)
            d = f"{mean:+.2f}"
            ci = f"[{lo:+.2f}, {hi:+.2f}]"
        else:
            d, ci = "n/a", "n/a"
        print(f"{m:<16}{fmt(med(av), nd):>14}{fmt(med(bv), nd):>14}{d:>22}{ci:>26}  {len(deltas)}")
    ratios = [s["A"]["rps"] / s["B"]["rps"] for s in pairs.values() if s["B"]["rps"]]
    if ratios:
        m, lo, hi = rps_csv.mean_ci95(ratios)
        print(f"rps ratio A/B: median {statistics.median(ratios):.3f}, mean {m:.3f}, 95% interval [{lo:.3f}, {hi:.3f}]")
    print("per-pair rps (A, B):", [(round(s["A"]["rps"]), round(s["B"]["rps"])) for s in pairs.values()])
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
