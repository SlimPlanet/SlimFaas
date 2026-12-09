#!/usr/bin/env python3
"""Exercise the age gate, source authentication and single rolling pull request."""

from datetime import datetime, timedelta, timezone
import importlib.util
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import dependabot_release_age as age
from release_lib import run

spec = importlib.util.spec_from_file_location("security", Path(__file__).with_name("dependabot-security.py"))
security = importlib.util.module_from_spec(spec)
spec.loader.exec_module(security)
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


class RollingGroup(unittest.TestCase):
    """Use real Git trees, a local bare remote and an in-memory pull request API."""

    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        root = Path(self.directory.name)
        self.origin = root / "origin"
        self.clone = root / "clone"
        run("git", "init", "--quiet", "--bare", self.origin)
        run("git", "init", "--quiet", "-b", "main", self.clone)
        self.enable(patch.dict(os.environ, GITHUB_REPOSITORY=REPO))
        self.git("config", "user.name", "Reviewer")
        self.git("config", "user.email", "reviewer@example.org")
        self.git("remote", "add", "origin", self.origin)
        self.git("commit", "--quiet", "--allow-empty", "-m", "base")
        self.base = self.git("rev-parse", "HEAD")
        self.git("push", "--quiet", "origin", "main")
        self.prs = {}
        self.commits = {}
        self.graph = {}
        self.young = set()
        self.enable(patch.object(security, "run", side_effect=self.command))
        self.enable(patch.object(security, "gh", side_effect=self.api))
        self.enable(patch.object(security, "list_api", side_effect=self.page))
        self.enable(patch.object(age, "released_at", side_effect=lambda system, name, ver: NOW if name in self.young else OLD))

    def enable(self, context):
        self.addCleanup(context.stop)
        return context.start()

    def git(self, *args):
        return run("git", *args, cwd=self.clone, capture=True)

    def command(self, *args, **kwargs):
        if args[:2] == ("gh", "api"):
            sha = args[-1].split("...")[-1].partition("?")[0]
            return "HTTP/2 200 OK\nX-GitHub-Dependency-Graph-Snapshot-Warnings: \n\n" + json.dumps(self.graph[sha])
        return run(*args, cwd=self.clone, **kwargs)

    def api(self, path, method="GET", data=None):
        if method == "POST":
            self.assertEqual(path, f"repos/{REPO}/pulls")
            sha = self.git("rev-parse", "origin/" + security.BRANCH)
            self.prs[99] = self.pr(99, "Reviewer", security.BRANCH, sha) | {"body": data["body"]}
            return self.prs[99]
        pr = self.prs[int(path.split("/")[-1])]
        if method == "PATCH":
            pr.update(data)
        return pr

    def page(self, path):
        if path.startswith("pulls?"):
            return [pr for pr in self.prs.values() if pr["state"] == "open"]
        return self.commits[int(path.split("/")[1])]

    @staticmethod
    def pr(number, author, branch, sha):
        return {"number": number, "state": "open", "commits": 1, "user": {"login": author},
                "head": {"ref": branch, "sha": sha, "repo": {"full_name": REPO}}, "base": {"ref": "main"}}

    def source(self, number, ecosystem, name, filename=None):
        self.git("checkout", "--quiet", "--detach", self.base)
        filename = filename or f"{name}/lock"
        target = self.clone / filename
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(name)
        self.git("add", filename)
        self.git("commit", "--quiet", "-m", name)
        sha = self.git("rev-parse", "HEAD")
        self.git("push", "--quiet", "origin", f"HEAD:refs/pull/{number}/head")
        self.prs[number] = self.pr(number, security.BOT, f"dependabot/{ecosystem}/{name}", sha)
        self.commits[number] = [{"sha": sha, "parents": [{"sha": self.base}], "author": {"login": security.BOT},
                                 "committer": {"login": "web-flow"}, "commit": {"verification": {"verified": True}}}]
        self.graph[sha] = [{"change_type": "added", "ecosystem": ecosystem, "manifest": filename,
                            "name": name, "version": "1.0.0"}]
        return sha

    def test_one_group_across_ecosystems_and_directories_retries_and_exact_tree(self):
        self.source(1, "npm", "one")
        self.source(2, "nuget", "two")
        self.source(3, "npm", "three")
        self.young.add("three")
        self.source(4, "npm", "manual")
        self.prs[4]["user"]["login"] = "human"
        security.aggregate(NOW, dry_run=True)
        self.assertNotIn(99, self.prs)
        security.aggregate(NOW, dry_run=False)
        group = self.prs[99]
        head = group["head"]["sha"]
        security.verify_group(head, NOW)
        self.assertEqual(set(security.group_state(head)[1]), {1, 2})
        self.assertEqual([self.prs[n]["state"] for n in (1, 2, 3, 4)], ["closed", "closed", "open", "open"])
        security.aggregate(NOW, dry_run=False)
        self.assertEqual(self.git("rev-parse", "origin/" + security.BRANCH), head)
        next_week = NOW + timedelta(days=7)
        security.aggregate(next_week, dry_run=False)
        new_head = self.git("rev-parse", "origin/" + security.BRANCH)
        self.assertEqual(set(security.group_state(new_head)[1]), {1, 2, 3})
        security.verify_group(new_head, next_week)
        self.assertEqual(self.prs[3]["state"], "closed")
        changed = self.git("commit-tree", self.git("rev-parse", self.base + "^{tree}"), "-p", self.base,
                           "-m", self.git("show", "-s", "--format=%B", new_head))
        with self.assertRaisesRegex(ValueError, "tree differs"):
            security.verify_group(changed, next_week)

    def test_ineligible_closed_source_reopens_before_group_is_replaced(self):
        self.source(1, "npm", "one")
        self.source(2, "npm", "two")
        security.aggregate(NOW, dry_run=False)
        self.young.add("two")
        security.aggregate(NOW, dry_run=False)
        self.assertEqual(self.prs[2]["state"], "open")
        head = self.git("rev-parse", "origin/" + security.BRANCH)
        self.assertEqual(set(security.group_state(head)[1]), {1})

    def test_paginated_dependency_diff_and_snapshot_warnings(self):
        pages = ['HTTP/2 200 OK\nLink: <page2>; rel="next"\n\n[1]', 'HTTP/2 200 OK\n\n[2]']
        with patch.object(security, "run", side_effect=pages):
            self.assertEqual(security.dependency_changes(self.base, PIN), [1, 2])
        warning = "HTTP/2 200 OK\nX-GitHub-Dependency-Graph-Snapshot-Warnings: unavailable\n\n[]"
        with patch.object(security, "run", return_value=warning), self.assertRaisesRegex(ValueError, "Incomplete"):
            security.dependency_changes(self.base, PIN)

    def test_conflict_keeps_source_open_and_publish_failure_closes_nothing(self):
        self.source(1, "npm", "first", "shared/lock")
        self.source(2, "npm", "conflict", "shared/lock")
        with patch.object(security, "publish_group", side_effect=RuntimeError("push failed")), self.assertRaises(RuntimeError):
            security.aggregate(NOW, dry_run=False)
        self.assertEqual([p["state"] for p in self.prs.values()], ["open", "open"])
        security.aggregate(NOW, dry_run=False)
        self.assertEqual(set(security.group_state(self.prs[99]["head"]["sha"])[1]), {1})
        self.assertEqual(self.prs[2]["state"], "open")

    def test_rejects_replaced_head_unsigned_commits_and_forks(self):
        sha = self.source(1, "npm", "first")
        with self.assertRaisesRegex(ValueError, "expected Dependabot head"):
            security.source_parent(1, "b" * 40)
        self.commits[1][0]["commit"]["verification"]["verified"] = False
        with self.assertRaisesRegex(ValueError, "unverified"):
            security.source_parent(1, sha)
        self.prs[1]["head"]["repo"]["full_name"] = "fork/project"
        self.assertFalse(security.is_source(self.prs[1]))

    def test_markers_are_mandatory_and_unique(self):
        for text in ("", "Dependabot-source: 1@bad", f"Dependabot-source: 1@{PIN}\nDependabot-source: 1@{PIN}"):
            with self.assertRaises(ValueError):
                security.source_trailers(text)


if __name__ == "__main__":
    unittest.main()
