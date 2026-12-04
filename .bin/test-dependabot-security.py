#!/usr/bin/env python3
"""Focused tests for Dependabot security aggregation and release-age enforcement."""

from datetime import datetime, timedelta, timezone
import importlib.util
from pathlib import Path
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("dependabot_security", Path(__file__).with_name("dependabot-security.py"))
dependabot_security = importlib.util.module_from_spec(spec)
spec.loader.exec_module(dependabot_security)


class DependabotSecurityTests(unittest.TestCase):
    def test_security_update_detection_ignores_routine_updates(self):
        self.assertTrue(dependabot_security.is_security_update({
            "title": "Bump example from 1.0 to 1.1",
            "body": "This update includes a security fix.",
        }))
        self.assertTrue(dependabot_security.is_security_update({
            "title": "Bump example from 1.0 to 1.1",
            "body": "GHSA-abcd-efgh-ijkl",
        }))
        self.assertFalse(dependabot_security.is_security_update({
            "title": "Bump example from 1.0 to 1.1",
            "body": "Routine dependency update.",
        }))

    def test_files_are_grouped_by_package_ecosystem(self):
        files = [
            "src/SlimFaasPlanetSaver/package.json",
            "src/SlimFaasPlanetSaver/pnpm-lock.yaml",
            "samples/Fibonacci/Dockerfile",
            "Directory.Packages.props",
            ".github/workflows/main.yml",
        ]
        self.assertEqual(
            dependabot_security.ecosystem_for_files(files),
            {"npm", "docker", "nuget", "github-actions"},
        )

    def test_age_gate_requires_seven_full_days_since_dependabot_commit(self):
        now = datetime(2026, 12, 4, 12, tzinfo=timezone.utc)
        commit = {
            "author": {"login": "dependabot[bot]"},
            "commit": {"committer": {"date": (now - timedelta(days=7)).isoformat()}},
        }
        self.assertIsNone(dependabot_security.commit_age_error(commit, now))
        commit["commit"]["committer"]["date"] = (now - timedelta(days=7) + timedelta(seconds=1)).isoformat()
        self.assertIn("too new", dependabot_security.commit_age_error(commit, now))

    def test_age_gate_rejects_non_dependabot_or_future_commits(self):
        now = datetime(2026, 12, 4, 12, tzinfo=timezone.utc)
        commit = {
            "author": {"login": "someone-else"},
            "commit": {"committer": {"date": (now - timedelta(days=8)).isoformat()}},
        }
        self.assertIn("not authored by Dependabot", dependabot_security.commit_age_error(commit, now))
        commit["author"] = {"login": "dependabot[bot]"}
        commit["commit"]["committer"]["date"] = (now + timedelta(seconds=1)).isoformat()
        self.assertIn("too new", dependabot_security.commit_age_error(commit, now))

    def test_source_marker_round_trips_and_rejects_malformed_values(self):
        marker = dependabot_security.marker_for_sources([
            (42, "a" * 40),
            (7, "b" * 40),
        ])
        self.assertEqual(
            dependabot_security.source_refs(marker),
            [(7, "b" * 40), (42, "a" * 40)],
        )
        with self.assertRaisesRegex(ValueError, "Invalid source"):
            dependabot_security.source_refs("<!-- dependabot-security-source-prs: 42@bad -->")

    def test_aggregation_aborts_if_a_source_pr_changes_after_validation(self):
        source_sha = "a" * 40
        fetched = unittest.mock.Mock()
        fetched.stdout = "b" * 40 + "\n"
        with patch.object(dependabot_security, "_git") as git, patch.object(
            dependabot_security.subprocess, "run", return_value=fetched
        ):
            with self.assertRaisesRegex(ValueError, "changed while"):
                dependabot_security._fetch_verified_source(42, source_sha)
        git.assert_called_once_with("fetch", "origin", "refs/pull/42/head")


if __name__ == "__main__":
    unittest.main()
