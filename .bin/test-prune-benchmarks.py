#!/usr/bin/env python3
"""Exercise the local retention policy only inside throwaway repositories."""

from contextlib import redirect_stdout
import importlib.util
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from unittest.mock import patch

SPEC = importlib.util.spec_from_file_location("retention", Path(__file__).with_name("prune-benchmarks.py"))
retention = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(retention)


class RetentionTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name).resolve()
        subprocess.run(["git", "init", "-q"], cwd=self.root, check=True)
        self.cli = self.root / ".bin/prune-benchmarks.py"
        self.cli.parent.mkdir()
        shutil.copyfile(retention.__file__, self.cli)
        self.artifacts = self.root / "artifacts"
        self.run_dir = self.artifacts / "slimfaas-local-benchmark/quick-20260101T000000Z"
        self.run_dir.mkdir(parents=True)
        self.sample = self.run_dir / "latency-samples.csv"
        self.sample.write_bytes(b"samples")
        self.report = {
            "FinishedAtUtc": "2026-01-01T01:00:00Z",
            "LatencyRuns": [{"Failed": 0, "AsyncMissing": 0, "AsyncDuplicates": 0}],
            "Scaling": {"Failed": 0, "TimedOut": False}, "AsyncWorkloads": [],
        }
        (self.run_dir / "results.json").write_text(json.dumps(self.report))
        (self.run_dir / "benchmark-manifest.txt").write_text("profile=quick")
        (self.run_dir / "summary.md").write_text("summary")
        self.age()

    def age(self):
        old = time.time() - 31 * 86400
        for path in self.artifacts.rglob("*"):
            if not path.is_symlink():
                os.utime(path, (old, old))

    def prune(self, apply=True, days=30):
        with redirect_stdout(io.StringIO()):
            return retention.prune(self.root, days, apply)

    def test_preview_apply_and_repeat_preserve_reports_and_unrelated_data(self):
        (self.run_dir / "slimfaas-local.log").write_bytes(b"logs")
        (self.run_dir / "notes.log").write_bytes(b"mine")
        self.age()
        self.assertEqual((0, 0), self.prune(days=60))
        self.assertEqual((2, 11), self.prune(apply=False))
        self.assertTrue(self.sample.exists())
        self.assertEqual((2, 11), self.prune())
        self.assertEqual((0, 0), self.prune())
        self.assertEqual({"results.json", "summary.md", "benchmark-manifest.txt", "notes.log"},
                         {p.name for p in self.run_dir.iterdir()})

    def test_pins_activity_and_tracked_files_protect_the_whole_run(self):
        for name in (".keep", ".running", "owner.pid", "measurement.lock", "publication.json", "comparison.json"):
            marker = self.run_dir / name
            marker.touch()
            self.age()
            self.assertEqual((0, 0), self.prune())
            marker.unlink()
        self.age()
        (self.run_dir / "summary.md").touch()
        self.assertEqual((0, 0), self.prune())
        self.age()
        subprocess.run(["git", "add", "-f", str(self.sample)], cwd=self.root, check=True)
        self.assertEqual((0, 0), self.prune())
        self.assertTrue(self.sample.exists())

    def test_missing_corrupt_failed_and_incomplete_results_are_kept(self):
        path = self.run_dir / "results.json"
        path.unlink()
        self.age()
        self.assertEqual((0, 0), self.prune())
        for data in ("{", "{}", json.dumps(dict(self.report, LatencyRuns=[])),
                     json.dumps(dict(self.report, Scaling={"Failed": 0, "TimedOut": True})),
                     json.dumps(dict(self.report, AsyncWorkloads=[{"Failed": 0, "Missing": 1, "Duplicates": 0}]))):
            path.write_text(data)
            self.age()
            self.assertEqual((0, 0), self.prune())
        self.assertTrue(self.sample.is_file())

    def test_platform_measurement_and_links_are_never_followed(self):
        marker = self.artifacts / "platform-measurement.json"
        marker.touch()
        with self.assertRaisesRegex(ValueError, "measurement"):
            self.prune()
        marker.unlink()
        outside = self.root / "elsewhere"
        outside.write_text("external")
        try:
            (self.run_dir / "slimfaas-local.log").symlink_to(outside)
        except OSError as error:
            self.skipTest(str(error))
        self.age()
        self.assertEqual((0, 0), self.prune())
        self.assertTrue(self.sample.exists())
        moved = self.root / "other"
        self.artifacts.rename(moved)
        self.artifacts.symlink_to(moved, target_is_directory=True)
        with self.assertRaisesRegex(ValueError, "linked"):
            self.prune()
        self.assertEqual("external", outside.read_text())

    def test_file_replaced_after_inspection_is_protected(self):
        inspect = retention.inspect_run

        def replace(run, cutoff):
            selection = inspect(run, cutoff)
            self.sample.write_bytes(b"new measurement")
            return selection

        with patch.object(retention, "inspect_run", replace), self.assertRaisesRegex(ValueError, "changed"):
            self.prune()
        self.assertEqual(b"new measurement", self.sample.read_bytes())

    def test_other_directories_and_custom_campaign_names_are_out_of_scope(self):
        for relative in ("local-chaos/quick-20260101T000000Z", "slimfaas-local-benchmark/baseline",
                         "slimdata-lts/quick-20260101T000000Z", "slimdata-benchmark/before/publish"):
            shutil.copytree(self.run_dir, self.artifacts / relative)
        (self.run_dir / ".keep").touch()
        self.age()
        self.assertEqual((0, 0), self.prune())

    def test_only_successful_lab_and_matrix_samples_are_disposable(self):
        (self.run_dir / ".keep").touch()
        lab = self.artifacts / "memory-lab/aot-slimdata-set-c12-20260101T000000Z"
        matrix = self.artifacts / "slimdata-benchmark/batch-modes-20260101T000000Z"
        case = matrix / "official/runs/global-current-r1-slimdata-set-c12-20260101T000000Z"
        for run in (lab, case):
            (run / "state").mkdir(parents=True)
            (run / "state/wal").write_bytes(b"state")
            (run / "report.csv").write_text("summary")
            (run / "operations.json").write_text("retained")
            (run / "operations.csv").write_bytes(b"raw")
        screening = matrix / "screening/runs/failed-control"
        shutil.copytree(case, screening)
        (matrix / "official/comparison.md").write_text("Overall adoption result: **PASS**.")
        (matrix / "run-status.csv").write_text("phase,status\nofficial,1\n")
        (lab / "manifest.txt").write_text("load_exit_code=1\n")
        self.age()
        self.assertEqual((0, 0), self.prune())
        (lab / "manifest.txt").write_text("load_exit_code=0\n")
        (matrix / "run-status.csv").write_text("phase,status\nofficial,0\n")
        self.age()
        self.assertEqual((2, 6), self.prune())
        self.assertTrue((screening / "operations.csv").is_file())
        for run in (lab, case):
            self.assertTrue((run / "operations.json").exists())
            self.assertTrue((run / "state/wal").exists())

    def test_one_failed_comparison_protects_the_entire_ab_run(self):
        (self.run_dir / ".keep").touch()
        matrix = self.artifacts / "slimdata-benchmark/ab-20260101T000000Z"
        case = matrix / "runs/before-r1-slimdata-mixed-c12-20260101T000000Z"
        case.mkdir(parents=True)
        (case / "report.csv").write_text("summary")
        (case / "operations.json").write_text("retained")
        (case / "load.log").write_bytes(b"logs")
        (matrix / "run-status.csv").write_text("variant,status\nbefore,0\nafter,0\n")
        comparison = matrix / "comparison.md"
        for verdict in ("FAIL", "PASS"):
            comparison.write_text(f"| candidate | {verdict} |\nOverall adoption result: **PASS**.")
            self.age()
            self.assertEqual((0, 0) if verdict == "FAIL" else (1, 4), self.prune())

    def test_cli_is_read_only_unless_apply_is_explicit(self):
        for args in (["--days", "0"], ["--days", "-1"], ["--app"]):
            result = subprocess.run([sys.executable, self.cli, *args], cwd=self.root, capture_output=True)
            self.assertEqual(2, result.returncode)
        preview = subprocess.check_output([sys.executable, self.cli], cwd=self.root, text=True)
        self.assertIn("Dry run: 1 file, 7 bytes", preview)
        self.assertTrue(self.sample.exists())
        subprocess.check_output([sys.executable, self.cli, "--apply"], cwd=self.root)
        self.assertFalse(self.sample.exists())

    def test_new_raw_archives_are_ignored_but_summaries_are_publishable(self):
        shutil.copyfile(retention.ROOT / ".gitignore", self.root / ".gitignore")
        for folder in ("docs/benchmark-results", "docs/reliability/2099-12-31"):
            for name, ignored in (("raw.tar.gz", True), ("raw.zip", True), ("client.jsonl", True),
                                  ("state/wal", True), ("publication.json", False), ("report.md", False)):
                check = subprocess.run(["git", "check-ignore", "--no-index", "-q", f"{folder}/{name}"],
                                       cwd=self.root)
                self.assertEqual(0 if ignored else 1, check.returncode, name)


if __name__ == "__main__":
    unittest.main(verbosity=2)
