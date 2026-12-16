#!/usr/bin/env python3
"""Check admission benchmark arguments without launching a build or a cluster."""
from contextlib import redirect_stderr
from io import StringIO
from pathlib import Path
import runpy
import sys
import tempfile
import unittest
from unittest.mock import patch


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

    def test_driver_bounds_are_checked_before_starting_the_cluster(self):
        for name, maximum in [("messages", 50000), ("concurrency", 1024), ("timeout", 7200)]:
            for value in ["--help", "0", "-1", str(maximum + 1)]:
                with self.subTest(name=name, value=value):
                    self.reject("run-admission-backlog.py",
                                ["--runtime", "unused", f"--{name}={value}", "--output"], f"--{name} must be")


if __name__ == "__main__":
    unittest.main()
