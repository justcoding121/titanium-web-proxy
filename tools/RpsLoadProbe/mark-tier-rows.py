#!/usr/bin/env python3
"""Mark long-tail (`exotic` tier) rows in wiki/Performance.md with a diamond mark.

The RPS suite splits each mode into a headline ``core`` tier (concurrency 16 and 64,
median of 3 repeats) and an ``exotic`` long tail (one repeat at c=64 only). Both are
published, because they are the measured numbers, but a reader has to be able to see
which rows carry the lighter evidence.

This script compares the arms present in the given run artifacts and appends ``◇`` to
the first cell of every wiki table row whose TWP arm only exists in an exotic run.

Example (after `download-rps-suite.ps1` laid the artifacts out under results/gha-dl):

  python3 tools/RpsLoadProbe/mark-tier-rows.py \\
    --core-run 49080329699 --core-run 49080350877 --core-run 49080361025 \\
    --core-run 49082715998 --core-run 49082727481 --core-run 49082739466 \\
    --core-run 49082754304 --core-run 49082764493 --core-run 49082774768 \\
    --core-run 49086105657 \\
    --exotic-run 49086116466 --exotic-run 49086127467 --exotic-run 49086138836 \\
    --exotic-run 49086154286 --exotic-run 49086164270 --exotic-run 49086174976 \\
    --exotic-run 49086184405

It is idempotent: a row that already ends its first cell with ``◇`` is left alone.
"""
from __future__ import annotations

import argparse
import csv
import re
from pathlib import Path
from typing import Dict, List, Sequence, Set, Tuple

EXOTIC_MARK = "\u25c7"
# Neutral marker for a row measured on a local Apple Silicon macOS runner when hosted
# GitHub Actions macOS runners were unavailable. Never collides with the exotic diamond.
LOCAL_FALLBACK_MARK = "\u00b0"
# Older pastes used U+2020 / U+2021. Strip those so a re-run does not add a second mark.
_MARK_CHARS = "\u25c7\u00b0\u2020\u2021"
GHADL = Path("tools/RpsLoadProbe/results/gha-dl")
WIKI = Path("wiki/Performance.md")
PROBE = Path("tools/RpsLoadProbe")
OSES = ("windows-latest", "ubuntu-26.04", "macos-15")

OS_HEADINGS = {
    "windows-latest": "## Windows — reverse-proxy peer comparison",
    "ubuntu-26.04": "## Linux — reverse-proxy peer comparison",
    "macos-15": "## macOS — reverse-proxy peer comparison",
}


def arms_by_os(runs: Sequence[int], root: Path) -> Dict[str, Set[str]]:
    out: Dict[str, Set[str]] = {osf: set() for osf in OSES}
    for rid in runs:
        for path in (root / str(rid)).rglob("rps-ramp-*.csv"):
            folder = path.parent.name
            # Apple Silicon only: never pick up retired `macos-15-intel` artifacts.
            if "macos-15-intel" in folder:
                continue
            for osf in OSES:
                if f"rps-csv-{osf}" in folder:
                    with path.open(newline="", encoding="utf-8") as fh:
                        for row in csv.DictReader(fh):
                            out[osf].add(row["arm"])
    return out


def product_wires(probe: Path) -> List[Dict[str, str]]:
    """Wire table rows from paste-compare-product-wiki.ps1 (reverse + Lite MITM arms)."""
    text = (probe / "paste-compare-product-wiki.ps1").read_text(encoding="utf-8")
    wires = []
    for m in re.finditer(
        r"@\{ C='(?P<C>[^']*)'; O='(?P<O>[^']*)'; Rev='(?P<Rev>[^']*)'"
        r"[^}]*?Lite='(?P<Lite>[^']*)'",
        text,
    ):
        wires.append(m.groupdict())
    return wires


def spec_rows(text: str, name: str, min_parts: int) -> List[List[str]]:
    block = text.split(f"{name} = [", 1)[1].split("\n    ]", 1)[0]
    rows = []
    for line in block.splitlines():
        line = line.strip()
        if not line.startswith("("):
            continue
        parts = re.findall(r'"([^"]*)"|None', line)
        if len(parts) < min_parts:
            continue
        rows.append(parts)
    return rows


def mark_local_fallback_rows(
    text: str,
    row_labels: Sequence[str],
    marked: List[str],
) -> str:
    """Append the neutral local-fallback mark to rows measured on a local macOS runner.

    ``row_labels`` are the first-cell labels (without any existing mark) of rows that
    were measured on a local Apple Silicon macOS runner because hosted GitHub Actions
    macOS runners were unavailable. Idempotent: a row already carrying the mark is left
    alone, and a row that already carries the exotic diamond is not double-marked.
    """
    wanted = {label.strip() for label in row_labels if label.strip()}
    if not wanted:
        return text
    out = []
    for line in text.splitlines(keepends=True):
        if not line.startswith("|"):
            out.append(line)
            continue
        cells = line.strip().strip("|").split("|")
        if not cells:
            out.append(line)
            continue
        label = cells[0].strip().rstrip(_MARK_CHARS).strip()
        if label not in wanted or LOCAL_FALLBACK_MARK in cells[0]:
            out.append(line)
            continue
        body = line.rstrip("\r\n")
        eol = line[len(body):] or "\n"
        cut = body.find("|", 1)
        first = body[1:cut].rstrip()
        out.append(body[:1] + f"{first} {LOCAL_FALLBACK_MARK} " + body[cut:] + eol)
        marked.append(f"{label!r} -> local macOS fallback")
    return "".join(out)


def mark_rows(
    block: str,
    key_len: int,
    arm_for_row: Dict[Tuple[str, ...], str],
    exotic_arms: Set[str],
    marked: List[str],
) -> str:
    out = []
    for line in block.splitlines(keepends=True):
        cells = line.strip().strip("|").split("|")
        if not line.startswith("|") or len(cells) < key_len:
            out.append(line)
            continue
        key = tuple(c.strip().rstrip(_MARK_CHARS).strip() for c in cells[:key_len])
        arm = arm_for_row.get(key)
        if not arm or arm not in exotic_arms or any(mark in cells[0] for mark in _MARK_CHARS):
            out.append(line)
            continue
        body = line.rstrip("\r\n")
        eol = line[len(body):] or "\n"
        cut = body.find("|", 1)
        first = body[1:cut].rstrip()
        out.append(body[:1] + f"{first} {EXOTIC_MARK} " + body[cut:] + eol)
        marked.append(f"{key[0]!r} -> {arm}")
    return "".join(out)


def section(text: str, heading: str) -> Tuple[int, int]:
    # The wiki is checked out with CRLF on Windows, so every pattern has to allow ``\r``
    # before the end-of-line anchor. The block ends at the next heading of the same or a
    # shallower depth, so ``## Windows`` still contains its ``### Reverse`` and ``### MITM``.
    m = re.search(rf"^{re.escape(heading)}\r?$", text, re.M)
    if not m:
        raise SystemExit(f"heading not found: {heading}")
    depth = len(heading) - len(heading.lstrip("#"))
    nxt = re.search(rf"^#{{1,{depth}}} ", text[m.end():], re.M)
    return m.start(), m.end() + (nxt.start() if nxt else len(text) - m.end())


def add_tier_clause(text: str) -> str:
    """Say, inside every table intro that covers marked rows, that those rows are the exotic tier.

    The paste scripts write one "Median of **3** repeats" intro per table. When a table mixes
    core rows with exotic ones, that sentence alone would overstate the evidence, so the
    clause is appended once to that intro (idempotent: skipped when already present).
    """
    clause = (
        " Rows marked \u25c7 are tier `exotic`: **one** repeat at c=64 only, not the median of "
        "3 core repeats."
    )
    lines = text.splitlines(keepends=True)
    # Index of the intro that governs each line, then patch the intros that own a marked row.
    intro = None
    needs_clause: Set[int] = set()
    for i, line in enumerate(lines):
        # Only reset on ### or shallower: #### subsections (arch / TLS cost per OS) share the
        # intro line written above their parent ###.
        if line.startswith("#") and not line.startswith("####"):
            intro = None
        elif "Median of **3**" in line:
            intro = i
        elif line.startswith("|") and any(mark in line for mark in _MARK_CHARS) and intro is not None:
            needs_clause.add(intro)

    for i in sorted(needs_clause):
        line = lines[i]
        # An intro that already explains the exotic tier (the editions paste does) needs nothing.
        if clause.strip() in line or "tier `exotic`" in line:
            continue
        body = line.rstrip("\r\n")
        lines[i] = body.rstrip() + clause + line[len(body):]
    return "".join(lines)


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--core-run", action="append", type=int, default=[], help="core-tier run id")
    ap.add_argument("--exotic-run", action="append", type=int, default=[], help="exotic-tier run id")
    ap.add_argument(
        "--local-macos-fallback-row",
        action="append",
        default=[],
        help="first-cell label of a row measured on a local Apple Silicon macOS runner",
    )
    ap.add_argument("--gha-dl", type=Path, default=GHADL)
    ap.add_argument("--probe-dir", type=Path, default=PROBE)
    ap.add_argument("--wiki", type=Path, default=WIKI)
    args = ap.parse_args()
    if not args.core_run or not args.exotic_run:
        ap.error("pass at least one --core-run and one --exotic-run")

    core = arms_by_os(args.core_run, args.gha_dl)
    exotic = arms_by_os(args.exotic_run, args.gha_dl)
    exotic_only = {osf: exotic[osf] - core[osf] for osf in OSES}

    text = args.wiki.read_text(encoding="utf-8")
    marked: List[str] = []

    wires = product_wires(args.probe_dir)
    rev_map = {(w["C"], w["O"]): w["Rev"] for w in wires}
    mitm_map = {(w["C"], w["O"]): w["Lite"] for w in wires}

    for osf, heading in OS_HEADINGS.items():
        start, end = section(text, heading)
        block = text[start:end]
        mi = block.find("### MITM")
        if mi > 0:
            block = (
                mark_rows(block[:mi], 2, rev_map, exotic_only[osf], marked)
                + mark_rows(block[mi:], 2, mitm_map, exotic_only[osf], marked)
            )
        else:
            block = mark_rows(block, 2, rev_map, exotic_only[osf], marked)
        text = text[:start] + block + text[end:]

    # Heavier tables: map (Body, Client, Origin) / (Client, Origin) / scenario prefixes to the
    # TWP arm; the arm name is the fourth/first field of each spec row in paste-heavier-wiki.py.
    heavier_src = (args.probe_dir / "paste-heavier-wiki.py").read_text(encoding="utf-8")
    heavier = {
        "### Windows — heavier reverse GET (64 KiB / 256 KiB)": ("windows-latest", 3, "body_spec", 3),
        "### Linux — heavier reverse GET (64 KiB / 256 KiB)": ("ubuntu-26.04", 3, "body_spec", 3),
        "### macOS — heavier reverse GET (64 KiB / 256 KiB)": ("macos-15", 3, "body_spec", 3),
        "### Windows — POST 64 KiB request + 64 KiB response": ("windows-latest", 2, "post_spec", 2),
        "### Linux — POST 64 KiB request + 64 KiB response": ("ubuntu-26.04", 2, "post_spec", 2),
        "### macOS — POST 64 KiB request + 64 KiB response": ("macos-15", 2, "post_spec", 2),
        "### Windows — lossy / high-RTT (H2 HOL / H3 loss)": ("windows-latest", 2, "lossy_spec", 2),
        "### Linux — lossy / high-RTT (H2 HOL / H3 loss)": ("ubuntu-26.04", 2, "lossy_spec", 2),
        "### macOS — lossy / high-RTT (H2 HOL / H3 loss)": ("macos-15", 2, "lossy_spec", 2),
    }
    for heading, (osf, key_len, spec_name, arm_idx) in heavier.items():
        start, end = section(text, heading)
        mapping = {tuple(p[:key_len]): p[arm_idx] for p in spec_rows(heavier_src, spec_name, key_len + 1)}
        block = mark_rows(text[start:end], key_len, mapping, exotic_only[osf], marked)
        text = text[:start] + block + text[end:]

    arch_spec = spec_rows(heavier_src, "arch_spec", 4)
    tls_spec = spec_rows(heavier_src, "tls_spec", 2)
    nested = (
        ("### Architecture-sensitive", 3, {(p[0], p[1], p[2]): p[3] for p in arch_spec}),
        ("### TLS termination cost (H1 TLS → cleartext origin)", 1, {(p[0],): p[1] for p in tls_spec}),
    )
    for outer, key_len, mapping in nested:
        start, end = section(text, outer)
        block = text[start:end]
        for label, osf in (("#### Windows", "windows-latest"), ("#### Linux", "ubuntu-26.04"), ("#### macOS", "macos-15")):
            i = block.find(label)
            if i < 0:
                continue
            j = block.find("\n#### ", i + 1)
            if j < 0:
                j = len(block)
            block = block[:i] + mark_rows(block[i:j], key_len, mapping, exotic_only[osf], marked) + block[j:]
        text = text[:start] + block + text[end:]

    if args.local_macos_fallback_row:
        text = mark_local_fallback_rows(text, args.local_macos_fallback_row, marked)
    text = add_tier_clause(text)
    args.wiki.write_text(text, encoding="utf-8", newline="\n")
    print(f"marked {len(marked)} row(s)")
    for line in marked:
        print(f"  {line}")


if __name__ == "__main__":
    main()
