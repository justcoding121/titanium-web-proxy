#!/usr/bin/env python3
"""Classify GitHub Actions job failures as infra-only and optionally rerun them.

stdlib only. Live mode uses the Actions REST API via urllib + GH_TOKEN.
Fixture mode (--jobs-json / --annotations-json) and --self-test need no network.
"""
from __future__ import annotations

import argparse
import json
import os
import sys
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

# Skipped when deciding whether a run is infra-only. They fail because some
# other job failed. Reusable workflows report "<caller> / <job>" (nested calls
# add segments); is_aggregator also matches the segment after the last " / ".
# managed-stack-gate and publish-gate only check `needs` results, so a
# capacity cancel of a leg shows up as a failure of the gate after it ran.
AGGREGATORS = {
    "merge-gate",
    "release-dry-run",
    "release-gate",
    "test-gate",
    "call",
    "managed-stack-gate",
    "publish-gate",
}

# Annotation substrings that always mark infra (except "The operation was canceled").
INFRA_ANNOTATION_NEEDLES = (
    "not acquired by Runner",
    "runner has received a shutdown signal",
    "lost communication with the server",
    "hosted runner encountered an error",
    "No space left on device",
)
CANCELED_ANNOTATION = "The operation was canceled"

API_VERSION = "2022-11-28"


def write_summary(text: str) -> None:
    path = os.environ.get("GITHUB_STEP_SUMMARY")
    if path:
        with open(path, "a", encoding="utf-8") as handle:
            handle.write(text if text.endswith("\n") else text + "\n")
    print(text)


def api_get(url: str, token: str) -> Any:
    req = urllib.request.Request(
        url,
        headers={
            "Authorization": f"Bearer {token}",
            "Accept": "application/vnd.github+json",
            "X-GitHub-Api-Version": API_VERSION,
            "User-Agent": "classify-infra-failures",
        },
    )
    with urllib.request.urlopen(req) as resp:
        return json.load(resp)


def api_post(url: str, token: str) -> int:
    req = urllib.request.Request(
        url,
        data=b"",
        method="POST",
        headers={
            "Authorization": f"Bearer {token}",
            "Accept": "application/vnd.github+json",
            "X-GitHub-Api-Version": API_VERSION,
            "User-Agent": "classify-infra-failures",
        },
    )
    try:
        with urllib.request.urlopen(req) as resp:
            return resp.status
    except urllib.error.HTTPError as exc:
        body = exc.read().decode("utf-8", errors="replace")
        write_summary(f"rerun POST failed: {exc.code} {body}")
        return exc.code


def completed_step_count(job: dict[str, Any]) -> int:
    """Steps that ran: conclusion is neither null nor skipped."""
    completed = 0
    for step in job.get("steps") or []:
        if step is None:
            continue
        conclusion = step.get("conclusion")
        if conclusion is None or conclusion == "skipped":
            continue
        completed += 1
    return completed


def annotation_texts(annotations: list[dict[str, Any]]) -> list[str]:
    texts: list[str] = []
    for item in annotations:
        for key in ("message", "title", "raw_details"):
            value = item.get(key)
            if value:
                texts.append(str(value))
    return texts


def is_aggregator(name: str) -> bool:
    """True when `name` is an aggregator, including reusable "<caller> / <job>" names."""
    if name in AGGREGATORS:
        return True
    return name.rsplit(" / ", 1)[-1] in AGGREGATORS


def is_infra_job(job: dict[str, Any], annotations: list[dict[str, Any]]) -> bool:
    conclusion = job.get("conclusion")
    completed = completed_step_count(job)
    texts = annotation_texts(annotations)
    joined = "\n".join(texts)

    if conclusion == "cancelled" and completed == 0:
        return True

    for needle in INFRA_ANNOTATION_NEEDLES:
        if needle in joined:
            return True

    if CANCELED_ANNOTATION in joined and completed == 0:
        return True

    return False


def classify(
    jobs: list[dict[str, Any]],
    annotations_by_job: dict[str, list[dict[str, Any]]],
    run_conclusion: str | None = None,
) -> dict[str, Any]:
    if run_conclusion == "cancelled":
        return {
            "rerun": False,
            "reason": "workflow run conclusion is cancelled; never auto-rerun user/concurrency cancels",
            "failed": [],
            "infra": [],
            "real": [],
        }

    failed: list[dict[str, Any]] = []
    for job in jobs:
        name = job.get("name") or ""
        if is_aggregator(name):
            continue
        if job.get("conclusion") in ("failure", "cancelled"):
            failed.append(job)

    infra: list[str] = []
    real: list[str] = []
    for job in failed:
        job_id = str(job.get("id") or job.get("name"))
        anns = annotations_by_job.get(job_id, [])
        label = job.get("name") or job_id
        if is_infra_job(job, anns):
            infra.append(label)
        else:
            real.append(label)

    if not failed:
        return {
            "rerun": False,
            "reason": "no non-aggregator failed jobs",
            "failed": [],
            "infra": [],
            "real": [],
        }
    if real:
        return {
            "rerun": False,
            "reason": "real failures present: " + ", ".join(real),
            "failed": [j.get("name") for j in failed],
            "infra": infra,
            "real": real,
        }
    return {
        "rerun": True,
        "reason": "infra-only failures: " + ", ".join(infra),
        "failed": [j.get("name") for j in failed],
        "infra": infra,
        "real": [],
    }


def load_json(path: Path) -> Any:
    return json.loads(path.read_text(encoding="utf-8"))


def normalize_jobs(payload: Any) -> list[dict[str, Any]]:
    if isinstance(payload, list):
        return payload
    if isinstance(payload, dict):
        if "jobs" in payload:
            return list(payload.get("jobs") or [])
        raise SystemExit("jobs JSON must be a list or an object with a 'jobs' key")
    raise SystemExit("jobs JSON must be a list or object")


def normalize_annotations(payload: Any) -> dict[str, list[dict[str, Any]]]:
    if payload is None:
        return {}
    if not isinstance(payload, dict):
        raise SystemExit("annotations JSON must be an object keyed by job id")
    # Combined fixture may nest under "annotations"
    if "annotations" in payload and all(
        not str(k).isdigit() for k in payload.keys() if k != "annotations"
    ):
        payload = payload.get("annotations") or {}
    out: dict[str, list[dict[str, Any]]] = {}
    for key, val in payload.items():
        if isinstance(val, list):
            out[str(key)] = val
        elif isinstance(val, dict) and "annotations" in val:
            out[str(key)] = list(val.get("annotations") or [])
        else:
            raise SystemExit(
                f"annotations entry for {key!r} must be a list or "
                "{{'annotations': [...]}}"
            )
    return out


def decision_summary(decision: dict[str, Any]) -> str:
    return (
        "### ci-infra-retry\n"
        f"- rerun: `{decision['rerun']}`\n"
        f"- reason: {decision['reason']}\n"
        f"- infra: {', '.join(decision['infra']) or '(none)'}\n"
        f"- real: {', '.join(decision['real']) or '(none)'}\n"
    )


def self_test(fixtures_dir: Path) -> None:
    # bool: expected rerun. dict: rerun plus names that must (or must not) appear.
    cases: dict[str, bool | dict[str, Any]] = {
        "infra-only.json": True,
        "mixed.json": False,
        "real-failure.json": False,
        "user-cancelled.json": False,
        # (a) a real macOS suite failure stays real even when the gate also fails.
        "macos-suite-real-failure.json": {
            "rerun": False,
            "real_contains": ["managed-stack / suites (macos-15)"],
            "real_excludes": ["managed-stack / managed-stack-gate"],
        },
        # (b) capacity cancel alone, no product failure, is infra-only.
        "capacity-cancel-infra-only.json": {
            "rerun": True,
            "infra_contains": ["ui-portable (macos-latest)"],
            "real_excludes": ["merge-gate"],
        },
        # (c) develop run 48611078089: capacity cancels plus the reusable gate cascade.
        "aggregator-cascade-managed-stack-gate.json": {
            "rerun": True,
            "infra_contains": [
                "ui-portable (macos-latest)",
                "managed-stack / suites (macos-15)",
            ],
            "real_excludes": [
                "managed-stack / managed-stack-gate",
                "merge-gate",
            ],
            "failed_excludes": ["managed-stack / managed-stack-gate"],
        },
        # (d) a genuine product failure blocks the rerun even beside an infra cascade.
        "genuine-product-failure-blocks-rerun.json": {
            "rerun": False,
            "real_contains": ["unit (ubuntu-latest)"],
            "real_excludes": ["managed-stack / managed-stack-gate"],
        },
    }
    for name, expect in cases.items():
        if isinstance(expect, bool):
            expect_rerun = expect
            checks: dict[str, Any] = {}
        else:
            expect_rerun = bool(expect["rerun"])
            checks = expect
        data = load_json(fixtures_dir / name)
        result = classify(
            normalize_jobs(data),
            normalize_annotations(data.get("annotations", {})),
            data.get("run_conclusion") or data.get("conclusion"),
        )
        if result["rerun"] != expect_rerun:
            raise SystemExit(
                f"{name}: expected rerun={expect_rerun} got {result['rerun']} "
                f"({result['reason']})"
            )
        for label in checks.get("real_contains") or []:
            if label not in result["real"]:
                raise SystemExit(f"{name}: expected real to contain {label!r}: {result}")
        for label in checks.get("real_excludes") or []:
            if label in result["real"]:
                raise SystemExit(f"{name}: expected real to omit {label!r}: {result}")
        for label in checks.get("infra_contains") or []:
            if label not in result["infra"]:
                raise SystemExit(f"{name}: expected infra to contain {label!r}: {result}")
        for label in checks.get("failed_excludes") or []:
            if label in result["failed"]:
                raise SystemExit(f"{name}: expected failed to omit {label!r}: {result}")
        print(f"ok {name}: {result['reason']}")

    for name, expected in (
        ("merge-gate", True),
        ("managed-stack-gate", True),
        ("managed-stack / managed-stack-gate", True),
        ("call / release-gate", True),
        ("call / publish-gate", True),
        ("test / test-gate", True),
        ("call / test / test-gate", True),
        ("managed-stack / suites (macos-15)", False),
        ("unit (ubuntu-latest)", False),
        ("ui-portable (macos-latest)", False),
    ):
        if is_aggregator(name) != expected:
            raise SystemExit(
                f"is_aggregator({name!r}): expected {expected} got {is_aggregator(name)}"
            )
        print(f"ok is_aggregator {name}: {expected}")

    # Also exercise --jobs-json / --annotations-json shape via directory fixtures
    # when present (jobs.json + annotations.json + meta.json).
    for name, expect_rerun in (
        ("infra-only", True),
        ("mixed", False),
        ("real-failure", False),
        ("user-cancelled", False),
    ):
        case_dir = fixtures_dir / name
        jobs_path = case_dir / "jobs.json"
        if not jobs_path.is_file():
            continue
        meta = load_json(case_dir / "meta.json")
        result = classify(
            normalize_jobs(load_json(jobs_path)),
            normalize_annotations(load_json(case_dir / "annotations.json")),
            meta.get("conclusion") or meta.get("run_conclusion"),
        )
        if result["rerun"] != expect_rerun:
            raise SystemExit(
                f"{name}/: expected rerun={expect_rerun} got {result['rerun']} "
                f"({result['reason']})"
            )
        print(f"ok {name}/: {result['reason']}")

    print("classify-infra-failures self-test ok")


def run_fixture(
    jobs_path: Path,
    annotations_path: Path | None,
    conclusion: str | None,
    do_rerun: bool,
) -> int:
    jobs = normalize_jobs(load_json(jobs_path))
    ann_map: dict[str, list[dict[str, Any]]] = {}
    if annotations_path is not None:
        ann_map = normalize_annotations(load_json(annotations_path))
    decision = classify(jobs, ann_map, conclusion)
    write_summary(decision_summary(decision))
    if decision["rerun"] and do_rerun:
        print("fixture mode: would POST rerun-failed-jobs (skipped)")
    return 0


def live(repo: str, run_id: str, do_rerun: bool) -> int:
    token = os.environ.get("GH_TOKEN") or os.environ.get("GITHUB_TOKEN")
    if not token:
        raise SystemExit("GH_TOKEN or GITHUB_TOKEN required")

    run = api_get(f"https://api.github.com/repos/{repo}/actions/runs/{run_id}", token)
    if run.get("conclusion") == "cancelled":
        decision = classify([], {}, "cancelled")
        write_summary(decision_summary(decision))
        return 0

    jobs_payload = api_get(
        f"https://api.github.com/repos/{repo}/actions/runs/{run_id}/jobs"
        f"?filter=latest&per_page=100",
        token,
    )
    jobs = jobs_payload.get("jobs") or []
    annotations_by_job: dict[str, list[dict[str, Any]]] = {}
    for job in jobs:
        name = job.get("name") or ""
        if is_aggregator(name):
            continue
        if job.get("conclusion") not in ("failure", "cancelled"):
            continue
        job_id = job.get("id")
        if not job_id:
            continue
        try:
            anns = api_get(
                f"https://api.github.com/repos/{repo}/check-runs/{job_id}/annotations",
                token,
            )
            if isinstance(anns, list):
                annotations_by_job[str(job_id)] = anns
        except urllib.error.HTTPError:
            annotations_by_job[str(job_id)] = []

    decision = classify(jobs, annotations_by_job, run.get("conclusion"))
    write_summary(decision_summary(decision))
    if decision["rerun"] and do_rerun:
        status = api_post(
            f"https://api.github.com/repos/{repo}/actions/runs/{run_id}/rerun-failed-jobs",
            token,
        )
        write_summary(f"- rerun-failed-jobs HTTP {status}")
        return 0 if status in (201, 204) else 1
    return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Classify infra failures and optionally rerun failed jobs."
    )
    parser.add_argument("--repo", help="owner/name")
    parser.add_argument("--run", help="workflow run id")
    parser.add_argument(
        "--rerun",
        action="store_true",
        help="POST rerun-failed-jobs when every non-aggregator failure is infra",
    )
    parser.add_argument(
        "--self-test",
        action="store_true",
        help="Replay fixtures under tools/ci/testdata/infra-failures/",
    )
    parser.add_argument(
        "--fixtures-dir",
        default=str(Path(__file__).resolve().parent / "testdata" / "infra-failures"),
        help="Directory of fixture JSON files for --self-test",
    )
    parser.add_argument(
        "--jobs-json",
        type=Path,
        help="Fixture: path to jobs list or {jobs:[...]} payload",
    )
    parser.add_argument(
        "--annotations-json",
        type=Path,
        help="Fixture: path to {job_id: [annotations...]} map",
    )
    parser.add_argument(
        "--conclusion",
        default=None,
        help="Fixture: workflow_run conclusion (default: failure)",
    )
    args = parser.parse_args(argv)

    if args.self_test:
        self_test(Path(args.fixtures_dir))
        return 0

    if args.jobs_json is not None:
        conclusion = args.conclusion if args.conclusion is not None else "failure"
        return run_fixture(
            args.jobs_json,
            args.annotations_json,
            conclusion,
            args.rerun,
        )

    if not args.repo or not args.run:
        parser.error(
            "--repo and --run are required unless --self-test or --jobs-json is set"
        )
    return live(args.repo, str(args.run), args.rerun)


if __name__ == "__main__":
    raise SystemExit(main())
