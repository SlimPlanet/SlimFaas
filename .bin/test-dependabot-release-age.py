#!/usr/bin/env python3
"""Exercise the release-age check for native Dependabot security groups."""

from datetime import datetime, timedelta, timezone
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import dependabot_release_age as age
from release_lib import run

NOW = datetime(2026, 12, 9, 12, tzinfo=timezone.utc)
OLD = NOW - timedelta(days=7)
REPO = "example/project"
PIN = "a" * 40


class ReleaseDates(unittest.TestCase):
    def test_exact_seven_day_boundary_for_every_version(self):
        age.require_age([("direct", OLD), ("transitive", OLD)], NOW)
        for date in (OLD + timedelta(microseconds=1), NOW + timedelta(days=1)):
            with self.assertRaisesRegex(ValueError, "transitive is eligible on"):
                age.require_age([("direct", OLD), ("transitive", date)], NOW)

    def test_registry_date_for_scoped_package_and_unknown_version(self):
        self.addCleanup(age.released_at.cache_clear)
        data = json.dumps({"publishedAt": OLD.isoformat()}).encode()
        with patch.object(age, "download", side_effect=[data, None, b"{}"]) as download:
            self.assertEqual(age.released_at("npm", "@org/pkg", "1.0.0"), OLD)
            self.assertIn("%40org%2Fpkg", download.call_args.args[0])
            for version in ("2.0.0", "3.0.0"):
                with self.assertRaisesRegex(ValueError, "No registry publication date"):
                    age.released_at("npm", "@org/pkg", version)

    def test_actions_bind_published_release_tag_to_the_pin(self):
        action, = age.actions_in(f"      - uses: 'actions/checkout@{PIN}' # v7.0.1")
        with patch.object(age, "gh", side_effect=[{"sha": PIN}, {"draft": False, "published_at": OLD.isoformat()}]):
            self.assertEqual(age.action_date(*action), OLD)
        with patch.object(age, "gh", return_value={"sha": "b" * 40}), self.assertRaisesRegex(ValueError, "does not match"):
            age.action_date(*action)
        with self.assertRaisesRegex(ValueError, "pinned release tag"):
            age.action_date("actions/checkout", PIN, "")

    def test_images_use_the_registry_timestamp_and_match_the_digest(self):
        item = {"tag_last_pushed": OLD.isoformat(), "digest": "sha256:abc"}
        with patch.object(age, "download", return_value=json.dumps(item).encode()) as download:
            self.assertEqual(age.image_date("node:26@sha256:abc"), OLD)
            self.assertIn("/library/node/tags/26", download.call_args.args[0])
            with self.assertRaisesRegex(ValueError, "No matching image"):
                age.image_date("node:26@sha256:wrong")
        with patch.object(age, "mcr_tags", return_value={"11": {"lastModifiedDate": OLD.isoformat()}}):
            self.assertEqual(age.image_date("mcr.microsoft.com/dotnet/sdk:11"), OLD)
        with self.assertRaisesRegex(ValueError, "Unsupported image registry"):
            age.image_date("unknown.test/node:26")

    def test_unindexed_manifests_and_unknown_files(self):
        nuget = '<Project><PackageVersion Include="X" Version="1.2.3" /></Project>'
        uv = '[[package]]\nname="test-pkg"\nversion="1.2.3"\nsource={ registry="https://pypi.org/simple" }'
        js = '{"dependencies":{"@org/pkg":"^1.2.3"}}'
        with patch.object(age, "released_at", return_value=OLD) as lookup:
            for filename, before, after in (("Directory.Packages.props", "<Project/>", nuget),
                                            ("uv.lock", "package=[]", uv), ("package.json", "{}", js)):
                self.assertEqual(len(list(age.extra_evidence(filename, before, after, PIN))), 1)
            self.assertEqual([call.args for call in lookup.call_args_list],
                             [("nuget", "X", "1.2.3"), ("pypi", "test-pkg", "1.2.3"), ("npm", "@org/pkg", "1.2.3")])
        with patch.object(age, "contents_at", return_value=""), self.assertRaisesRegex(ValueError, "No verifiable"):
            list(age.release_evidence({"unknown.lock"}, [], PIN, PIN))
        with patch.object(age, "contents_at", return_value=uv), patch.object(age, "released_at", return_value=OLD):
            dates = age.extra_evidence("pyproject.toml", "[project]", '[project]\ndependencies=["Test_Pkg>=1"]', PIN)
            self.assertEqual(list(dates), [("test-pkg", OLD)])


class GroupedPullRequest(unittest.TestCase):
    def test_native_group_across_directories_with_an_advancing_base(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)

            def git(*args):
                return run("git", *args, cwd=root, capture=True)

            git("init", "--quiet", "-b", "main")
            git("config", "user.name", "Reviewer")
            git("config", "user.email", "reviewer@example.org")
            git("commit", "--quiet", "--allow-empty", "-m", "Base")
            ancestor = git("rev-parse", "HEAD")
            git("switch", "--quiet", "-c", "security-update")
            changes = []
            for name in ("site", "dashboard"):
                path = Path(name) / "package-lock.json"
                (root / name).mkdir()
                (root / path).write_text("{}")
                changes.append({"manifest": path.as_posix(), "ecosystem": "npm", "change_type": "added",
                                "name": name, "version": "1.0.0"})
            git("add", ".")
            git("commit", "--quiet", "-m", "Group two npm updates")
            head = git("rev-parse", "HEAD")
            git("switch", "--quiet", "main")
            (root / "unrelated.txt").write_text("main advanced")
            git("add", ".")
            git("commit", "--quiet", "-m", "Advance main")
            base = git("rev-parse", "HEAD")

            def local_run(*args, **kwargs):
                return run(*args, cwd=root, **kwargs)

            earlier_release = NOW - timedelta(days=6)
            with (patch.object(age, "run", side_effect=local_run),
                  patch.object(age, "dependency_changes", return_value=changes) as graph,
                  patch.object(age, "released_at", side_effect=[earlier_release, NOW, earlier_release, NOW])):
                with self.assertRaisesRegex(ValueError, r"npm/dashboard@1\.0\.0 is eligible on"):
                    age.check_pull_request(REPO, base, head, NOW)
                age.check_pull_request(REPO, base, head, NOW + timedelta(days=7))
                graph.assert_called_with(REPO, ancestor, head)
            self.assertEqual(git("rev-parse", "HEAD"), base)

    def test_paginated_dependency_diff_and_snapshot_warnings(self):
        pages = ['HTTP/2 200 OK\nLink: <page2>; rel="next"\n\n[1]', 'HTTP/2 200 OK\n\n[2]']
        with patch.object(age, "run", side_effect=pages):
            self.assertEqual(age.dependency_changes(REPO, PIN, PIN), [1, 2])
        warning = "HTTP/2 200 OK\nX-GitHub-Dependency-Graph-Snapshot-Warnings: unavailable\n\n[]"
        with patch.object(age, "run", return_value=warning), self.assertRaisesRegex(ValueError, "Incomplete"):
            age.dependency_changes(REPO, PIN, PIN)

    def test_missing_release_evidence_blocks_the_group(self):
        with self.assertRaisesRegex(ValueError, "No verifiable dependency releases"):
            age.require_age([], NOW)


if __name__ == "__main__":
    unittest.main()
