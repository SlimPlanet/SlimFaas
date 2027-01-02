#!/usr/bin/env python3
"""Check admission benchmark arguments without launching a build or a cluster."""
from contextlib import redirect_stderr
from io import StringIO
from pathlib import Path
import json
import runpy
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch


class AdmissionBenchmarkArguments(unittest.TestCase):
    def reject(self, script, arguments, message):
        path = Path(__file__).with_name(script)
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "results"
            stderr = StringIO()
            with (patch.object(sys, "argv", [str(path), *arguments, str(output)]),
                  patch("subprocess.Popen", side_effect=AssertionError("unexpected child process")),
                  redirect_stderr(stderr), self.assertRaises(SystemExit) as failure):
                runpy.run_path(str(path), run_name="__main__")
            self.assertEqual(failure.exception.code, 2)
            self.assertIn(message, stderr.getvalue())
            self.assertFalse(output.exists())

    def test_revision_cannot_be_a_git_option_even_after_option_termination(self):
        for revision in ["--help", "-q", "", "HEAD\nmain"]:
            with self.subTest(revision=revision):
                self.reject("build-queue-drain-probe.py", ["--", revision], "Expected a Git revision")

    def test_only_a_resolved_commit_can_reach_git_archive(self):
        path = Path(__file__).with_name("build-queue-drain-probe.py")
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "probe"
            with (patch.object(sys, "argv", [str(path), "HEAD~1", str(output)]),
                  patch("subprocess.check_output", return_value="HEAD~1 missing\n") as git,
                  redirect_stderr(StringIO()), self.assertRaises(SystemExit)):
                runpy.run_path(str(path), run_name="__main__")
            git.assert_called_once_with(["git", "cat-file", "--batch-check=%(objectname) %(objecttype)"],
                                        input="HEAD~1^{commit}\n", cwd=path.resolve().parents[1], text=True)
            self.assertFalse(output.exists())

    def test_missing_runtime_leaves_a_failed_run(self):
        path = Path(__file__).with_name("run-admission-backlog.py")
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "results"
            with (patch.object(sys, "argv", [str(path), "--runtime", str(output / "missing"),
                                             "--output", str(output)]), self.assertRaises(FileNotFoundError)):
                runpy.run_path(str(path), run_name="__main__")
            self.assertIs(json.loads((output / "status.json").read_text())["passed"], False)

    def test_activity_cycles_require_a_long_production_run_and_two_idle_workers(self):
        required = ["--runtime", "gateway", "--worker", "worker", "--output"]
        for invalid in (["--sequence", "B", "--functions", "3"],
                        ["--sequence", "C", "--functions", "100", "--messages", "1200"],
                        ["--sequence", "B", "--functions", "2", "--messages", "1200"]):
            self.reject("run-activity-comparison.py", ["--cycle-idle", *invalid, *required], "Cycling requires")
        self.reject("run-activity-comparison.py", ["--driver-image=--privileged", *required], "image name")
        controller = runpy.run_path(str(Path(__file__).with_name("run-activity-comparison.py")))
        manifest = controller["manifest"]
        timeout = "SlimFaas/TimeoutSecondBeforeSetReplicasMin"
        self.assertNotIn(timeout, manifest(Path("worker"), Path("test"), 100))
        self.assertEqual(2, manifest(Path("worker"), Path("test"), 100, cycle=True).count(timeout))

    def test_activity_variants_require_the_expected_barriers_and_live_followers(self):
        comparison = runpy.run_path(str(Path(__file__).with_name("run-activity-comparison.py")))
        verify = comparison["validate"]

        def sample(keys, barriers, pages=0, streams=0):
            return {"slimfaas_activity_keys": keys, "slimfaas_activity_read_barrier_count": barriers,
                    "slimfaas_activity_duplex_pages": pages, "slimfaas_activity_duplex_streams": streams,
                    "slimfaas_activity_duplex_failures": 0, "slimfaas_activity_post_fallbacks": 0}

        before = [sample(0, 0), sample(0, 0, 3, 1), sample(0, 0, 4, 1)]
        grouped = [sample(100, 1), sample(100, 1, 7, 1), sample(100, 1, 8, 1)]
        verify(before, grouped, "C", 100)
        verify([sample(0, 0)] * 3, [sample(100, 100)] * 3, "A", 100)
        verify([sample(0, 0)] * 3, [sample(100, 1)] * 3, "B", 100)
        with self.assertRaises(RuntimeError):
            verify(before, grouped, "A", 100)
        with self.assertRaises(RuntimeError):
            verify(before, [sample(100, 1)] * 3, "C", 100)
        with self.assertRaises(RuntimeError):
            verify(before, [*grouped[:2], sample(100, 1, 8, 2)], "D", 100)
        with self.assertRaises(RuntimeError):
            verify(before[:2], [sample(100, 1)] * 2, "B", 100)
        with self.assertRaises(RuntimeError):
            verify([sample(100, 1)] * 3, [sample(0, 0)] * 3, "B", 100)

    def test_duplex_rejects_late_failure_or_post_on_an_existing_connection(self):
        verify = runpy.run_path(str(Path(__file__).with_name("run-activity-comparison.py")))["validate"]

        def sample(n, pages):
            return {"slimfaas_activity_keys": 100 * n, "slimfaas_activity_read_barrier_count": n,
                    "slimfaas_activity_duplex_pages": pages, "slimfaas_activity_duplex_streams": int(pages > 0),
                    "slimfaas_activity_duplex_failures": 0, "slimfaas_activity_post_fallbacks": 0}

        before = [sample(5, 0), sample(5, 9), sample(5, 12)]
        after = [sample(6, 0), sample(6, 10), sample(6, 22)]
        for counter in ("slimfaas_activity_duplex_failures", "slimfaas_activity_post_fallbacks"):
            with self.subTest(counter=counter), self.assertRaises(RuntimeError):
                verify(before, [after[0], after[1] | {counter: 1}, after[2]], "C", 100)
            # A node can change roles and fall back without completing a page.
            with self.subTest(no_page=counter), self.assertRaises(RuntimeError):
                verify(before, [after[0] | {counter: 1}, *after[1:]], "D", 100)
            with self.subTest(missing=counter), self.assertRaises(RuntimeError):
                verify(before, [after[0], {k: v for k, v in after[1].items() if k != counter}, after[2]], "C", 100)

    def test_scrape_retries_a_split_observation_but_rejects_persistent_mismatch(self):
        controller = runpy.run_path(str(Path(__file__).with_name("run-activity-comparison.py")))

        def sample(keys):
            return 200, {}, f"slimfaas_activity_keys {keys}\nslimfaas_activity_read_barrier_count 10\n".encode()

        with tempfile.TemporaryDirectory() as output:
            target = Path(output) / "before.prom"
            with patch.dict(controller["CHAOS"], request=Mock(side_effect=[sample(900), sample(1000)])):
                controller["scrape"](30121, target, "B", 100)
                self.assertEqual(target.read_bytes(), sample(1000)[2])
            with patch.dict(controller["CHAOS"], request=Mock(return_value=sample(900))):
                with self.assertRaises(RuntimeError):
                    controller["scrape"](30121, target.with_name("after.prom"), "B", 100)

    def test_depth_driver_supports_managed_and_self_contained_launchers(self):
        controller = runpy.run_path(str(Path(__file__).with_name("run-admission-backlog.py")))
        for suffix in ("", ".dll"):
            with self.subTest(suffix=suffix), tempfile.TemporaryDirectory() as work:
                root = Path(work).resolve()
                driver = root / ("driver" + suffix)
                driver.touch()
                run = Mock(return_value=True)
                with patch.object(sys, "argv", ["backlog", "--depth", "--runtime", __file__,
                                 "--driver", str(driver), "--output", str(root / "output"),
                                 "--messages", "1000000"]), patch("runpy.run_path", return_value={"campaign": run}):
                    self.assertEqual(controller["main"](), 0)
                command = run.call_args.args[5]
                self.assertEqual(command[:command.index("features")], (["dotnet"] if suffix else []) + [str(driver)])
                self.assertIn("queue-depth", command)
                self.assertEqual(run.call_args.args[6]["SlimData__SnapshotIntervalEntries"], "500")
                self.assertEqual(run.call_args.args[6]["SlimData__SnapshotIntervalBytes"], "33554432")

    def test_depth_snapshot_selector_and_inherited_values(self):
        controller = runpy.run_path(str(Path(__file__).with_name("run-admission-backlog.py")))
        for options, mode in (([], "A"), (["--incremental"], "C"), (["--snapshot-mode", "A"], "A"),
                              (["--snapshot-mode", "B"], "B"), (["--snapshot-mode", "C"], "C"),
                              (["--snapshot-mode", "D"], "D"), (["--snapshot-mode", "E"], "E")):
            with self.subTest(mode=mode), tempfile.TemporaryDirectory() as work:
                run = Mock(return_value=True)
                with patch.object(sys, "argv", ["backlog", "--depth", "--runtime", __file__,
                     "--driver", __file__, "--output", str(Path(work) / "output"), *options]), \
                     patch.dict("os.environ", {"SlimData__IncrementalSnapshots": "true",
                                               "SLIMFAAS_BENCHMARK_FULL_OVERLAP": "1"}), \
                     patch("runpy.run_path", return_value={"campaign": run}):
                    self.assertEqual(controller["main"](), 0)
                env = run.call_args.args[6]
                self.assertEqual(env["SLIMFAAS_BENCHMARK_SNAPSHOT"], mode)
                self.assertEqual(env["SlimData__IncrementalSnapshots"], str(mode == "C").lower())
                self.assertEqual(env["SLIMFAAS_BENCHMARK_FULL_OVERLAP"], "1" if mode == "B" else "0")

    def test_driver_bounds_are_checked_before_starting_the_cluster(self):
        for name, maximum in [("messages", 50000), ("concurrency", 1024), ("timeout", 7200)]:
            for value in ["--help", "0", "-1", str(maximum + 1)]:
                with self.subTest(name=name, value=value):
                    self.reject("run-admission-backlog.py",
                                ["--runtime", "unused", f"--{name}={value}", "--output"], f"--{name} must be")


if __name__ == "__main__":
    unittest.main()
