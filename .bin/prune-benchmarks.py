#!/usr/bin/env python3
"""Preview or remove old samples and logs from successful local benchmarks."""

import argparse
import csv
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import time

ROOT = Path(__file__).resolve().parents[1]
FAMILIES = {
    "slimfaas-local-benchmark": r"quick|standard|async-queue",
    "slimdata-benchmark": r"ab|batch-modes",
    "memory-lab": r"(?:trimmed|aot)-[a-z-]+-c[0-9]+",
}
HTTP_FILES = {"latency-samples.csv", "latency-samples.csv.gz", "slimfaas-local.log"}
LAB_FILES = {"operations.csv", "data-stream.sse", "function.log", "warmup.log", "load.log",
             "data-stream.log", "slimfaas-0.log", "slimfaas-1.log", "slimfaas-2.log"}
HOLD_FILES = {".keep", ".git", ".running", "campaign-identity.json", "publication.json", "comparison.json"}


def http_succeeded(run):
    # BenchmarkRunner writes the summary even on failure. Check all three groups of errors.
    report = json.loads((run / "results.json").read_text(encoding="utf-8"))
    latency = report["LatencyRuns"]
    workloads = report["AsyncWorkloads"]
    scaling = report["Scaling"]
    if not report["FinishedAtUtc"] or not isinstance(latency, list) or not latency or not isinstance(workloads, list):
        return False
    if not (run / "benchmark-manifest.txt").stat().st_size or not (run / "summary.md").stat().st_size:
        return False
    return (scaling["TimedOut"] is False and scaling["Failed"] == 0
            and all(row["Failed"] == row["AsyncMissing"] == row["AsyncDuplicates"] == 0
                    for row in latency)
            and all(row["Failed"] == row["Missing"] == row["Duplicates"] == 0 for row in workloads))


def slimdata_succeeded(run):
    with (run / "run-status.csv").open(encoding="utf-8", newline="") as stream:
        rows = list(csv.DictReader(stream))
    if not rows or any(row["status"] != "0" for row in rows):
        return False
    phase = run / "official" if run.name.startswith("batch-modes-") else run
    comparison = (phase / "comparison.md").read_text(encoding="utf-8")
    return "Overall adoption result: **PASS**." in comparison and "FAIL" not in comparison


def lab_complete(directory):
    return (directory / "report.csv").stat().st_size > 0 and (directory / "operations.json").stat().st_size > 0


def disposable(run, files):
    if run.parent.name == "slimfaas-local-benchmark":
        return [p for p in files if p.parent == run and p.name in HTTP_FILES] if http_succeeded(run) else []
    if run.parent.name == "memory-lab":
        # The operations JSON can be gigabytes. Read the exit status recorded after validation instead.
        manifest = (run / "manifest.txt").read_text(encoding="utf-8").splitlines()
        if [line for line in manifest if line.startswith("load_exit_code=")] == ["load_exit_code=0"] and lab_complete(run):
            return [p for p in files if p.parent == run and p.name in LAB_FILES]
        return []
    if not slimdata_succeeded(run):
        return []
    # Screening has its own verdict and can fail even when the official matrix passes.
    cases = run / "official/runs" if run.name.startswith("batch-modes-") else run / "runs"
    samples = [p for p in files if p.parent.parent == cases and p.name in LAB_FILES]
    return samples if all(lab_complete(case) for case in {p.parent for p in samples}) else []


def linked(info):
    return (stat.S_ISLNK(info.st_mode)
            or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def inspect_run(run, cutoff):
    """Fail closed on recent activity, incomplete results, pins and unexpected filesystem entries."""
    pending = [run]
    files = {}
    while pending:
        path = pending.pop()
        info = path.lstat()
        if (linked(info) or info.st_mtime >= cutoff or path.name in HOLD_FILES
                or path.name.endswith((".lock", ".pid"))):
            return {}
        if stat.S_ISDIR(info.st_mode):
            pending.extend(path.iterdir())
        elif stat.S_ISREG(info.st_mode):
            if path.name in HTTP_FILES or path.name in LAB_FILES:
                files[path] = info
        else:
            return {}
    try:
        return {p: files[p] for p in disposable(run, files)}
    except (FileNotFoundError, ValueError, TypeError, KeyError, csv.Error):
        return {}


def prune(root, days, apply):
    artifacts = root / "artifacts"
    cutoff = time.time() - days * 86400
    total = count = 0
    if os.path.lexists(artifacts) and linked(artifacts.lstat()):
        raise ValueError("Refusing a linked artifacts directory")
    if os.path.lexists(artifacts / "platform-measurement.json"):
        raise ValueError("A platform measurement is marked active")
    tracked = subprocess.check_output(["git", "ls-files", "-z", "--", "artifacts"], cwd=root)
    protected = {Path(os.fsdecode(path)).parts[:3] for path in tracked.split(b"\0") if path}
    for family, pattern in FAMILIES.items():
        parent = artifacts / family
        if not parent.is_dir() or linked(parent.lstat()):
            continue
        for run in sorted(parent.iterdir()):
            if not re.fullmatch(rf"({pattern})-[0-9]{{8}}T[0-9]{{6}}Z", run.name) or not run.is_dir():
                continue
            if run.relative_to(root).parts in protected:
                continue
            files = inspect_run(run, cutoff)
            if not files:
                print(f"Keep {run.relative_to(root)}")
                continue
            for path, info in sorted(files.items()):
                size = info.st_size
                if apply:
                    if (path.resolve(strict=True) != path or path.lstat() != info
                            or os.path.lexists(run / ".keep") or os.path.lexists(artifacts / "platform-measurement.json")):
                        raise ValueError(f"Run changed during cleanup: {run}")
                    path.unlink()
                count += 1
                total += size
                print(f"{'Removed' if apply else 'Would remove'} {path.relative_to(root)} ({size:,} bytes)")
    print(f"{'Applied' if apply else 'Dry run'}: {count} file{'s' if count != 1 else ''}, {total:,} bytes ({total / 1024**2:.2f} MiB)")
    return count, total


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--days", type=int, default=30, help="Minimum age in days (default: 30)")
    parser.add_argument("--apply", action="store_true", help="Delete the listed files. The default is a dry run.")
    args = parser.parse_args()
    if args.days < 1:
        parser.error("--days must be at least 1")
    try:
        prune(ROOT, args.days, args.apply)
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        parser.error(str(error))


if __name__ == "__main__":
    main()
