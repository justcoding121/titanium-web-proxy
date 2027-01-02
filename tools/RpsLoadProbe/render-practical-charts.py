#!/usr/bin/env python3
"""Render the benchmark and practical reverse-proxy RPS grouped bar charts (TWP / YARP / nginx / HAProxy / Envoy).

Two PNGs per OS, at most eight and seven clusters so neither chart is congested:
  - Benchmark: six core reverse wires (tiny keep-alive GET ~56 B) plus WebSocket and
    unary gRPC (8 clusters). Filename rps-benchmark-{os}.png.
  - Practical: the 64 KiB / 256 KiB GET and POST shapes a reverse proxy actually carries
    (7 clusters). Filename rps-practical-{os}.png. Skipped when every cluster is empty.

Both charts plot only `tier=core` rows, so every bar comes from the same commit.

Example (CSV):
  python3 tools/RpsLoadProbe/render-practical-charts.py \\
    --results-root tools/RpsLoadProbe/results/gha-dl/<productRunId> \\
    --bodies-root tools/RpsLoadProbe/results/gha-dl/<bodiesRunId> \\
    --post-root tools/RpsLoadProbe/results/gha-dl/<postRunId> \\
    --arch-root tools/RpsLoadProbe/results/gha-dl/<archRunId> \\
    --grpc-root tools/RpsLoadProbe/results/gha-dl/<grpcRunId> \\
    --out-dir wiki/images \\
    --title-suffix '@ <sha>'

Wiki fallback (current Performance.md reverse + heavier + gRPC tables):
  python3 tools/RpsLoadProbe/render-practical-charts.py \\
    --from-wiki wiki/Performance.md --out-dir wiki/images --title-suffix '@ <sha>'

Managed versus platform (separate probe CSVs, same arm names; optional native peer):
  python3 tools/RpsLoadProbe/render-practical-charts.py \\
    --mode managed-vs-platform --os linux \\
    --managed-csv managed.csv --platform-csv platform.csv \\
    --managed-vs-platform-out wiki/images/rps-managed-vs-platform-linux.png
"""

from __future__ import annotations

import argparse
import csv
import re
from pathlib import Path
from typing import Dict, Iterable, List, Optional, Sequence, Tuple, Union

# Benchmark chart wires (short labels → CSV arm names): the six protocol shapes that the
# reverse-proxy tables are read on, in client-protocol order. The h2c-origin and H1-TLS-origin
# variants stay in the wiki tables but are not plotted, so the chart stays readable.
# nginx H2/H3 origin stays None (stock nginx has no H2/H3 upstream).
BENCHMARK_ARMS: List[Tuple[str, str, str, Optional[str], Optional[str], Optional[str], Optional[str]]] = [
    # label, twp, yarp, nginx, haproxy, envoy (None = product-impossible)
    (
        "H1 TLS→H1c",
        "twp-reverse-http1-tls",
        "yarp-reverse-http1-tls",
        "nginx-reverse-http1-tls",
        "haproxy-reverse-http1-tls",
        "envoy-reverse-http1-tls",
        "pingora-reverse-http1-tls",
    ),
    (
        "H1 TLS→H1 TLS",
        "twp-reverse-http1-mitm",
        "yarp-reverse-http1-tls-to-https",
        "nginx-reverse-http1-tls-to-https",
        "haproxy-reverse-http1-tls-to-https",
        "envoy-reverse-http1-tls-to-https",
        "pingora-reverse-http1-tls-to-https",
    ),
    (
        "H2 TLS→H1c",
        "twp-reverse-http2-cleartext",
        "yarp-reverse-http2",
        "nginx-reverse-http2",
        "haproxy-reverse-http2",
        "envoy-reverse-http2",
        "pingora-reverse-http2",
    ),
    (
        "H2 TLS→H2 TLS",
        "twp-reverse-http2",
        "yarp-reverse-http2-to-https",
        None,
        "haproxy-reverse-http2-to-https",
        "envoy-reverse-http2-to-https",
        "pingora-reverse-http2-to-https",
    ),
    (
        "H3→H1c",
        "twp-reverse-http3-cleartext",
        "yarp-reverse-http3-cleartext",
        "nginx-reverse-http3-cleartext",
        "haproxy-reverse-http3-cleartext",
        "envoy-reverse-http3-cleartext",
        None,
    ),
    (
        "H3→H2 TLS",
        "twp-reverse-http3-to-http2",
        "yarp-reverse-http3-to-http2",
        None,
        "haproxy-reverse-http3-to-http2",
        "envoy-reverse-http3-to-http2",
        None,
    ),
]

COLORS = {
    "Titanium": "#0B6E4F",
    "YARP": "#C45C26",
    "nginx": "#2F5D8C",
    "HAProxy": "#8B4513",
    "Envoy": "#6B5B95",
    "Pingora": "#1F8A70",
}

PRODUCTS = ("Titanium", "YARP", "nginx", "HAProxy", "Envoy", "Pingora")

# Workload clusters on the tiny chart (protocol mix, not body size).
INDUSTRY_WORKLOADS: List[Tuple[str, Dict[str, Optional[str]]]] = [
    (
        "WebSocket",
        {
            "Titanium": "twp-reverse-http1-tls-duplex-ws",
            "YARP": "yarp-reverse-http1-tls-duplex-ws",
            "nginx": "nginx-reverse-http1-tls-duplex-ws",
            "HAProxy": "haproxy-reverse-http1-tls-duplex-ws",
            "Envoy": "envoy-reverse-http1-tls-duplex-ws",
        },
    ),
    (
        "gRPC unary",
        {
            "Titanium": "twp-grpc-http2",
            "YARP": "yarp-grpc-http2",
            "nginx": "nginx-grpc-http2",
            "HAProxy": "haproxy-grpc-http2",
            "Envoy": "envoy-grpc-http2",
        },
    ),
]

# Practical chart: the 64 KB / 256 KB GET and POST shapes a reverse proxy actually carries.
# X-axis order: H1 family (64 KB GET, 64 KB POST, 256 KB GET) → H2 → H3.
# label, twp, yarp, nginx, haproxy, envoy (None = product-impossible).
PRACTICAL_ARMS: List[Tuple[str, str, str, Optional[str], Optional[str], Optional[str], Optional[str]]] = [
    (
        "GET 64 KiB · H1 TLS→H1c",
        "twp-reverse-http1-tls-body64k",
        "yarp-reverse-http1-tls-body64k",
        "nginx-reverse-http1-tls-body64k",
        "haproxy-reverse-http1-tls-body64k",
        "envoy-reverse-http1-tls-body64k",
        "pingora-reverse-http1-tls-body64k",
    ),
    (
        "POST 64 KiB · H1 TLS→H1c",
        "twp-reverse-http1-tls-post64k",
        "yarp-reverse-http1-tls-post64k",
        "nginx-reverse-http1-tls-post64k",
        "haproxy-reverse-http1-tls-post64k",
        "envoy-reverse-http1-tls-post64k",
        "pingora-reverse-http1-tls-post64k",
    ),
    (
        "GET 256 KiB · H1 TLS→H1c",
        "twp-reverse-http1-tls-body256k",
        "yarp-reverse-http1-tls-body256k",
        "nginx-reverse-http1-tls-body256k",
        "haproxy-reverse-http1-tls-body256k",
        "envoy-reverse-http1-tls-body256k",
        "pingora-reverse-http1-tls-body256k",
    ),
    (
        "GET 64 KiB · H2 TLS→H1c",
        "twp-reverse-http2-cleartext-body64k",
        "yarp-reverse-http2-body64k",
        "nginx-reverse-http2-body64k",
        "haproxy-reverse-http2-body64k",
        "envoy-reverse-http2-body64k",
        "pingora-reverse-http2-body64k",
    ),
    (
        "GET 256 KiB · H2 TLS→H1c",
        "twp-reverse-http2-cleartext-body256k",
        "yarp-reverse-http2-body256k",
        "nginx-reverse-http2-body256k",
        "haproxy-reverse-http2-body256k",
        "envoy-reverse-http2-body256k",
        "pingora-reverse-http2-body256k",
    ),
    (
        "GET 64 KiB · H2 TLS→H2 TLS",
        "twp-reverse-http2-to-https-body64k",
        "yarp-reverse-http2-to-https-body64k",
        None,
        "haproxy-reverse-http2-to-https-body64k",
        "envoy-reverse-http2-to-https-body64k",
        "pingora-reverse-http2-to-https-body64k",
    ),
    (
        "GET 64 KiB · H3→H1c",
        "twp-reverse-http3-cleartext-body64k",
        "yarp-reverse-http3-cleartext-body64k",
        "nginx-reverse-http3-cleartext-body64k",
        "haproxy-reverse-http3-cleartext-body64k",
        "envoy-reverse-http3-cleartext-body64k",
        None,
    ),
]

WIRE_COUNT = len(BENCHMARK_ARMS)
PRACTICAL_COUNT = len(PRACTICAL_ARMS)

OS_SPECS = (
    ("linux", "Linux", ("ubuntu-26.04", "ubuntu-latest"), "4-core / 16 GiB"),
    ("windows", "Windows", ("windows-latest",), "4-core / 16 GiB"),
    ("macos", "macOS", ("macos-15",), "Apple Silicon 3-core / 7 GB"),
)

BENCHMARK_FOOTER_PREFIX = (
    "Wires: tiny keep-alive GET (~56 B) · Workloads: WebSocket / gRPC (RPC/s)"
)

PRACTICAL_FOOTER_PREFIX = (
    "Practical 64 KiB / 256 KiB GET and POST on the wires a reverse proxy carries"
)


def os_runner_spec(os_key: str) -> str:
    for key, _title, _folder_keys, spec in OS_SPECS:
        if key == os_key:
            return spec
    return "4-core / 16 GiB"


def benchmark_footer(os_key: str) -> str:
    return f"{BENCHMARK_FOOTER_PREFIX} · GitHub Actions {os_runner_spec(os_key)}"


def practical_footer(os_key: str) -> str:
    return f"{PRACTICAL_FOOTER_PREFIX} · GitHub Actions {os_runner_spec(os_key)}"


# Benchmark wire label → (client, origin) cells in wiki Performance.md reverse tables.
WIKI_WIRE_CELLS: Dict[str, Tuple[str, str]] = {
    "H1 TLS→H1c": ("HTTP/1 · TLS", "HTTP/1 · plain"),
    "H1 TLS→H1 TLS": ("HTTP/1 · TLS", "HTTP/1 · TLS"),
    "H2 TLS→H1c": ("HTTP/2 · TLS", "HTTP/1 · plain"),
    "H2 TLS→H2 TLS": ("HTTP/2 · TLS", "HTTP/2 · TLS"),
    "H3→H1c": ("HTTP/3 · QUIC", "HTTP/1 · plain"),
    "H3→H2 TLS": ("HTTP/3 · QUIC", "HTTP/2 · TLS"),
}

# Practical chart wiki cells: (body_or_None_for_post, client, origin) → cluster index.
WIKI_PRACTICAL_CELLS: Dict[Tuple[Optional[str], str, str], int] = {
    ("64 KiB", "HTTP/1 · TLS", "HTTP/1 · plain"): 0,
    (None, "HTTP/1 · TLS", "HTTP/1 · plain"): 1,  # POST table (no Body col)
    ("256 KiB", "HTTP/1 · TLS", "HTTP/1 · plain"): 2,
    ("64 KiB", "HTTP/2 · TLS", "HTTP/1 · plain"): 3,
    ("256 KiB", "HTTP/2 · TLS", "HTTP/1 · plain"): 4,
    ("64 KiB", "HTTP/2 · TLS", "HTTP/2 · TLS"): 5,
    ("64 KiB", "HTTP/3 · QUIC", "HTTP/1 · plain"): 6,
}

HEADING_TO_OS = {
    "Windows — Titanium vs nginx vs YARP": "windows",
    "Linux — Titanium vs nginx vs YARP": "linux",
    "macOS — Titanium vs nginx vs YARP": "macos",
    "Windows — Titanium vs nginx vs HAProxy vs Envoy vs YARP": "windows",
    "Linux — Titanium vs nginx vs HAProxy vs Envoy vs YARP": "linux",
    "macOS — Titanium vs nginx vs HAProxy vs Envoy vs YARP": "macos",
    "Windows — reverse-proxy peer comparison": "windows",
    "Linux — reverse-proxy peer comparison": "linux",
    "macOS — reverse-proxy peer comparison": "macos",
}

CELL_RE = re.compile(r"\*{0,2}(\d[\d,]*)")
# Exotic rows carry ◇ and local macOS fallback rows carry °. Older pastes used U+2020 / U+2021.
# Strip them before matching a wire.
_TIER_MARKS = "\u25c7\u00b0\u2020\u2021"


def strip_tier_marks(text: str) -> str:
    for ch in _TIER_MARKS:
        text = text.replace(ch, "")
    return " ".join(text.split())


def is_md_sep(line: str) -> bool:
    s = line.strip()
    return s.startswith("|") and bool(re.match(r"^\|[\s\-:|]+\|$", s))


def parse_rps_cell(cell: str) -> Optional[float]:
    t = cell.strip()
    if "Not possible" in t or "Not measured" in t or t in ("", "—", "-"):
        return None
    m = CELL_RE.search(t.replace(",", ""))
    if not m:
        return None
    v = float(m.group(1).replace(",", ""))
    if v == 0:
        return None
    return v


def _product_row_from_header(header: Sequence[str], cols: Sequence[str]) -> Dict[str, Optional[float]]:
    """Map peer RPS columns by header name (merged sustain/peak cells; HAProxy/Envoy may be omitted)."""
    idx = {h: i for i, h in enumerate(header)}
    mapping = {
        "Titanium": ("TWP", "TWP sustain", "Titanium"),
        "nginx": ("nginx", "nginx sustain"),
        "HAProxy": ("HAProxy", "HAProxy sustain"),
        "Envoy": ("Envoy", "Envoy sustain"),
        "Pingora": ("Pingora", "Pingora sustain"),
        "YARP": ("YARP", "YARP sustain"),
    }
    out: Dict[str, Optional[float]] = {}
    for product, names in mapping.items():
        i = None
        for name in names:
            if name in idx:
                i = idx[name]
                break
        out[product] = parse_rps_cell(cols[i]) if i is not None and i < len(cols) else None
    return out


def _product_row_from_cols(cols: Sequence[str], *, offset: int = 0) -> Dict[str, Optional[float]]:
    """Legacy fixed-offset parse when header is unavailable (merged peer columns)."""
    i = offset
    # Merged: [labels..., TWP, nginx, HAProxy?, Envoy?, YARP]
    # With HAProxy/Envoy: need i+6; without: i+4
    if len(cols) >= i + 7:
        return {
            "Titanium": parse_rps_cell(cols[i + 2]),
            "nginx": parse_rps_cell(cols[i + 3]),
            "HAProxy": parse_rps_cell(cols[i + 4]),
            "Envoy": parse_rps_cell(cols[i + 5]),
            "YARP": parse_rps_cell(cols[i + 6]),
        }
    return {
        "Titanium": parse_rps_cell(cols[i + 2]) if len(cols) > i + 2 else None,
        "nginx": parse_rps_cell(cols[i + 3]) if len(cols) > i + 3 else None,
        "HAProxy": None,
        "Envoy": None,
        "YARP": parse_rps_cell(cols[i + 4]) if len(cols) > i + 4 else None,
    }


def parse_wiki_benchmark(md: str) -> Dict[str, Dict[str, List[Optional[float]]]]:
    """Build per-OS product series aligned with BENCHMARK_ARMS + INDUSTRY_WORKLOADS."""
    empty = {p: [None] * (WIRE_COUNT + len(INDUSTRY_WORKLOADS)) for p in PRODUCTS}
    out: Dict[str, Dict[str, List[Optional[float]]]] = {
        "windows": {p: list(empty[p]) for p in PRODUCTS},
        "linux": {p: list(empty[p]) for p in PRODUCTS},
        "macos": {p: list(empty[p]) for p in PRODUCTS},
    }

    wire_index = {label: i for i, (label, *_rest) in enumerate(BENCHMARK_ARMS)}
    ws_idx = WIRE_COUNT + 0
    grpc_idx = WIRE_COUNT + 1

    # --- reverse 5×5 → benchmark wires ---
    current_os: Optional[str] = None
    in_reverse = False
    in_table = False
    table_header: List[str] = []
    for line in md.splitlines():
        if line.startswith("## "):
            title = line[3:].strip()
            current_os = HEADING_TO_OS.get(title)
            in_reverse = False
            in_table = False
            table_header = []
            continue
        if current_os is None:
            continue
        if line.startswith("### Reverse"):
            in_reverse = True
            in_table = False
            table_header = []
            continue
        if line.startswith("### ") and not line.startswith("### Reverse"):
            in_reverse = False
            in_table = False
            table_header = []
            continue
        if not in_reverse:
            continue
        if line.startswith("| Client | Origin |"):
            in_table = True
            table_header = [c.strip() for c in line.strip().strip("|").split("|")]
            continue
        if in_table and is_md_sep(line):
            continue
        if in_table and line.startswith("|"):
            cols = [c.strip() for c in line.strip().strip("|").split("|")]
            if len(cols) < 4:
                continue
            client, origin = strip_tier_marks(cols[0]), strip_tier_marks(cols[1])
            vals = (
                _product_row_from_header(table_header, cols)
                if table_header
                else _product_row_from_cols(cols)
            )
            for label, cell in WIKI_WIRE_CELLS.items():
                if (client, origin) != cell:
                    continue
                idx = wire_index[label]
                for product in PRODUCTS:
                    out[current_os][product][idx] = vals[product]
        elif in_table and not line.startswith("|"):
            in_table = False
            table_header = []

    # --- WebSocket from architecture-sensitive ---
    arch_os: Optional[str] = None
    in_arch_table = False
    arch_header: List[str] = []
    for line in md.splitlines():
        if line.startswith("#### Windows"):
            arch_os = "windows"
            in_arch_table = False
            arch_header = []
            continue
        if line.startswith("#### Linux"):
            arch_os = "linux"
            in_arch_table = False
            arch_header = []
            continue
        if line.startswith("#### macOS"):
            arch_os = "macos"
            in_arch_table = False
            arch_header = []
            continue
        if line.startswith("#### ") and arch_os is not None:
            arch_os = None
            in_arch_table = False
            arch_header = []
            continue
        if arch_os is None:
            continue
        if line.startswith("| Scenario | Client | Origin |"):
            in_arch_table = True
            arch_header = [c.strip() for c in line.strip().strip("|").split("|")]
            continue
        if in_arch_table and is_md_sep(line):
            continue
        if in_arch_table and line.startswith("|"):
            cols = [c.strip() for c in line.strip().strip("|").split("|")]
            if len(cols) < 5:
                continue
            if "WebSocket" in cols[0]:
                vals = (
                    _product_row_from_header(arch_header, cols)
                    if arch_header
                    else _product_row_from_cols(cols, offset=1)
                )
                for product in PRODUCTS:
                    out[arch_os][product][ws_idx] = vals[product]
        elif in_arch_table and not line.startswith("|"):
            in_arch_table = False
            arch_header = []

    # --- Unary gRPC (H2 TLS only; ignore H2 TLS → h2c and later stubs) ---
    in_grpc = False
    in_grpc_table = False
    grpc_header: List[str] = []
    grpc_os_map = {"Windows": "windows", "Linux": "linux", "macOS": "macos"}
    for line in md.splitlines():
        if line.startswith("## Unary gRPC (H2 TLS)") and "h2c" not in line:
            in_grpc = True
            in_grpc_table = False
            grpc_header = []
            continue
        if in_grpc and line.startswith("## "):
            break
        if not in_grpc:
            continue
        if line.startswith("| OS |"):
            in_grpc_table = True
            grpc_header = [c.strip() for c in line.strip().strip("|").split("|")]
            continue
        if in_grpc_table and is_md_sep(line):
            continue
        if in_grpc_table and line.startswith("|"):
            cols = [c.strip() for c in line.strip().strip("|").split("|")]
            if len(cols) < 3:
                continue
            key = grpc_os_map.get(cols[0])
            if not key:
                continue
            by_name = {h: cols[i] if i < len(cols) else "" for i, h in enumerate(grpc_header)}
            out[key]["Titanium"][grpc_idx] = parse_rps_cell(by_name.get("Titanium", cols[1] if len(cols) > 1 else ""))
            out[key]["YARP"][grpc_idx] = parse_rps_cell(by_name.get("YARP", cols[2] if len(cols) > 2 else ""))
            out[key]["nginx"][grpc_idx] = parse_rps_cell(by_name.get("nginx", ""))
            out[key]["HAProxy"][grpc_idx] = parse_rps_cell(by_name.get("HAProxy", ""))
            out[key]["Envoy"][grpc_idx] = parse_rps_cell(by_name.get("Envoy", ""))
        elif in_grpc_table and not line.startswith("|"):
            in_grpc_table = False
            grpc_header = []

    return out


def parse_wiki_practical(md: str) -> Dict[str, Dict[str, List[Optional[float]]]]:
    """Build per-OS product series aligned with PRACTICAL_ARMS from wiki tables."""
    empty = {p: [None] * PRACTICAL_COUNT for p in PRODUCTS}
    out: Dict[str, Dict[str, List[Optional[float]]]] = {
        "windows": {p: list(empty[p]) for p in PRODUCTS},
        "linux": {p: list(empty[p]) for p in PRODUCTS},
        "macos": {p: list(empty[p]) for p in PRODUCTS},
    }

    # --- heavier reverse GET ---
    body_os: Optional[str] = None
    in_body_table = False
    body_header: List[str] = []
    for line in md.splitlines():
        if line.startswith("### Windows — heavier reverse GET"):
            body_os = "windows"
            in_body_table = False
            body_header = []
            continue
        if line.startswith("### Linux — heavier reverse GET"):
            body_os = "linux"
            in_body_table = False
            body_header = []
            continue
        if line.startswith("### macOS — heavier reverse GET"):
            body_os = "macos"
            in_body_table = False
            body_header = []
            continue
        if line.startswith("### ") and body_os is not None and "heavier reverse GET" not in line:
            body_os = None
            in_body_table = False
            body_header = []
            continue
        if body_os is None:
            continue
        if line.startswith("| Body | Client | Origin |") or line.startswith("| Size | Client | Origin |"):
            in_body_table = True
            body_header = [c.strip() for c in line.strip().strip("|").split("|")]
            continue
        if in_body_table and is_md_sep(line):
            continue
        if in_body_table and line.startswith("|"):
            cols = [c.strip() for c in line.strip().strip("|").split("|")]
            if len(cols) < 5:
                continue
            key = (strip_tier_marks(cols[0]), strip_tier_marks(cols[1]), strip_tier_marks(cols[2]))
            idx = WIKI_PRACTICAL_CELLS.get(key)
            if idx is None:
                continue
            vals = (
                _product_row_from_header(body_header, cols)
                if body_header
                else _product_row_from_cols(cols, offset=1)
            )
            for product in PRODUCTS:
                out[body_os][product][idx] = vals[product]
        elif in_body_table and not line.startswith("|"):
            in_body_table = False
            body_header = []

    # --- POST 64 KiB (H1 TLS→H1c only for practical heavier chart) ---
    post_os: Optional[str] = None
    in_post_table = False
    post_header: List[str] = []
    for line in md.splitlines():
        if line.startswith("### Windows — POST"):
            post_os = "windows"
            in_post_table = False
            post_header = []
            continue
        if line.startswith("### Linux — POST"):
            post_os = "linux"
            in_post_table = False
            post_header = []
            continue
        if line.startswith("### macOS — POST"):
            post_os = "macos"
            in_post_table = False
            post_header = []
            continue
        if line.startswith("### ") and post_os is not None and "POST" not in line:
            post_os = None
            in_post_table = False
            post_header = []
            continue
        if post_os is None:
            continue
        if line.startswith("| Client | Origin |"):
            in_post_table = True
            post_header = [c.strip() for c in line.strip().strip("|").split("|")]
            continue
        if in_post_table and is_md_sep(line):
            continue
        if in_post_table and line.startswith("|"):
            cols = [c.strip() for c in line.strip().strip("|").split("|")]
            if len(cols) < 4:
                continue
            key = (None, strip_tier_marks(cols[0]), strip_tier_marks(cols[1]))
            idx = WIKI_PRACTICAL_CELLS.get(key)
            if idx is None:
                continue
            vals = (
                _product_row_from_header(post_header, cols)
                if post_header
                else _product_row_from_cols(cols)
            )
            for product in PRODUCTS:
                out[post_os][product][idx] = vals[product]
        elif in_post_table and not line.startswith("|"):
            in_post_table = False
            post_header = []

    return out


def series_has_any(series: Dict[str, List[Optional[float]]]) -> bool:
    """True if any product has a positive sustain value."""
    for product in PRODUCTS:
        for v in series.get(product) or []:
            if v is not None and float(v) > 0:
                return True
    return False


def median(vals: Sequence[float]) -> Optional[float]:
    if not vals:
        return None
    s = sorted(vals)
    return s[(len(s) - 1) // 2]


def plot_packed_product_bars(
    ax,
    series: Dict[str, List[Optional[float]]],
    x,
    *,
    products: Sequence[str] = PRODUCTS,
    colors: Optional[Dict[str, str]] = None,
    bar_width: float = 0.14,
    legend_once: bool = True,
    add_legend_labels: bool = True,
) -> float:
    """Draw per-cluster packed bars; omit None and <=0 so no empty slots remain.

    Surviving peers keep a constant bar width and are packed edge-to-edge, then
    centered on the cluster. Missing 0 / n/a slots collapse; remaining bars do
    not grow to fill the five-product group.
    """
    palette = colors or COLORS
    labeled: set = set()
    ymax = 1.0
    for i, xi in enumerate(x):
        present: List[Tuple[str, float]] = []
        for product in products:
            vals = series.get(product)
            if not vals or i >= len(vals):
                continue
            v = vals[i]
            if v is None:
                continue
            h = float(v)
            if h <= 0:
                continue
            present.append((product, h))
        n = len(present)
        if n == 0:
            continue
        start = float(xi) - (n - 1) * bar_width / 2.0
        for j, (product, h) in enumerate(present):
            label = None
            if add_legend_labels:
                if legend_once:
                    if product not in labeled:
                        label = product
                        labeled.add(product)
                else:
                    label = product
            ax.bar(
                start + j * bar_width,
                h,
                bar_width,
                label=label,
                color=palette[product],
                edgecolor="white",
                linewidth=0.4,
                zorder=3,
            )
            ymax = max(ymax, h)
    return ymax


# One-row product legend in upper-right. This first limit is conservative;
# render_chart then drops major y ticks while the real legend box still clears.
_LEGEND_HEIGHT_FRAC = 0.24
_LEGEND_CLEARANCE_FRAC = 0.06
_LEGEND_RIGHT_CLUSTERS = 5
# Pixels between a bar top and the legend frame after that one-tick drop.
_LEGEND_GAP_PX = 12
# Share of the axis kept above the tallest bar so it does not meet the top spine.
_TOP_HEADROOM_FRAC = 0.08


def ylim_clearing_legend(
    series: Dict[str, List[Optional[float]]],
    n_clusters: int,
    ymax: float,
) -> float:
    """Y max with base headroom, raised further when tall bars sit under the legend."""
    base = max(ymax * 1.12, 1.0)
    if n_clusters <= 0:
        return base
    right_start = max(0, n_clusters - min(_LEGEND_RIGHT_CLUSTERS, n_clusters))
    right_max = 0.0
    for product in PRODUCTS:
        vals = series.get(product) or []
        for i in range(right_start, min(n_clusters, len(vals))):
            v = vals[i]
            if v is None:
                continue
            h = float(v)
            if h > right_max:
                right_max = h
    if right_max <= 0:
        return base
    usable = 1.0 - _LEGEND_HEIGHT_FRAC - _LEGEND_CLEARANCE_FRAC
    needed = right_max / usable
    return max(base, needed)


def _legend_gap_px(fig, ax) -> float:
    """Smallest vertical gap (px) between a bar under the legend and the legend frame."""
    renderer = fig.canvas.get_renderer()
    legend = ax.get_legend()
    if legend is None:
        return 1e9
    box = legend.get_window_extent(renderer)
    worst = 1e9
    for container in ax.containers:
        for rect in container:
            height = rect.get_height()
            if not height or height <= 0:
                continue
            bar = rect.get_window_extent(renderer)
            x_overlap = min(bar.x1, box.x1) - max(bar.x0, box.x0)
            if x_overlap > 2:
                worst = min(worst, box.y0 - bar.y1)
    return worst


def _tallest_bar(ax) -> float:
    tallest = 0.0
    for container in ax.containers:
        for rect in container:
            height = rect.get_height() or 0
            if height > tallest:
                tallest = float(height)
    return tallest


def lower_top_tick_one_step(fig, ax) -> bool:
    """Drop the highest y tick one step when bars still clear the legend and the frame.

    Returns True when the axis max changed. The first ylim often rounds up to an
    extra grid line. Use the next-lower labeled tick when the legend still has
    ``_LEGEND_GAP_PX`` of room and the tallest bar keeps ``_TOP_HEADROOM_FRAC``
    under the axis top.
    """
    from matplotlib.ticker import AutoLocator, MultipleLocator

    fig.canvas.draw()
    original = ax.get_ylim()[1]
    ticks = [t for t in ax.get_yticks() if t > 1 and t <= original + 1e-6]
    if len(ticks) < 2:
        return False
    top = ticks[-1]
    step = top - ticks[-2]
    target = top - step
    ax.yaxis.set_major_locator(MultipleLocator(step))

    def gap_at(limit: float) -> float:
        ax.set_ylim(0, limit)
        fig.canvas.draw()
        shown = [t for t in ax.get_yticks() if t > 1 and t <= limit + step * 1e-6]
        if not shown or abs(shown[-1] - target) > step * 0.01:
            return -1e9
        return _legend_gap_px(fig, ax)

    def restore() -> None:
        ax.yaxis.set_major_locator(AutoLocator())
        ax.set_ylim(0, original)

    # Stay under the old top tick so that label is not drawn.
    hi = top - step * 1e-4
    tallest = _tallest_bar(ax)
    floor = target
    if tallest > 0 and _TOP_HEADROOM_FRAC < 1:
        floor = max(floor, tallest / (1.0 - _TOP_HEADROOM_FRAC))
    if floor >= hi or gap_at(hi) < _LEGEND_GAP_PX:
        restore()
        return False
    if gap_at(floor) >= _LEGEND_GAP_PX:
        ax.set_ylim(0, floor)
        return True

    lo = floor
    best = hi
    for _ in range(16):
        mid = (lo + best) / 2.0
        if gap_at(mid) >= _LEGEND_GAP_PX:
            best = mid
        else:
            lo = mid
    ax.set_ylim(0, best)
    return True


def _repeat_chunks(rows: List[dict]) -> List[List[dict]]:
    """Split one arm's rows into repeats without assuming a 4-step concurrency ladder.

    The probe writes each repeat's steps in ascending order, so a step that is not higher than
    the previous one starts a new repeat. A fixed 4-step chunk mis-grouped a 2-step run
    (rps-suite tier core default 16,64) and a 1-step run (tier exotic 64), which made c=64 look
    absent and dropped those arms from the charts.
    """
    chunks: List[List[dict]] = []
    current: List[dict] = []
    previous: Optional[int] = None
    for row in rows:
        try:
            step = int(row.get("concurrency") or 0)
        except ValueError:
            step = 0
        if previous is not None and step <= previous and current:
            chunks.append(current)
            current = []
        current.append(row)
        previous = step
    if current:
        chunks.append(current)
    return chunks


def arm_sustain_c64(csv_path: Path, arm: str) -> Optional[float]:
    """Sustain RPS @ c=64. Median of SLO-passing repeats; 0 if all c=64 steps miss SLO."""
    rows = [r for r in csv.DictReader(csv_path.open(newline="")) if r.get("arm") == arm]
    if not rows:
        return None
    sustains: List[float] = []
    saw_c64 = False
    for chunk in _repeat_chunks(rows):
        c64_ok = [r for r in chunk if r.get("concurrency") == "64" and r.get("meets_slo") == "1"]
        if c64_ok:
            sustains.append(float(c64_ok[-1]["rps"]))
            saw_c64 = True
        else:
            c64_any = [r for r in chunk if r.get("concurrency") == "64"]
            if c64_any:
                saw_c64 = True
    if sustains:
        return median(sustains)
    # Misaligned repeats (e.g. a pass missing c=64) — still use any SLO-pass c=64 rows.
    ok_any = [
        float(r["rps"])
        for r in rows
        if r.get("concurrency") == "64" and r.get("meets_slo") == "1"
    ]
    if ok_any:
        return median(ok_any)
    if not saw_c64:
        return None
    return 0.0


def parse_path_list(values: Optional[Sequence[Union[Path, str]]]) -> List[Path]:
    """Expand repeated flags and comma-separated paths."""
    out: List[Path] = []
    for v in values or []:
        for part in str(v).split(","):
            part = part.strip()
            if part:
                out.append(Path(part))
    return out


def _is_retired_mac_intel(path: Path) -> bool:
    """Former `macos-15-intel` runners must never feed macOS charts."""
    low = str(path).lower().replace("\\", "/")
    return "macos-15-intel" in low or "/macos-latest/" in low or "macos-latest-" in low


def find_csv(results_root: Path, os_keys: Iterable[str]) -> Optional[Path]:
    for key in os_keys:
        for pattern in (
            f"rps-csv-{key}/*.csv",
            f"rps-csv-{key}-*/*.csv",
            f"{key}/*.csv",
            f"**/*{key}*/**/*.csv",
            f"**/*{key}*.csv",
        ):
            hits = [
                p
                for p in sorted(results_root.glob(pattern))
                if not _is_retired_mac_intel(p)
                # `macos-15` must not match `macos-15-intel` via substring globs.
                and (key != "macos-15" or "macos-15-intel" not in str(p).lower().replace("\\", "/"))
            ]
            if hits:
                return hits[0]
    return None


def find_csvs(results_roots: Sequence[Path], os_keys: Iterable[str]) -> List[Path]:
    """Every shard CSV for this OS. One suite run holds many rps-csv-<os>-shard-* folders."""
    seen: set = set()
    out: List[Path] = []
    for root in results_roots:
        matched = False
        for key in os_keys:
            for pattern in (
                f"rps-csv-{key}/*.csv",
                f"rps-csv-{key}-*/*.csv",
                f"{key}/*.csv",
            ):
                for path in sorted(root.glob(pattern)):
                    if _is_retired_mac_intel(path):
                        continue
                    if key == "macos-15" and "macos-15-intel" in str(path).lower().replace("\\", "/"):
                        continue
                    matched = True
                    if path not in seen:
                        seen.add(path)
                        out.append(path)
        if matched:
            continue
        found = find_csv(root, os_keys)
        if found and found not in seen:
            seen.add(found)
            out.append(found)
    return out


def gha_dl_sibling_roots(results_root: Path) -> List[Path]:
    """Other gha-dl/<runId> folders beside a primary run (workload CSV defaults)."""
    run_dir = results_root
    if not run_dir.is_dir():
        run_dir = results_root.parent
    gha_dl = run_dir.parent
    if gha_dl.name != "gha-dl":
        return [run_dir]
    return sorted(p for p in gha_dl.iterdir() if p.is_dir())


def arm_sustain_union(csv_paths: Sequence[Path], arm: Optional[str]) -> Optional[float]:
    """Best sustain across CSVs (overlay peer-fix runs over older 0-RPS product rows)."""
    if arm is None:
        return None
    best: Optional[float] = None
    for path in csv_paths:
        val = arm_sustain_c64(path, arm)
        if val is None:
            continue
        if best is None or val > best:
            best = val
    return best


def grpc_arm_union(csv_paths: Sequence[Path], prefix: str, fallback: Optional[str]) -> Optional[str]:
    """Resolve the *unary* gRPC arm for a product; never a streaming shape.

    Shard CSVs are separate files, so the same product's unary and streaming arms can land in
    different files. Only the unary names are acceptable here: a first-match-wins scan over
    ``<prefix>-*grpc*`` picks ``<prefix>-grpc-bidi-stream-h2c`` (alphabetically first) and would
    plot a streaming number in the unary cluster, comparing TWP unary against a peer's bidi RPC
    rate. The candidate list is therefore the exact unary set.
    """
    unary = fallback or f"{prefix}-grpc-http2"
    candidates = [unary]
    h2c = f"{prefix}-grpc-h2c"
    if h2c not in candidates:
        candidates.append(h2c)
    for path in csv_paths:
        arms = {r.get("arm") for r in csv.DictReader(path.open(newline="")) if r.get("arm")}
        for candidate in candidates:
            if candidate in arms:
                return candidate
    return None


def collect_benchmark_series(csv_paths: Sequence[Path]) -> Dict[str, List[Optional[float]]]:
    """Return product → list of RPS aligned with BENCHMARK_ARMS (None = missing)."""
    out: Dict[str, List[Optional[float]]] = {p: [] for p in PRODUCTS}
    for _label, twp, yarp, nginx, haproxy, envoy, pingora in BENCHMARK_ARMS:
        out["Titanium"].append(arm_sustain_union(csv_paths, twp))
        out["YARP"].append(arm_sustain_union(csv_paths, yarp))
        for product, arm in (("nginx", nginx), ("HAProxy", haproxy), ("Envoy", envoy), ("Pingora", pingora)):
            if arm is None:
                out[product].append(None)
            else:
                out[product].append(arm_sustain_union(csv_paths, arm))
    return out


def collect_workload_series(
    arch_csvs: Sequence[Path],
    grpc_csvs: Sequence[Path],
) -> Dict[str, List[Optional[float]]]:
    """WebSocket / gRPC @ c=64 from mode-specific CSV unions."""
    sources = {
        "WebSocket": arch_csvs,
        "gRPC unary": grpc_csvs,
    }
    prefix_map = {
        "Titanium": "twp",
        "YARP": "yarp",
        "nginx": "nginx",
        "HAProxy": "haproxy",
        "Envoy": "envoy",
        "Pingora": "pingora",
    }
    out: Dict[str, List[Optional[float]]] = {p: [] for p in PRODUCTS}
    for label, arms in INDUSTRY_WORKLOADS:
        csv_paths = sources[label]
        for product in PRODUCTS:
            arm = arms.get(product)
            if label == "gRPC unary":
                arm = grpc_arm_union(csv_paths, prefix_map[product], arm)
            out[product].append(arm_sustain_union(csv_paths, arm))
    return out


def collect_practical_series(
    bodies_csvs: Sequence[Path],
    post_csvs: Sequence[Path],
) -> Dict[str, List[Optional[float]]]:
    """Return product → list of RPS aligned with PRACTICAL_ARMS."""
    out: Dict[str, List[Optional[float]]] = {p: [] for p in PRODUCTS}
    for label, twp, yarp, nginx, haproxy, envoy, pingora in PRACTICAL_ARMS:
        csv_paths = post_csvs if "POST" in label else bodies_csvs
        out["Titanium"].append(arm_sustain_union(csv_paths, twp))
        out["YARP"].append(arm_sustain_union(csv_paths, yarp))
        for product, arm in (("nginx", nginx), ("HAProxy", haproxy), ("Envoy", envoy), ("Pingora", pingora)):
            if arm is None:
                out[product].append(None)
            else:
                out[product].append(arm_sustain_union(csv_paths, arm))
    return out


def merge_series(
    wire: Dict[str, List[Optional[float]]],
    workload: Dict[str, List[Optional[float]]],
) -> Dict[str, List[Optional[float]]]:
    return {p: list(wire[p]) + list(workload[p]) for p in PRODUCTS}


def render_chart(
    series: Dict[str, List[Optional[float]]],
    os_title: str,
    out_path: Path,
    title_suffix: str,
    labels: Optional[Sequence[str]] = None,
    footer: Optional[str] = None,
    workload_start: Optional[int] = None,
    title_template: str = "Reverse proxy RPS — {os}",
) -> None:
    import matplotlib

    matplotlib.use("Agg")
    import matplotlib.pyplot as plt
    import numpy as np

    labels = list(labels) if labels is not None else [a[0] for a in PRACTICAL_ARMS]
    x = np.arange(len(labels), dtype=float)

    # One figure size for both charts so README / website scale the legend identically.
    fig, ax = plt.subplots(figsize=(14.5, 5.8), dpi=140)
    ymax = plot_packed_product_bars(ax, series, x)

    if workload_start is not None and 0 < workload_start < len(labels):
        ax.axvline(
            workload_start - 0.5,
            color="#888888",
            linestyle="--",
            linewidth=1.0,
            zorder=2,
            alpha=0.7,
        )

    ax.set_ylabel("Sustain RPS @ concurrency 64", fontsize=13)
    title = title_template.format(os=os_title)
    if title_suffix:
        title = f"{title} {title_suffix}"
    ax.set_title(title, fontsize=15)
    ax.set_xticks(x)
    ax.set_xticklabels(labels, rotation=18, ha="right", fontsize=12)
    ax.tick_params(axis="y", labelsize=12)
    ax.set_ylim(0, ylim_clearing_legend(series, len(labels), ymax))
    ax.yaxis.set_major_formatter(plt.FuncFormatter(lambda v, _: f"{int(v):,}"))
    ax.grid(axis="y", linestyle=":", alpha=0.45, zorder=0)
    ax.legend(
        loc="upper right",
        framealpha=0.92,
        ncols=5,
        fontsize=13,
        handlelength=1.4,
        handleheight=1.4,
        borderpad=0.45,
        labelspacing=0.45,
        columnspacing=1.0,
        handletextpad=0.5,
        borderaxespad=0.2,
    )
    ax.set_axisbelow(True)
    fig.text(
        0.01,
        0.01,
        footer or tiny_footer("linux"),
        fontsize=12,
        color="#444444",
    )
    fig.tight_layout(rect=(0, 0.06, 1, 1))
    # Keep dropping a grid step while the legend and the top spine still clear.
    for _ in range(4):
        if not lower_top_tick_one_step(fig, ax):
            break
    out_path.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(out_path, bbox_inches="tight")
    plt.close(fig)


# Managed-versus-platform clusters. Exact probe arm names, first match wins.
MANAGED_PLATFORM_CLUSTERS: List[Tuple[str, Tuple[str, ...]]] = [
    ("H1 TLS", ("twp-reverse-http1-tls", "twp-reverse-http1-mitm")),
    ("H2 TLS", ("twp-reverse-http2", "twp-reverse-http2-to-https")),
    ("H3", ("twp-reverse-http3", "twp-reverse-http3-cleartext")),
    ("WebSocket", ("twp-reverse-http1-tls-duplex-ws-h1tls", "twp-reverse-http1-tls-duplex-ws")),
    ("gRPC", ("twp-grpc-http2",)),
]

MANAGED_PLATFORM_COLORS = {
    "Managed Default": "#0B6E4F",
    "Platform Stack": "#2F5D8C",
    "Peer": "#6B5B95",
    "Native Peer": "#6B5B95",
}


def _c64_samples(csv_path: Path, arm: str) -> List[dict]:
    """c=64 rows chosen the same way as arm_sustain_c64, kept so RPS and CPU stay paired."""
    rows = [r for r in csv.DictReader(csv_path.open(newline="")) if r.get("arm") == arm]
    if not rows:
        return []
    chosen: List[dict] = []
    saw_c64 = False
    for chunk in _repeat_chunks(rows):
        passed = [r for r in chunk if r.get("concurrency") == "64" and r.get("meets_slo") == "1"]
        if passed:
            chosen.append(passed[-1])
            saw_c64 = True
        elif any(r.get("concurrency") == "64" for r in chunk):
            saw_c64 = True
    if chosen:
        return chosen
    passed_any = [r for r in rows if r.get("concurrency") == "64" and r.get("meets_slo") == "1"]
    if passed_any:
        return passed_any
    if not saw_c64:
        return []
    missed = [r for r in rows if r.get("concurrency") == "64"]
    return missed[:1]


def _proxy_us(row: dict) -> Optional[float]:
    """CPU microseconds per request from the probe's proxy_cpu_avg_pct column."""
    try:
        rps = float(row.get("rps") or 0)
        cpu = float((row.get("proxy_cpu_avg_pct") or "").strip() or "nan")
        cpus = float((row.get("sample_cpu_count") or "").strip() or "nan")
    except ValueError:
        return None
    if rps <= 0 or cpus <= 0 or cpu != cpu:
        return None
    return cpu * cpus / 100.0 / rps * 1e6


def _sample_rps_and_us(samples: Sequence[dict]) -> Tuple[Optional[float], Optional[float]]:
    if not samples:
        return None, None
    rps_values = []
    us_values = []
    for row in samples:
        try:
            rps_values.append(float(row.get("rps") or 0))
        except ValueError:
            continue
        us = _proxy_us(row)
        if us is not None:
            us_values.append(us)
    if not rps_values:
        return None, None
    rps = median(rps_values)
    us = median(us_values) if us_values else None
    return rps, us


def _cluster_point(csv_path: Path, arms: Sequence[str]) -> Tuple[Optional[float], Optional[float]]:
    present = set()
    with csv_path.open(newline="") as handle:
        for row in csv.DictReader(handle):
            arm = row.get("arm")
            if arm:
                present.add(arm)
    for arm in arms:
        if arm in present:
            return _sample_rps_and_us(_c64_samples(csv_path, arm))
    return None, None


def _format_ratio(managed: Optional[float], platform: Optional[float]) -> Optional[str]:
    if managed is None or platform is None or managed <= 0 or platform <= 0:
        return None
    return f"{managed / platform:.2f}×"


def _format_us(us: Optional[float]) -> Optional[str]:
    if us is None or us <= 0:
        return None
    if us >= 100:
        return f"{us:.0f} µs"
    if us >= 10:
        return f"{us:.1f} µs"
    return f"{us:.2f} µs"


def render_managed_vs_platform(
    os_key: str,
    managed_csv: Path,
    platform_csv: Path,
    out_path: Path,
    native_csv: Optional[Path] = None,
    title_suffix: str = "",
) -> None:
    """Grouped RPS bars for Managed Default, Platform Stack, and an optional peer."""
    import matplotlib

    matplotlib.use("Agg")
    import matplotlib.pyplot as plt
    import numpy as np

    os_title = next((title for key, title, _folders, _spec in OS_SPECS if key == os_key), os_key)
    peer_name = "Native Peer" if os_key == "macos" else "Peer"
    labels = [label for label, _arms in MANAGED_PLATFORM_CLUSTERS]
    managed_points = [_cluster_point(managed_csv, arms) for _label, arms in MANAGED_PLATFORM_CLUSTERS]
    platform_points = [_cluster_point(platform_csv, arms) for _label, arms in MANAGED_PLATFORM_CLUSTERS]
    peer_points = (
        [_cluster_point(native_csv, arms) for _label, arms in MANAGED_PLATFORM_CLUSTERS]
        if native_csv is not None
        else [(None, None)] * len(labels)
    )
    series: List[Tuple[str, List[Tuple[Optional[float], Optional[float]]]]] = [
        ("Managed Default", managed_points),
        ("Platform Stack", platform_points),
    ]
    if any(point[0] is not None and point[0] > 0 for point in peer_points):
        series.append((peer_name, peer_points))

    x = np.arange(len(labels), dtype=float)
    fig, ax = plt.subplots(figsize=(14.5, 5.8), dpi=140)
    bar_width = 0.22 if len(series) >= 3 else 0.28
    bar_tops: List[List[float]] = []
    for _name, points in series:
        bar_tops.append([0.0 if point[0] is None or point[0] <= 0 else float(point[0]) for point in points])
    ymax = 1.0
    for heights in bar_tops:
        if heights:
            ymax = max(ymax, max(heights))
    for series_index, (name, points) in enumerate(series):
        heights = bar_tops[series_index]
        offset = (series_index - (len(series) - 1) / 2.0) * bar_width
        ax.bar(
            x + offset,
            heights,
            bar_width,
            label=name,
            color=MANAGED_PLATFORM_COLORS[name],
            edgecolor="white",
            linewidth=0.4,
            zorder=3,
        )
        for xi, height, point in zip(x + offset, heights, points):
            us_label = _format_us(point[1])
            if height <= 0 or us_label is None:
                continue
            # Vertical labels stay in their own bar column instead of running into the neighbor.
            ax.text(
                xi,
                height + ymax * 0.015,
                us_label,
                rotation=90,
                ha="center",
                va="bottom",
                fontsize=8,
                color="#333333",
                zorder=4,
            )

    for index, (managed, platform) in enumerate(zip(managed_points, platform_points)):
        badge = _format_ratio(managed[0], platform[0])
        if badge is None:
            continue
        top = max(column[index] for column in bar_tops)
        ax.text(
            x[index],
            top + ymax * 0.16,
            badge,
            ha="center",
            va="bottom",
            fontsize=11,
            color="#0B6E4F",
            bbox={
                "boxstyle": "round,pad=0.25",
                "facecolor": "#E7F3EE",
                "edgecolor": "#0B6E4F",
                "linewidth": 0.8,
            },
            zorder=5,
        )

    if os_key == "macos":
        title = f"Managed vs Native Peers — {os_title}"
    else:
        title = f"Managed vs Platform TLS & QUIC — {os_title}"
    if title_suffix:
        title = f"{title} {title_suffix}"
    ax.set_title(title, fontsize=15)
    ax.set_ylabel("Sustain RPS @ concurrency 64", fontsize=13)
    ax.set_xticks(x)
    ax.set_xticklabels(labels, rotation=0, ha="center", fontsize=12)
    ax.tick_params(axis="y", labelsize=12)
    ax.set_ylim(0, ymax * 1.48)
    ax.yaxis.set_major_formatter(plt.FuncFormatter(lambda value, _: f"{int(value):,}"))
    ax.grid(axis="y", linestyle=":", alpha=0.45, zorder=0)
    ax.legend(
        loc="upper right",
        framealpha=0.92,
        ncols=len(series),
        fontsize=13,
        handlelength=1.4,
        handleheight=1.4,
        borderpad=0.45,
        labelspacing=0.45,
        columnspacing=1.0,
        handletextpad=0.5,
        borderaxespad=0.2,
    )
    ax.set_axisbelow(True)
    peer_note = " The third bar is the native peer." if os_key == "macos" and len(series) == 3 else ""
    fig.text(
        0.01,
        0.01,
        "Badges are Managed / Platform. Bar labels are proxy CPU microseconds per request."
        + peer_note
        + f" GitHub Actions {os_runner_spec(os_key)}.",
        fontsize=12,
        color="#444444",
    )
    fig.tight_layout(rect=(0, 0.06, 1, 1))
    out_path.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(out_path, bbox_inches="tight")
    plt.close(fig)
    for index, label in enumerate(labels):
        managed_rps = managed_points[index][0]
        platform_rps = platform_points[index][0]
        badge = _format_ratio(managed_rps, platform_rps) or "n/a"
        managed_us = _format_us(managed_points[index][1]) or "n/a"
        platform_us = _format_us(platform_points[index][1]) or "n/a"
        print(
            f"  {label}: managed={managed_rps or 0:.0f} ({managed_us}) "
            f"platform={platform_rps or 0:.0f} ({platform_us}) ratio={badge}"
        )


def _print_series(labels: Sequence[str], series: Dict[str, List[Optional[float]]]) -> None:
    for i, label in enumerate(labels):
        parts = []
        for product in PRODUCTS:
            v = series[product][i] if i < len(series[product]) else None
            parts.append("n/a" if v is None else f"{v:.0f}")
        print(
            f"  {label}: TWP={parts[0]} YARP={parts[1]} nginx={parts[2]} "
            f"HAProxy={parts[3]} Envoy={parts[4]} Pingora={parts[5]}"
        )


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument(
        "--mode",
        choices=("practical", "managed-vs-platform"),
        default="practical",
        help="practical writes both the benchmark and practical product charts; "
        "managed-vs-platform draws TLS and QUIC stacks",
    )
    ap.add_argument("--managed-csv", type=Path, help="Managed Default probe CSV")
    ap.add_argument("--platform-csv", type=Path, help="Platform Stack probe CSV")
    ap.add_argument("--native-csv", type=Path, help="Optional peer CSV (native peers on macOS)")
    ap.add_argument(
        "--managed-vs-platform-out",
        type=Path,
        help="PNG path for --mode managed-vs-platform (default: <out-dir>/rps-managed-vs-platform-<os>.png)",
    )
    ap.add_argument(
        "--results-root",
        action="append",
        default=[],
        help="gha-dl/<runId> folder(s) for compare-product; comma-separated or repeat flag",
    )
    ap.add_argument(
        "--from-wiki",
        type=Path,
        help="Render from wiki/Performance.md reverse + heavier + gRPC tables (no CSV)",
    )
    ap.add_argument("--csv-linux", type=Path)
    ap.add_argument("--csv-windows", type=Path)
    ap.add_argument("--csv-macos", type=Path)
    ap.add_argument("--out-dir", type=Path, default=Path("wiki/images"))
    ap.add_argument("--title-suffix", default="", help="e.g. '@ af6feb9c'")
    ap.add_argument(
        "--os",
        action="append",
        choices=("linux", "windows", "macos"),
        help="Subset of OS charts (default: all with a CSV)",
    )
    ap.add_argument(
        "--bodies-root",
        action="append",
        default=[],
        help="compare-bodies run root(s) for practical heavier GET clusters",
    )
    ap.add_argument(
        "--post-root",
        action="append",
        default=[],
        help="compare-post run root(s) for practical heavier POST cluster",
    )
    ap.add_argument(
        "--arch-root",
        action="append",
        default=[],
        help="compare-arch run root(s) for WebSocket cluster",
    )
    ap.add_argument(
        "--grpc-root",
        action="append",
        default=[],
        help="compare-grpc run root(s) for gRPC unary cluster",
    )
    args = ap.parse_args()
    if args.mode == "managed-vs-platform":
        if args.managed_csv is None or args.platform_csv is None:
            ap.error("--mode managed-vs-platform requires --managed-csv and --platform-csv")
        os_key = args.os[0] if args.os else "linux"
        out = args.managed_vs_platform_out or (args.out_dir / f"rps-managed-vs-platform-{os_key}.png")
        render_managed_vs_platform(
            os_key,
            args.managed_csv,
            args.platform_csv,
            out,
            native_csv=args.native_csv,
            title_suffix=args.title_suffix.strip(),
        )
        print(f"  wrote {out}")
        return 0

    suffix = args.title_suffix.strip()
    written: List[Path] = []
    benchmark_labels = [a[0] for a in BENCHMARK_ARMS] + [w[0] for w in INDUSTRY_WORKLOADS]
    practical_labels = [a[0] for a in PRACTICAL_ARMS]
    benchmark_title = "Benchmark reverse proxy RPS — {os}"
    practical_title = "Practical reverse proxy RPS — {os}"

    if args.from_wiki:
        md = args.from_wiki.read_text(encoding="utf-8")
        by_os = parse_wiki_benchmark(md)
        by_os_practical = parse_wiki_practical(md)
        wanted = set(args.os) if args.os else {"linux", "windows", "macos"}
        for key, title, _folder_keys, _spec in OS_SPECS:
            if key not in wanted:
                continue
            series = by_os[key]
            out = args.out_dir / f"rps-benchmark-{key}.png"
            render_chart(
                series,
                title,
                out,
                suffix,
                labels=benchmark_labels,
                footer=benchmark_footer(key),
                workload_start=WIRE_COUNT,
                title_template=benchmark_title,
            )
            written.append(out)
            print(f"{title} (benchmark) <- wiki {args.from_wiki}")
            _print_series(benchmark_labels, series)
            print(f"  wrote {out}")

            practical = by_os_practical[key]
            if not series_has_any(practical):
                print(f"{title} (practical) <- wiki: no measured cluster in this table set")
            out_p = args.out_dir / f"rps-practical-{key}.png"
            render_chart(
                practical,
                title,
                out_p,
                suffix,
                labels=practical_labels,
                footer=practical_footer(key),
                title_template=practical_title,
            )
            written.append(out_p)
            print(f"{title} (practical) <- wiki {args.from_wiki}")
            _print_series(practical_labels, practical)
            print(f"  wrote {out_p}")
        if not written:
            print("No charts written.", file=__import__("sys").stderr)
            return 2
        return 0

    results_roots = parse_path_list(args.results_root)
    csv_lists_by_os: Dict[str, List[Path]] = {}
    if args.csv_linux:
        csv_lists_by_os["linux"] = [args.csv_linux]
    if args.csv_windows:
        csv_lists_by_os["windows"] = [args.csv_windows]
    if args.csv_macos:
        csv_lists_by_os["macos"] = [args.csv_macos]
    if results_roots:
        for key, _title, folder_keys, _spec in OS_SPECS:
            if key in csv_lists_by_os:
                continue
            found = find_csvs(results_roots, folder_keys)
            if found:
                csv_lists_by_os[key] = found

    if not csv_lists_by_os:
        ap.error(
            "Provide --from-wiki, --results-root, and/or --csv-linux/--csv-windows/--csv-macos"
        )

    sibling_roots = gha_dl_sibling_roots(results_roots[0]) if results_roots else []
    bodies_roots = parse_path_list(args.bodies_root) or results_roots or sibling_roots
    post_roots = parse_path_list(args.post_root) or results_roots or sibling_roots
    arch_roots = parse_path_list(args.arch_root) or results_roots or sibling_roots
    grpc_roots = parse_path_list(args.grpc_root) or results_roots or sibling_roots

    wanted = set(args.os) if args.os else set(csv_lists_by_os)

    for key, title, folder_keys, _spec in OS_SPECS:
        if key not in wanted or key not in csv_lists_by_os:
            continue
        paths = csv_lists_by_os[key]
        bodies_csvs = find_csvs(bodies_roots, folder_keys)
        post_csvs = find_csvs(post_roots, folder_keys)
        arch_csvs = find_csvs(arch_roots, folder_keys)
        grpc_csvs = find_csvs(grpc_roots, folder_keys)
        wire = collect_benchmark_series(paths)
        workload = collect_workload_series(arch_csvs, grpc_csvs)
        series = merge_series(wire, workload)
        out = args.out_dir / f"rps-benchmark-{key}.png"
        render_chart(
            series,
            title,
            out,
            suffix,
            labels=benchmark_labels,
            footer=benchmark_footer(key),
            workload_start=WIRE_COUNT,
            title_template=benchmark_title,
        )
        written.append(out)
        src = ", ".join(str(p) for p in paths)
        print(f"{title} (benchmark) <- product: {src}")
        print(f"  workloads <- arch={len(arch_csvs)} grpc={len(grpc_csvs)} CSV(s)")
        _print_series(benchmark_labels, series)
        print(f"  wrote {out}")

        practical = collect_practical_series(bodies_csvs, post_csvs)
        if not series_has_any(practical):
            print(f"{title} (practical) <- skip (no bodies/post data)")
            continue
        out_p = args.out_dir / f"rps-practical-{key}.png"
        render_chart(
            practical,
            title,
            out_p,
            suffix,
            labels=practical_labels,
            footer=practical_footer(key),
            title_template=practical_title,
        )
        written.append(out_p)
        print(
            f"{title} (practical) <- bodies={len(bodies_csvs)} post={len(post_csvs)} CSV(s)"
        )
        _print_series(practical_labels, practical)
        print(f"  wrote {out_p}")

    if not written:
        print("No charts written (no matching CSVs).", file=__import__("sys").stderr)
        return 2
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
