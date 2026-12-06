#!/usr/bin/env python3
"""Reads one b2-ab.sh session directory and prints the per-side packet metrics.

    b2-analyze.py OUTDIR [PAIRS]

Every run directory is named ARM-SIDE-pN, where SIDE is A/B (two builds) or plat/mgd (two stacks).
Per run this prints the measured rps, the datagrams the UDP stack took in over the window,
datagrams per request, the share of the captured datagrams at or below 64 bytes, the median
captured size, and the kernel Udp6RcvbufErrors delta. The summary prints each pair and its ratio.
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
            if len(parts) >= 4 and parts[0] in ("before", "after"):
                values[parts[0]] = [int(x) for x in parts[1:4]]
    return values


def read_rps(path):
    rps = err = p99 = None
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
        if magic in (0xA1B2C3D4, 0xA1B23C4D):
            endian = "<"
        elif magic in (0xD4C3B2A1, 0x4D3CB2A1):
            endian = ">"
        else:
            return sizes
        linktype = struct.unpack(endian + "I", header[20:24])[0]
        while True:
            record = handle.read(16)
            if len(record) < 16:
                break
            _, _, included, _ = struct.unpack(endian + "IIII", record)
            data = handle.read(included)
            if len(data) < included:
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


def split_name(name):
    """ARM-SIDE-pN -> (side, pair). ARM may itself contain hyphens."""
    match = re.match(r"^(?P<arm>.*)-(?P<side>[A-Za-z0-9]+)-p(?P<pair>[0-9]+)$", name)
    if match:
        return match.group("side"), int(match.group("pair"))
    return "?", 0


def main():
    out = sys.argv[1]
    rows = []
    for name in sorted(os.listdir(out)):
        directory = os.path.join(out, name)
        if not os.path.isdir(directory):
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
        sizes = pcap_sizes(os.path.join(directory, "packets.pcap"))
        capped = sum(1 for size in sizes if size >= 96)
        tiny = sum(1 for size in sizes if size <= 64)
        side, pair = split_name(name)
        rows.append(
            {
                "name": name,
                "side": side,
                "pair": pair,
                "rps": rps,
                "err": err,
                "p99": p99,
                "datagrams": datagrams,
                "per_request": datagrams / (rps * 6),
                "tiny": (100.0 * tiny / len(sizes)) if sizes else float("nan"),
                "median": sorted(sizes)[len(sizes) // 2] if sizes else 0,
                "captured": len(sizes),
                "capped": capped,
                "rcvbuf": rcvbuf,
                "inerr": inerr,
            }
        )

    print(f"{'run':36s} {'rps':>7s} {'err%':>6s} {'p99':>5s} {'d/req':>6s} {'<=64%':>6s} {'medB':>5s} {'cap':>7s} {'rcv':>6s} {'inerr':>6s}")
    for row in rows:
        print(
            f"{row['name']:36s} {row['rps']:7d} {row['err']:6.3f} {row['p99']:5.1f} {row['per_request']:6.2f} "
            f"{row['tiny']:6.1f} {row['median']:5d} {row['captured']:7d} {row['rcvbuf']:6d} {row['inerr']:6d}"
        )

    pairs = {}
    for row in rows:
        pairs.setdefault(row["pair"], {})[row["side"]] = row
    sides = sorted({row["side"] for row in rows})
    if len(sides) != 2:
        return
    first, second = sides[0], sides[1]
    print()
    print(
        f"{'pair':5s} {first + ' rps':>9s} {second + ' rps':>9s} {'ratio':>6s} "
        f"{first + ' d/req':>11s} {second + ' d/req':>11s} {first + ' <=64':>10s} {second + ' <=64':>10s}"
    )
    ratios = []
    for pair in sorted(pairs):
        both = pairs[pair]
        if first not in both or second not in both:
            continue
        left, right = both[first], both[second]
        ratio = right["rps"] / left["rps"] if left["rps"] else float("nan")
        ratios.append(ratio)
        print(
            f"{pair:<5d} {left['rps']:9d} {right['rps']:9d} {ratio:6.3f} "
            f"{left['per_request']:11.2f} {right['per_request']:11.2f} {left['tiny']:10.1f} {right['tiny']:10.1f}"
        )
    if ratios:
        ratios.sort()
        print(f"\nmedian ratio {ratios[len(ratios) // 2]:.3f} from {len(ratios)} pair(s)")


if __name__ == "__main__":
    main()
