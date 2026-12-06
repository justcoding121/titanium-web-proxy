#!/usr/bin/env python3
"""Reads one b2-ab.sh session directory and prints the per-side packet metrics.

    b2-analyze.py OUTDIR [ARM]

Per run it prints the measured rps, the datagrams the whole UDP stack took in over the window,
datagrams per request, the share of captured datagrams at or below 64 bytes, and the kernel
Udp6RcvbufErrors delta. The summary prints the paired platform/managed ratio.
"""
import os
import re
import struct
import sys


def read_snmp6(path):
    values = {}
    with open(path, encoding="utf-8") as handle:
        for line in handle:
            parts = line.split()
            if len(parts) == 2 and parts[0] in ("before", "after"):
                key = "before" if parts[0] == "before" else "after"
                values[key] = [int(x) for x in parts[1:]]
    return values


def read_rps(path):
    rps = err = None
    p99 = None
    with open(path, encoding="utf-8") as handle:
        for line in handle:
            match = re.search(r"rps=([0-9]+) err%=([0-9.]+)", line)
            if match:
                rps = int(match.group(1))
                err = float(match.group(2))
            match = re.search(r"p99=([0-9.]+)ms", line)
            if match:
                p99 = float(match.group(1))
    return rps, err, p99


def pcap_sizes(path):
    """Returns the UDP payload size of every captured datagram in a libpcap file."""
    sizes = []
    if not os.path.exists(path):
        return sizes
    with open(path, "rb") as handle:
        header = handle.read(24)
        if len(header) < 24:
            return sizes
        magic = struct.unpack("<I", header[:4])[0]
        if magic == 0xA1B2C3D4:
            endian, nano = "<", False
        elif magic == 0xD4C3B2A1:
            endian, nano = ">", False
        elif magic == 0xA1B23C4D:
            endian, nano = "<", True
        elif magic == 0x4D3CB2A1:
            endian, nano = ">", True
        else:
            return sizes
        linktype = struct.unpack(endian + "I", header[20:24])[0]
        while True:
            rec = handle.read(16)
            if len(rec) < 16:
                break
            ts, tu, incl, orig = struct.unpack(endian + "IIII", rec)
            data = handle.read(incl)
            if len(data) < incl:
                break
            offset = 0
            if linktype == 113:  # LINUX_SLL
                proto = struct.unpack(">H", data[14:16])[0]
                offset = 16
            elif linktype == 276:  # LINUX_SLL2
                proto = struct.unpack(">H", data[0:2])[0]
                offset = 20
            elif linktype == 1:  # EN10MB
                proto = struct.unpack(">H", data[12:14])[0]
                offset = 14
                if proto == 0x8100:
                    proto = struct.unpack(">H", data[16:18])[0]
                    offset = 18
            else:
                continue
            if proto == 0x0800:  # IPv4
                ihl = (data[offset] & 0x0F) * 4
                total = struct.unpack(">H", data[offset + 2:offset + 4])[0]
                sizes.append(total - ihl - 8)
            elif proto == 0x86DD:  # IPv6
                total = struct.unpack(">H", data[offset + 4:offset + 6])[0]
                sizes.append(total - 40 - 8)
    return sizes


def main():
    out = sys.argv[1]
    arm = sys.argv[2] if len(sys.argv) > 2 else None
    rows = []
    for name in sorted(os.listdir(out)):
        directory = os.path.join(out, name)
        if not os.path.isdir(directory) or "-p" not in name:
            continue
        snmp = os.path.join(directory, "snmp6.txt")
        probe = os.path.join(directory, "probe.log")
        if not os.path.exists(snmp) or not os.path.exists(probe):
            continue
        values = read_snmp6(snmp)
        if "before" not in values or "after" not in values:
            continue
        rps, err, p99 = read_rps(probe)
        if not rps:
            continue
        datagrams = values["after"][0] - values["before"][0]
        rcvbuf = values["after"][1] - values["before"][1]
        inerr = values["after"][2] - values["before"][2]
        requests = rps * 6
        sizes = pcap_sizes(os.path.join(directory, "packets.pcap"))
        tiny = sum(1 for size in sizes if size <= 64)
        share = (100.0 * tiny / len(sizes)) if sizes else float("nan")
        median = sorted(sizes)[len(sizes) // 2] if sizes else 0
        rows.append(
            {
                "name": name,
                "side": "mgd" if "mgd" in name else "plat",
                "pair": int(name.rsplit("-p", 1)[1]),
                "rps": rps,
                "err": err,
                "p99": p99,
                "datagrams": datagrams,
                "per_request": datagrams / requests,
                "tiny": share,
                "median": median,
                "captured": len(sizes),
                "rcvbuf": rcvbuf,
                "inerr": inerr,
            }
        )

    print(f"{'run':34s} {'rps':>8s} {'err%':>6s} {'p99':>6s} {'dgram/req':>10s} {'<=64B%':>7s} {'medB':>5s} {'rcvbuf':>8s} {'inerr':>6s}")
    for row in rows:
        print(
            f"{row['name']:34s} {row['rps']:8d} {row['err']:6.3f} {row['p99']:6.1f} "
            f"{row['per_request']:10.2f} {row['tiny']:7.1f} {row['median']:5d} {row['rcvbuf']:8d} {row['inerr']:6d}"
        )

    print()
    pairs = {}
    for row in rows:
        pairs.setdefault(row["pair"], {})[row["side"]] = row
    ratios = []
    print(f"{'pair':6s} {'plat rps':>9s} {'mgd rps':>9s} {'ratio':>6s} {'plat d/req':>11s} {'mgd d/req':>10s} {'plat <=64':>10s} {'mgd <=64':>9s}")
    for pair in sorted(pairs):
        sides = pairs[pair]
        if "plat" not in sides or "mgd" not in sides:
            continue
        plat, mgd = sides["plat"], sides["mgd"]
        ratio = mgd["rps"] / plat["rps"] if plat["rps"] else float("nan")
        ratios.append(ratio)
        print(
            f"{pair:<6d} {plat['rps']:9d} {mgd['rps']:9d} {ratio:6.3f} "
            f"{plat['per_request']:11.2f} {mgd['per_request']:10.2f} {plat['tiny']:10.1f} {mgd['tiny']:9.1f}"
        )
    if ratios:
        ratios.sort()
        median = ratios[len(ratios) // 2]
        print(f"\nmedian ratio {median:.3f} from {len(ratios)} pair(s)")


if __name__ == "__main__":
    main()
