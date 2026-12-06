#!/usr/bin/env python3
"""Attribute recvfrom calls to a proxy leg and a call site (sub-plan 11 Part A).

Inputs, all written by tools/managed-stack/session-a.sh into one arm directory:

  io.script.txt        perf script for -e syscalls:sys_enter_recvfrom -e syscalls:sys_exit_recvfrom
                       recorded in one pass with no call graph. Enters and exits are interleaved
                       in time order, so each enter pairs with the next exit on the same thread
                       exactly, and nothing is dropped (checked against perf stat in the same
                       session). This is the source of the per-leg proportions.
  stack.script.txt     perf script for -e syscalls:sys_enter_recvfrom --call-graph fp. Attaching
                       a call graph makes the ring overflow at this event rate, so the per-shape
                       shares here are not used; only the dominant stack per shape is reported,
                       which answers "which code path issues this receive".
  snapshots.txt        repeated `ss -ltnpe` (listen ports) and `ss -tnpe` (inode -> local port)
                       while the traces run.
  tidmap.txt           `<tid> <tgid>` pairs, because the tracepoint reports the thread id and
                       `ss` reports the process id.

A socket is client-side when its local port is one of the proxy's listen ports, and origin-side
otherwise, so the split is by wire leg and not by process.

Usage:
  python3 attribute-recvfrom.py ARM_DIR [--json out.json] [--requests N]
"""
from __future__ import annotations

import argparse
import collections
import json
import re
import sys
from pathlib import Path

SS_LISTEN = re.compile(r"^LISTEN\s+\d+\s+\d+\s+(\S+):(\d+)")
SS_INO = re.compile(r"ino:(\d+)")
SS_FD = re.compile(r"users:\(\(\"[^\"]+\",pid=(\d+),fd=(\d+)\)\)")
SS_ADDR = re.compile(r"^\S*\s+\d+\s+\d+\s+(\S+):(\d+)\s+(\S+):(\d+)")
TREE_FD = re.compile(r"^fd\s+(\d+)\s+socket:\[(\d+)\]\s+pid\s+(\d+)")

ENTER = re.compile(r"^(?P<comm>.+?)\s+(?P<pid>\d+)(?:/(?P<tid>\d+))?\s+\[\d+\]\s+(?P<t>[\d.]+):\s+"
                   r"syscalls:sys_enter_recvfrom:\s+fd:\s+(?P<fd>0x[0-9a-f]+),\s+ubuf:\s+\S+,\s+"
                   r"size:\s+(?P<size>0x[0-9a-f]+),\s+flags:\s+(?P<flags>0x[0-9a-f]+)")
EXIT = re.compile(r"^(?P<comm>.+?)\s+(?P<pid>\d+)(?:/(?P<tid>\d+))?\s+\[\d+\]\s+(?P<t>[\d.]+):\s+"
                  r"syscalls:sys_exit_recvfrom:\s+(?P<ret>0x[0-9a-f]+)")

FRAME = re.compile(r"^\s+(?P<addr>[0-9a-f]+)\s+(?P<sym>.+?)\+0x[0-9a-f]+ \((?P<dso>.+)\)\s*$")
# Frames that name the call site: Titanium, SslStream, and the plain NetworkStream hop below it.
SITE = re.compile(r"\[Titanium\."
                  r"|\[System\.Net\.Security\]"
                  r"|\[System\.Net\.Sockets\] System\.Net\.Sockets\.NetworkStream")

EAGAIN = -11


def build_legmap(path):
    """Return (inode -> leg, listen_ports, (pid, fd) -> leg)."""
    listen_ports: set[int] = set()
    ino_port: dict[int, int] = {}
    ss_pid_fd: dict[tuple[int, int], int] = {}
    tree_fd: dict[tuple[int, int], int] = {}
    for line in Path(path).read_text(errors="replace").splitlines():
        s = line.strip()
        if not s or s.startswith("SNAP ") or s in ("LISTEN", "ALL", "TREE"):
            continue
        m = SS_LISTEN.match(s)
        if m:
            listen_ports.add(int(m.group(2)))
        am, im, fm = SS_ADDR.match(s), SS_INO.search(s), SS_FD.search(s)
        if am and im:
            ino_port[int(im.group(1))] = int(am.group(2))
            if fm:
                ss_pid_fd[(int(fm.group(1)), int(fm.group(2)))] = int(im.group(1))
        tm = TREE_FD.match(s)
        if tm:
            tree_fd[(int(tm.group(3)), int(tm.group(1)))] = int(tm.group(2))
    ino_leg = {ino: ("client-side" if port in listen_ports else "origin-side")
               for ino, port in ino_port.items()}
    fd_leg = {k: ino_leg[v] for k, v in {**tree_fd, **ss_pid_fd}.items() if v in ino_leg}
    return ino_leg, listen_ports, fd_leg


def read_tidmap(path):
    out: dict[int, int] = {}
    p = Path(path)
    if not p.exists():
        return out
    for line in p.read_text(errors="replace").splitlines():
        a = line.split()
        if len(a) == 2 and a[0].isdigit() and a[1].isdigit():
            out[int(a[0])] = int(a[1])
    return out


def signed(value, bits=64):
    value &= (1 << bits) - 1
    return value - (1 << bits) if value >> (bits - 1) else value


def short(sym):
    sym = re.sub(r"\[Optimized\w*\]|\[Tier\d\]", "", sym).strip()
    m = re.search(r"\]\s+(\S.*)$", sym)
    if m:
        sym = m.group(1)
    return re.sub(r"\s+", " ", sym.split("(")[0].strip())[:118]


def pairs_from_io(path, fd_leg, tidmap):
    """(leg, kind, requested, returned) per call, entered and exited exactly once."""
    rows = []
    pending = {}
    enters = exits = unmatched = 0
    for line in Path(path).read_text(errors="replace").splitlines():
        m = ENTER.match(line)
        if m:
            enters += 1
            pending[int(m.group("pid"))] = (int(m.group("fd"), 16), int(m.group("size"), 16),
                                           int(m.group("flags"), 16))
            continue
        m = EXIT.match(line)
        if not m:
            continue
        exits += 1
        tid = int(m.group("pid"))
        if tid not in pending:
            unmatched += 1
            continue
        fd, size, flags = pending.pop(tid)
        pid = tidmap.get(tid, tid)
        leg = fd_leg.get((pid, fd)) or fd_leg.get((tid, fd))
        if leg is None:
            continue
        rows.append((leg, "peek" if flags & 2 else "read", size, signed(int(m.group("ret"), 16))))
    return rows, enters, exits, unmatched


def sites_from_stack(path, fd_leg, tidmap):
    """(leg, kind, requested) -> Counter of call-site signature (labels only)."""
    out = collections.defaultdict(collections.Counter)
    cur = None
    frames = []

    def flush():
        nonlocal frames
        if cur is None:
            return
        tid, fd, size, flags = cur
        pid = tidmap.get(tid, tid)
        leg = fd_leg.get((pid, fd)) or fd_leg.get((tid, fd)) or "?"
        kept = [short(s) for s, d in frames if SITE.search(f" {d} {s}")]
        out[(leg, "peek" if flags & 2 else "read", size)][
            " -> ".join(kept[:5]) if kept else "(no managed frame)"] += 1
        frames = []

    p = Path(path)
    if not p.exists():
        return out
    for line in p.read_text(errors="replace").splitlines():
        m = ENTER.match(line)
        if m:
            flush()
            cur = (int(m.group("pid")), int(m.group("fd"), 16),
                   int(m.group("size"), 16), int(m.group("flags"), 16))
            frames = []
            continue
        if cur is None:
            continue
        fm = FRAME.match(line)
        if fm:
            frames.append((fm.group("sym").strip(), fm.group("dso").strip()))
        elif not line.strip():
            flush()
            cur = None
    flush()
    return out


def main(argv):
    ap = argparse.ArgumentParser(description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("arm_dir")
    ap.add_argument("--json", default=None)
    ap.add_argument("--requests", type=int, default=0,
                    help="request count for the same window; adds per-request columns")
    args = ap.parse_args(argv)
    arm = Path(args.arm_dir)

    ino_leg, ports, fd_leg = build_legmap(arm / "snapshots.txt")
    tidmap = read_tidmap(arm / "tidmap.txt")
    rows, enters, exits, unmatched = pairs_from_io(arm / "io.script.txt", fd_leg, tidmap)
    sites = sites_from_stack(arm / "stack.script.txt", fd_leg, tidmap)

    total = len(rows)
    by_leg = collections.Counter(r[0] for r in rows)
    shapes = collections.Counter((r[0], r[1], r[2], r[3]) for r in rows)
    kinds = collections.Counter((r[0], r[1], r[2]) for r in rows)

    print(f"# {arm.name}")
    print()
    print(f"enters={enters} exits={exits} paired={total} unmatched_exit={unmatched} "
          f"listen_ports={len(ports)} fds_mapped={len(fd_leg)} tids_mapped={len(tidmap)}")
    print()
    print("## receive calls per leg")
    print()
    print("| leg | calls | share % |" + (" per request |" if args.requests else ""))
    print("|---|---:|---:|" + ("---:|" if args.requests else ""))
    for leg, n in by_leg.most_common():
        line = f"| {leg} | {n} | {100.0 * n / max(total, 1):.1f} |"
        if args.requests:
            line += f" {n / args.requests:.3f} |"
        print(line)
    print()
    print("## receive calls per leg, caller and outcome")
    print()
    print("| leg | caller | requested | returned | calls | share of arm % |"
          + (" per request |" if args.requests else ""))
    print("|---|---|---:|---:|---:|---:|" + ("---:|" if args.requests else ""))
    for (leg, kind, size, ret), n in shapes.most_common(16):
        site = "-"
        if sites.get((leg, kind, size)):
            site = sites[(leg, kind, size)].most_common(1)[0][0]
        shown = "EAGAIN" if ret == EAGAIN else ret
        line = f"| {leg} | {kind} | {size} | {shown} | {n} | {100.0 * n / max(total, 1):.1f} |"
        if args.requests:
            line += f" {n / args.requests:.3f} |"
        print(line)
    print()
    print("## call sites per shape (call-graph record; labels only, not proportions)")
    print()
    for (leg, kind, size), counter in sorted(sites.items()):
        tot = sum(counter.values())
        print(f"### {leg} {kind} requested={size} ({tot} sampled)")
        for sig, n in counter.most_common(2):
            print(f"- {100.0 * n / tot:.1f}%  `{sig}`")
    print()

    if args.json:
        Path(args.json).write_text(json.dumps({
            "arm": arm.name,
            "enters": enters, "exits": exits, "paired": total, "unmatched_exit": unmatched,
            "by_leg": dict(by_leg),
            "shapes": {f"{a}|{b}|{c}|{d}": v for (a, b, c, d), v in shapes.items()},
            "kinds": {f"{a}|{b}|{c}": v for (a, b, c), v in kinds.items()},
            "sites": {f"{a}|{b}|{c}": dict(counter) for (a, b, c), counter in sites.items()},
        }, indent=1), encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
