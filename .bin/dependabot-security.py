#!/usr/bin/env python3
"""Aggregate Dependabot security PRs and enforce a minimum update age."""

import argparse
from datetime import datetime, timedelta, timezone
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from urllib.error import HTTPError
from urllib.parse import quote, urlencode
from urllib.request import Request, urlopen

API_URL = "https://api.github.com"
AGE_LIMIT = timedelta(days=7)
SOURCE_MARKER = re.compile(r"<!-- dependabot-security-source-prs: (.*?) -->")
DEPENDABOT_LOGIN = "dependabot[bot]"
ECOSYSTEMS = ("docker", "github-actions", "npm", "nuget")
SECURITY_TEXT = re.compile(
    r"security update|security fix|security vulnerability|\bvulnerabilit(?:y|ies)\b|"
    r"\bCVE-\d{4}-\d+\b|\bGHSA-[\w-]+\b",
    re.I,
)


def parse_timestamp(value):
    timestamp = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if timestamp.tzinfo is None:
        raise ValueError(f"Timestamp has no timezone: {value}")
    return timestamp.astimezone(timezone.utc)


def commit_age_error(commit, now=None):
    author = commit.get("author") or {}
    date = (commit.get("commit") or {}).get("committer", {}).get("date")
    if author.get("login") != DEPENDABOT_LOGIN:
        return "the update commit was not authored by Dependabot"
    if not date:
        return "the update commit has no committer timestamp"
    age = (now or datetime.now(timezone.utc)) - parse_timestamp(date)
    if age < AGE_LIMIT:
        remaining = AGE_LIMIT - age
        return f"the Dependabot update commit is too new ({remaining} remaining)"
    return None


def is_security_update(pull_request):
    text = "\n".join((pull_request.get("title", ""), pull_request.get("body", "")))
    return bool(SECURITY_TEXT.search(text))


def ecosystem_for_files(files):
    ecosystems = set()
    for path in files:
        name = Path(path).name.lower()
        if path.startswith((".github/workflows/", ".github/actions/")):
            ecosystems.add("github-actions")
        elif name.endswith((".csproj", ".props", ".targets", ".nuspec")) or name == "packages.lock.json":
            ecosystems.add("nuget")
        elif name == "dockerfile" or name.startswith("dockerfile.") or name.endswith(".dockerfile"):
            ecosystems.add("docker")
        elif name in {
            "package.json",
            "package-lock.json",
            "npm-shrinkwrap.json",
            "pnpm-lock.yaml",
            "yarn.lock",
        }:
            ecosystems.add("npm")
    return ecosystems


def source_refs(body):
    match = SOURCE_MARKER.search(body or "")
    if not match:
        return []
    refs = []
    for value in match.group(1).split(","):
        number, separator, sha = value.strip().partition("@")
        if not separator or not number.isdigit() or not re.fullmatch(r"[0-9a-f]{40}", sha):
            raise ValueError("Invalid source pull request marker")
        refs.append((int(number), sha))
    return refs


def marker_for_sources(sources):
    values = ",".join(f"{number}@{sha}" for number, sha in sorted(sources))
    return f"<!-- dependabot-security-source-prs: {values} -->"


class GitHub:
    def __init__(self, repository, token):
        if not repository or not token:
            raise ValueError("GITHUB_REPOSITORY and GITHUB_TOKEN are required")
        self.repository = repository
        self.token = token

    def request_url(self, method, url, payload=None):
        body = json.dumps(payload).encode() if payload is not None else None
        request = Request(
            url,
            data=body,
            method=method,
            headers={
                "Accept": "application/vnd.github+json",
                "Authorization": "Bearer " + self.token,
                "X-GitHub-Api-Version": "2022-11-28",
                "Content-Type": "application/json",
            },
        )
        try:
            with urlopen(request, timeout=30) as response:
                return json.load(response)
        except HTTPError as error:
            detail = error.read().decode(errors="replace")
            raise RuntimeError(f"GitHub API {method} {url} failed ({error.code}): {detail}") from error

    def request(self, method, path, payload=None):
        return self.request_url(method, f"{API_URL}/repos/{self.repository}/{path}", payload)

    def current_user(self):
        return self.request_url("GET", f"{API_URL}/user")

    def pull_requests(self, state="open"):
        results = []
        page = 1
        while True:
            query = urlencode({"state": state, "per_page": 100, "page": page})
            items = self.request("GET", f"pulls?{query}")
            results.extend(items)
            if len(items) < 100:
                return results
            page += 1

    def pull_request(self, number):
        return self.request("GET", f"pulls/{number}")

    def files(self, number):
        results = []
        page = 1
        while True:
            query = urlencode({"per_page": 100, "page": page})
            items = self.request("GET", f"pulls/{number}/files?{query}")
            results.extend(items)
            if len(items) < 100:
                return results
            page += 1

    def pull_request_commits(self, number):
        results = []
        page = 1
        while True:
            query = urlencode({"per_page": 100, "page": page})
            items = self.request("GET", f"pulls/{number}/commits?{query}")
            results.extend(items)
            if len(items) < 100:
                return results
            page += 1

    def commit(self, sha):
        return self.request("GET", f"commits/{quote(sha, safe='')}")

    def update_pull_request(self, number, payload):
        return self.request("PATCH", f"pulls/{number}", payload)

    def create_pull_request(self, payload):
        return self.request("POST", "pulls", payload)


def fetch_candidate(github, pull_request):
    if (pull_request.get("user") or {}).get("login") != DEPENDABOT_LOGIN or not is_security_update(pull_request):
        return None
    files = github.files(pull_request["number"])
    ecosystems = ecosystem_for_files([item["filename"] for item in files])
    sha = pull_request["head"]["sha"]
    commit = github.commit(sha)
    if commit_age_error(commit):
        return None
    return {"number": pull_request["number"], "sha": sha, "ecosystems": ecosystems}


def _git(*arguments):
    subprocess.run(["git", *arguments], check=True)


def _fetch_verified_source(number, expected_sha):
    _git("fetch", "origin", f"refs/pull/{number}/head")
    fetched_sha = subprocess.run(
        ["git", "rev-parse", "FETCH_HEAD"],
        check=True,
        capture_output=True,
        text=True,
    ).stdout.strip()
    if fetched_sha != expected_sha:
        raise ValueError(f"Source PR #{number} changed while its update was being aggregated")


def _push_branch(branch):
    remote = subprocess.run(
        ["git", "ls-remote", "--heads", "origin", f"refs/heads/{branch}"],
        check=True,
        capture_output=True,
        text=True,
    )
    expected = remote.stdout.split()[0] if remote.stdout.strip() else ""
    _git(
        "push",
        f"--force-with-lease=refs/heads/{branch}:{expected}",
        "origin",
        f"HEAD:refs/heads/{branch}",
    )


def aggregate(github, base_branch):
    open_prs = github.pull_requests()
    open_by_number = {pr["number"]: pr for pr in open_prs}
    groups = {ecosystem: {} for ecosystem in ECOSYSTEMS}
    automation_login = github.current_user()["login"]

    for pull_request in open_prs:
        candidate = fetch_candidate(github, pull_request)
        if candidate:
            for ecosystem in candidate["ecosystems"]:
                groups[ecosystem][candidate["number"]] = candidate["sha"]

    active_groups = {}
    for pull_request in open_prs:
        branch = pull_request["head"]["ref"]
        if not branch.startswith("dependabot-security/") or not source_refs(pull_request.get("body")):
            continue
        if (pull_request.get("user") or {}).get("login") != automation_login:
            continue
        ecosystem = branch.removeprefix("dependabot-security/")
        if ecosystem not in groups:
            continue
        active_groups[ecosystem] = pull_request
        for number, sha in source_refs(pull_request.get("body")):
            source = github.pull_request(number)
            if (source.get("user") or {}).get("login") != DEPENDABOT_LOGIN or not is_security_update(source):
                raise ValueError(f"Source PR #{number} is no longer a security update")
            if source["head"]["sha"] != sha:
                raise ValueError(f"Source PR #{number} changed after aggregation")
            commit = github.commit(sha)
            if commit_age_error(commit):
                raise ValueError(f"Source PR #{number} update is not at least seven days old")
            files = github.files(number)
            if ecosystem not in ecosystem_for_files([item["filename"] for item in files]):
                raise ValueError(f"Source PR #{number} does not update the {ecosystem} ecosystem")
            groups[ecosystem][number] = sha

    for ecosystem, sources in groups.items():
        if not sources:
            continue
        branch = f"dependabot-security/{ecosystem}"
        _git("fetch", "origin", base_branch)
        _git("checkout", "-B", branch, f"origin/{base_branch}")
        for number, sha in sorted(sources.items()):
            _fetch_verified_source(number, sha)
            _git("merge", "--no-ff", "--no-edit", "FETCH_HEAD")
        _push_branch(branch)

        marker = marker_for_sources(sources.items())
        body = (
            f"Consolidates Dependabot security updates for the **{ecosystem}** ecosystem.\n\n"
            "The source pull requests are closed after this pull request is created. "
            "Their Dependabot commits are at least seven days old; the release-age check "
            "runs again on this consolidated pull request.\n\n"
            f"{marker}"
        )
        existing = active_groups.get(ecosystem)
        if existing:
            aggregate_pr = github.update_pull_request(existing["number"], {"body": body})
        else:
            aggregate_pr = github.create_pull_request({
                "title": f"fix: consolidate {ecosystem} security updates",
                "head": branch,
                "base": base_branch,
                "body": body,
            })

        for number in sources:
            source = open_by_number.get(number)
            if not source:
                continue
            source_body = source.get("body") or ""
            note = f"\n\nSuperseded by consolidated security update PR #{aggregate_pr['number']}."
            github.update_pull_request(number, {
                "state": "closed",
                "body": source_body if note.strip() in source_body else source_body + note,
            })
        print(f"{ecosystem}: {aggregate_pr['html_url']} ({len(sources)} source PRs)")


def check_age(github, number):
    pull_request = github.pull_request(number)
    refs = source_refs(pull_request.get("body"))
    if refs:
        included_commits = {item["sha"] for item in github.pull_request_commits(number)}
        commits = [(source_number, github.commit(sha)) for source_number, sha in refs]
        for source_number, sha in refs:
            source = github.pull_request(source_number)
            if (source.get("user") or {}).get("login") != DEPENDABOT_LOGIN or not is_security_update(source):
                raise ValueError(f"Source PR #{source_number} is not a Dependabot security update")
            if source["head"]["sha"] != sha or sha not in included_commits:
                raise ValueError(f"Source PR #{source_number} update is not included in this pull request")
            ecosystems = ecosystem_for_files([item["filename"] for item in github.files(source_number)])
            branch = pull_request["head"]["ref"].removeprefix("dependabot-security/")
            if branch not in ecosystems:
                raise ValueError(f"Source PR #{source_number} does not update the {branch} ecosystem")
    elif (pull_request.get("user") or {}).get("login") == DEPENDABOT_LOGIN and is_security_update(pull_request):
        commits = [(number, github.commit(pull_request["head"]["sha"]))]
    else:
        print("Not a Dependabot security update; release-age check is not applicable.")
        return

    errors = []
    for source_number, commit in commits:
        error = commit_age_error(commit)
        if error:
            errors.append(f"PR #{source_number}: {error}")
    if errors:
        raise ValueError("Minimum release age not met:\n" + "\n".join(errors))
    print(f"All {len(commits)} Dependabot update(s) are at least seven days old.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    subparsers = parser.add_subparsers(dest="command", required=True)
    aggregate_parser = subparsers.add_parser("aggregate")
    aggregate_parser.add_argument("--base-branch", required=True)
    age_parser = subparsers.add_parser("check-age")
    age_parser.add_argument("--pull-request", type=int, required=True)
    args = parser.parse_args()

    try:
        github = GitHub(os.environ.get("GITHUB_REPOSITORY"), os.environ.get("GITHUB_TOKEN"))
        if args.command == "aggregate":
            aggregate(github, args.base_branch)
        else:
            check_age(github, args.pull_request)
    except (RuntimeError, ValueError, OSError, subprocess.CalledProcessError) as error:
        print(error, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
