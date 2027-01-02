#!/usr/bin/env python3
"""Fill the Editions table from one compare-editions run.

Editions are Linux-only. The table is Arm, Linux, Lin÷, Gate, Pingora. A partial paste
keeps Linux cells already on the page for rows this run does not re-measure.
"""
from __future__ import annotations

import argparse
import csv
import importlib.util
import re
from pathlib import Path

ROOT = Path("tools/RpsLoadProbe")
WIKI = Path("wiki/Performance.md")

# Display floor matches validate-edition-gates.ps1 (all edition ratios >= 0.50).
ROWS = [
    ("`twp-cli-reverse-http1` vs library", "twp-cli-reverse-http1", "twp-reverse-http1"),
    ("`twp-cli-reverse-http1-tls` vs library TLS", "twp-cli-reverse-http1-tls", "twp-reverse-http1-tls"),
    ("`twp-cli-reverse-http1-route` vs CLI", "twp-cli-reverse-http1-route", "twp-cli-reverse-http1"),
    ("`twp-cli-plus-base-http1` vs CLI", "twp-cli-plus-base-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-plus-cache-http1` (cold) vs CLI", "twp-cli-plus-cache-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-intercept-http1` vs CLI", "twp-cli-intercept-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-plus-waf-http1` vs CLI", "twp-cli-plus-waf-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-plus-waf-screen-http1` vs CLI", "twp-cli-plus-waf-screen-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-plus-cidr-http1` vs CLI", "twp-cli-plus-cidr-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-plus-jwt-http1` vs CLI", "twp-cli-plus-jwt-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-plus-ratelimit-http1` vs CLI", "twp-cli-plus-ratelimit-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-plus-fleet-ratelimit-http1` vs CLI", "twp-cli-plus-fleet-ratelimit-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-plus-manager-agent-http1` vs CLI", "twp-cli-plus-manager-agent-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-plus-resilience-http1` vs CLI", "twp-cli-plus-resilience-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-plus-discovery-file-http1` vs CLI", "twp-cli-plus-discovery-file-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-plus-metrics-scrape-http1` vs CLI", "twp-cli-plus-metrics-scrape-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-plus-cache-hit-http1` vs cache cold", "twp-cli-plus-cache-hit-http1", "twp-cli-plus-cache-http1"),
    ("`twp-cli-plus-cors-http1` vs CLI", "twp-cli-plus-cors-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-plus-circuit-http1` vs CLI", "twp-cli-plus-circuit-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-plus-retry-http1` vs CLI", "twp-cli-plus-retry-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-extauth-http1` vs CLI", "twp-cli-extauth-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-static-http1` vs CLI", "twp-cli-static-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-logging-http1` vs CLI", "twp-cli-logging-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-lb-leasttime-http1` vs route", "twp-cli-lb-leasttime-http1", "twp-cli-reverse-http1-route"),
    ("`twp-cli-dialect-twp-http1` vs CLI", "twp-cli-dialect-twp-http1", "twp-cli-reverse-http1"),
    ("`twp-cli-script-lua-noop-http1` vs route", "twp-cli-script-lua-noop-http1", "twp-cli-reverse-http1-route"),
    ("`twp-cli-script-lua-header-http1` vs route", "twp-cli-script-lua-header-http1", "twp-cli-reverse-http1-route"),
    ("`twp-cli-script-wasm-noop-http1` vs route", "twp-cli-script-wasm-noop-http1", "twp-cli-reverse-http1-route"),
    ("`twp-cli-script-lua-slow-upstream-http1` vs slow upstream", "twp-cli-script-lua-slow-upstream-http1", "twp-cli-slow-upstream-http1"),
    ("`twp-cli-script-1in50-http1` vs route", "twp-cli-script-1in50-http1", "twp-cli-reverse-http1-route"),
    ("`twp-cli-plugin-dotnet-noop-http1` vs route", "twp-cli-plugin-dotnet-noop-http1", "twp-cli-reverse-http1-route"),
    ("`twp-cli-geo-http1` vs route", "twp-cli-geo-http1", "twp-cli-reverse-http1-route"),
    ("`twp-cli-compress-h2-h2` vs route", "twp-cli-compress-h2-h2", "twp-cli-reverse-http1-route"),
    ("`twp-cli-compress-h3` vs route", "twp-cli-compress-h3", "twp-cli-reverse-http1-route"),
    ("`twp-cli-health-grpc-http1` vs route", "twp-cli-health-grpc-http1", "twp-cli-reverse-http1-route"),
    ("`twp-cli-zoneaware-http1` vs route", "twp-cli-zoneaware-http1", "twp-cli-reverse-http1-route"),
    ("`twp-cli-tcp-tlsterm` vs route", "twp-cli-tcp-tlsterm", "twp-cli-reverse-http1-route"),
    ("`twp-ws-h3` vs route", "twp-ws-h3", "twp-cli-reverse-http1-route"),
    ("`twp-cli-compress-zstd-http1` vs route", "twp-cli-compress-zstd-http1", "twp-cli-reverse-http1-route"),
    ("`twp-cli-overload-http1` vs route", "twp-cli-overload-http1", "twp-cli-reverse-http1-route"),
    ("`twp-cli-hotrestart-http1` vs route", "twp-cli-hotrestart-http1", "twp-cli-reverse-http1-route"),
]


PINGORA_HTTP1 = "pingora-reverse-http1"
PINGORA_HTTP1_TLS = "pingora-reverse-http1-tls"
PINGORA_HTTP2_TLS = "pingora-reverse-http2-to-https"


def native_arm(num_arm: str) -> str | None:
    """Native reverse peer arm for an edition row, or None when the peer cannot carry it."""
    if "-h3" in num_arm or "ws-h3" in num_arm:
        return None
    if num_arm == "twp-cli-tcp-tlsterm":
        return None
    if "-http1-tls" in num_arm:
        return PINGORA_HTTP1_TLS
    if num_arm == "twp-cli-compress-h2-h2":
        return PINGORA_HTTP2_TLS
    return PINGORA_HTTP1


def load_native_metrics(ph, run: int, exotic_run: int, os_folder: str) -> dict:
    """Native reverse peer metrics from the run CSVs, keyed by arm."""
    out: dict = {}
    for rid in (run, exotic_run):
        if not rid:
            continue
        for path in ph._csv_files_for_os(ph.ROOT / str(rid), os_folder):
            arms = {r["arm"] for r in csv.DictReader(path.open(newline=""))}
            for arm in arms:
                if arm.startswith("pingora-") and arm not in out:
                    metrics = ph.arm_metrics(path, arm)
                    if metrics is not None:
                        out[arm] = metrics
    return out


def load_paste():
    path = ROOT / "paste-heavier-wiki.py"
    spec = importlib.util.spec_from_file_location("paste_heavier_wiki", path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def ratio(num, den) -> str:
    if not num or not den or not den.get("Sustain"):
        return "—"
    return f"**{num['Sustain'] / den['Sustain']:.2f}×**"


def linux_cells(existing: str | None) -> tuple[str, str]:
    """Linux sustain and Lin÷ from a current or older Win/Linux editions row."""
    if not existing:
        return "*Not measured*", "—"
    old = [p.strip() for p in existing.strip().strip("|").split("|")]
    # Older pages: label, Win, Linux, Win÷, Lin÷, Gate.
    if len(old) >= 6:
        return old[2], old[4]
    if len(old) >= 3:
        return old[1], old[2]
    return "*Not measured*", "—"


def pair_from_csv(ph, run: int, os_folder: str, numerator: str, denominator: str):
    """Metrics for both arms from one CSV. Mixing shard files would divide across VMs."""
    run_dir = ph.ROOT / str(run)
    for path in ph._csv_files_for_os(run_dir, os_folder):
        arms = {r["arm"] for r in csv.DictReader(path.open(newline=""))}
        if numerator in arms and denominator in arms:
            return ph.arm_metrics(path, numerator), ph.arm_metrics(path, denominator)
    return None, None


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--run", required=True, type=int)
    parser.add_argument("--head-sha", required=True)
    parser.add_argument("--prior-sha", default="", help="SHA of rows this run does not re-measure")
    parser.add_argument(
        "--exotic-run",
        type=int,
        default=0,
        help="Exotic-tier compare-editions run id. Its rows are one repeat at c=64 and are marked \u25c7.",
    )
    parser.add_argument(
        "--platform-spotcheck",
        default="",
        help="JSON of Platform/Managed ratios. Omit to leave the table unchanged.",
    )
    args = parser.parse_args()
    ph = load_paste()
    if args.platform_spotcheck:
        ph.PLATFORM_RATIOS = ph.load_platform_ratios(args.platform_spotcheck)

    text = WIKI.read_text(encoding="utf-8")
    start = text.find("## Editions (CLI / Plus / Intercept)")
    end = text.find("\n## Heavier reverse workloads", start)
    if start < 0 or end < 0:
        raise SystemExit("editions section not found")
    block = text[start:end]
    table_at = block.find("| Arm |")
    if table_at < 0:
        raise SystemExit("editions table not found")
    existing_rows = {}
    for line in block[table_at:].splitlines():
        if line.startswith("| `"):
            arm = line.split("|")[1]
            for mark in ("\u25c7", "\u00b0", "\u2020", "\u2021"):
                arm = arm.replace(mark, "")
            existing_rows[arm.strip()] = line

    platform = ph.PLATFORM_RATIOS is not None
    native = load_native_metrics(ph, args.run, args.exotic_run, "ubuntu-26.04")
    lines = [
        "| Arm | Linux | Lin÷ | Gate | Pingora |" + (" Platform/Managed |" if platform else ""),
        "|---|---:|---:|---|" + "---:|" + ("---:|" if platform else ""),
    ]
    updated = 0
    exotic_rows = 0
    for label, num, den in ROWS:
        lin_num, lin_den = pair_from_csv(ph, args.run, "ubuntu-26.04", num, den)
        have_lin = bool(lin_num and lin_den)
        exotic = False
        if not have_lin and args.exotic_run:
            # Long-tail rows live in the exotic tier: one repeat at c=64 only.
            lin_num, lin_den = pair_from_csv(ph, args.exotic_run, "ubuntu-26.04", num, den)
            have_lin = bool(lin_num and lin_den)
            exotic = have_lin
        existing = existing_rows.get(label)
        if have_lin:
            lin_cell, lin_ratio = ph.fmt_cell(lin_num), ratio(lin_num, lin_den)
            updated += 1
            if exotic:
                exotic_rows += 1
                label = f"{label} \u25c7"
        else:
            lin_cell, lin_ratio = linux_cells(existing)
        native_arm_name = native_arm(num)
        if native_arm_name is None:
            native_cell = "n/a"
        else:
            native_cell = ph.fmt_cell(native.get(native_arm_name))
        extra = ""
        if platform:
            extra = " " + ph.format_platform_ratio("ubuntu-26.04", num) + " |"
        lines.append(
            f"| {label} | {lin_cell} | {lin_ratio} | ≥ **0.50×** | {native_cell} |{extra}"
        )
    if updated == 0:
        raise SystemExit("no edition pair found in a single CSV")
    table = "\n".join(lines)

    prior_sha = args.prior_sha
    if updated == len(ROWS) and exotic_rows:
        coverage = (
            f"{len(ROWS) - exotic_rows} rows are tier `core` (median of 3); "
            f"{exotic_rows} rows marked \u25c7 are tier `exotic` (one repeat at c=64)."
        )
    elif updated == len(ROWS):
        coverage = "Every edition row in the table was re-measured in that run."
    elif prior_sha:
        coverage = f"Other edition rows stay @ `{prior_sha}`."
    else:
        coverage = "Rows this run does not cover keep their prior Linux cells."
    header = (
        f"Median of **3** repeats on `ubuntu-26.04`. Linux rows in this paste were re-measured @ `{args.head_sha}` "
        f"(Actions [{args.run}](https://github.com/justcoding121/titanium-web-proxy/actions/runs/{args.run})"
        + (
            f" and [{args.exotic_run}](https://github.com/justcoding121/titanium-web-proxy/actions/runs/{args.exotic_run})"
            if exotic_rows and args.exotic_run
            else ""
        )
        + "). "
        f"{coverage} "
        f"Warmup 2s / measure 8s; sustain = median peak RPS among SLO-pass steps @ **c=64**. "
        f"**RPS cells** show sustain; `<sub>` holds peak (when higher) plus `(MiB / CPU%)`. "
        f"The Gate column is that script's floor."
    )

    block2, n = re.subn(
        r"Median of \*\*3\*\* repeats[^\n]*",
        header,
        block,
        count=1,
    )
    if n != 1:
        raise SystemExit("editions header not replaced")
    block2 = ph.replace_table_at(block2, block2.find("| Arm |"), table)
    footer = (
        "`validate-edition-gates.ps1` floors are **0.50×**. "
        "Each ÷ column uses the two arms from the same job. "
        "Circuit breaker and idempotent retry stay on the session path, so a ratio near intercept is expected. "
        "Local smoke ratios are pre-CI validation only and are not published."
    )
    block2, n = re.subn(
        r"`validate-edition-gates\.ps1`[^\n]*",
        footer,
        block2,
        count=1,
    )
    if n != 1:
        raise SystemExit("editions footer not replaced")
    WIKI.write_text(text[:start] + block2 + text[end:], encoding="utf-8")
    print(f"editions pasted from {args.run}")


if __name__ == "__main__":
    main()
