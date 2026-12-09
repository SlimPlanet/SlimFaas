#!/usr/bin/env python3
"""Build and independently verify the repository's single Dependabot security PR."""

import argparse
from datetime import datetime, timezone
import json
import os
import re
import subprocess
from dependabot_release_age import release_evidence, require_age
from release_lib import SHA, gh, run

BOT = "dependabot[bot]"
BASE = "main"
BRANCH = "dependabot-security/all"
TRAILER = "Dependabot-source: "
TITLE = "fix(deps): update vulnerable dependencies"


def full_sha(value):
    if not SHA.fullmatch(value):
        raise ValueError(f"Expected a full Git object ID: {value!r}")
    return value


def git(*args):
    return run("git", *args, capture=True)


def api_path(path):
    return f"repos/{os.environ['GITHUB_REPOSITORY']}/{path}"


def list_api(path):
    pages = json.loads(run("gh", "api", "--paginate", "--slurp", api_path(path), capture=True))
    return [item for page in pages for item in page]


def source_parent(number, sha):
    pr = gh(api_path(f"pulls/{number}"))
    if not is_source(pr) or pr["head"]["sha"] != sha:
        raise ValueError(f"PR #{number} is no longer the expected Dependabot head")
    commits = list_api(f"pulls/{number}/commits?per_page=100")
    if len(commits) != pr["commits"] or not commits or commits[-1]["sha"] != sha:
        raise ValueError(f"Incomplete or changed commit list for #{number}")
    parent = full_sha(commits[0]["parents"][0]["sha"])
    previous = parent
    for commit in commits:
        signature = commit["commit"]["verification"]
        if ([p["sha"] for p in commit["parents"]] != [previous]
                or (commit["author"] or {}).get("login") != BOT
                or not signature["verified"] or (commit["committer"] or {}).get("login") != "web-flow"):
            raise ValueError(f"PR #{number} contains an unverified or non-Dependabot change")
        previous = commit["sha"]
    return parent


def dependency_changes(parent, head):
    changes = []
    page = 1
    while True:
        path = api_path(f"dependency-graph/compare/{parent}...{head}?per_page=100&page={page}")
        response = run("gh", "api", "--include", path, capture=True)
        headers, body = response.split("\n\n", 1)
        fields = {k.lower(): v.strip() for line in headers.splitlines() if ":" in line
                  for k, v in [line.split(":", 1)]}
        if fields.get("x-github-dependency-graph-snapshot-warnings"):
            raise ValueError(f"Incomplete dependency snapshots for {head}")
        changes.extend(json.loads(body))
        if 'rel="next"' not in fields.get("link", ""):
            return changes
        page += 1


def inspect_source(number, sha, base, now):
    parent = source_parent(number, sha)
    # Fetch only into the object database. Never check out a candidate's scripts.
    git("fetch", "--quiet", "--no-tags", "origin", f"refs/pull/{int(number)}/head")
    if git("rev-parse", "FETCH_HEAD") != sha:
        raise ValueError(f"PR #{number} changed during inspection")
    git("merge-base", "--is-ancestor", parent, base)
    files = set(git("diff", "--name-only", "--no-renames", parent, sha).splitlines())
    if not files:
        raise ValueError(f"PR #{number} has no changed files")
    require_age(release_evidence(files, dependency_changes(parent, sha), parent, sha), now)
    return parent


def is_source(pr):
    repo = os.environ["GITHUB_REPOSITORY"]
    return (pr["user"]["login"] == BOT and pr["base"]["ref"] == BASE
            and (pr["head"]["repo"] or {}).get("full_name") == repo
            and pr["head"]["ref"].startswith("dependabot/"))


def source_trailers(message):
    refs = {}
    for line in message.splitlines():
        if line.startswith(TRAILER):
            number, sha = line[len(TRAILER):].split("@")
            if not re.fullmatch(r"[1-9]\d*", number, re.ASCII) or int(number) in refs:
                raise ValueError("Invalid Dependabot source number")
            refs[int(number)] = full_sha(sha)
    if not refs:
        raise ValueError("Missing Dependabot sources on the group commit")
    return refs


def group_state(head):
    parents = git("show", "-s", "--format=%P", head).split()
    if len(parents) != 1:
        raise ValueError("Expected a single group commit on main")
    base = full_sha(parents[0])
    git("merge-base", "--is-ancestor", base, f"origin/{BASE}")
    return base, source_trailers(git("show", "-s", "--format=%B", head))


def commit_tree(tree, parent, message):
    return full_sha(git("commit-tree", full_sha(tree), "-p", full_sha(parent), "-m", message))


def merge_source(current, parent, sha):
    try:
        return git("merge-tree", "--write-tree", f"--merge-base={parent}", current, sha)
    except subprocess.CalledProcessError as error:
        if error.returncode == 1:
            raise ValueError("merge conflict with main or an earlier source") from error
        raise


def assemble(base, sources, required, now):
    current = base
    included = {}
    held = set()
    for number, sha in sources.items():
        try:
            parent = inspect_source(number, sha, base, now)
            tree = merge_source(current, parent, sha)
        except ValueError as error:
            if number in required:
                raise
            held.add(number)
            print(f"Holding #{number}: {error}", flush=True)
            continue
        if tree != git("rev-parse", f"{current}^{{tree}}"):
            current = commit_tree(tree, current, f"Apply #{number}")
            included[number] = sha
    return git("rev-parse", f"{current}^{{tree}}"), included, held


def verify_group(head, now):
    base, sources = group_state(head)
    tree, included, _ = assemble(base, sources, sources, now)
    if sources != included or git("rev-parse", f"{head}^{{tree}}") != tree:
        raise ValueError("Group tree differs from the eligible Dependabot sources")


def aggregate(now, dry_run):
    base = full_sha(git("rev-parse", f"origin/{BASE}"))
    pulls = list_api(f"pulls?state=open&base={BASE}&per_page=100")
    group = next((p for p in pulls if p["head"]["ref"] == BRANCH
                  and (p["head"]["repo"] or {}).get("full_name") == os.environ["GITHUB_REPOSITORY"]), None)
    sources = {}
    old_head = None
    if group:
        old_head = full_sha(group["head"]["sha"])
        git("fetch", "--quiet", "origin", old_head)
        _, sources = group_state(old_head)
    open_sources = {p["number"]: full_sha(p["head"]["sha"])
                    for p in sorted(pulls, key=lambda item: item["number"]) if is_source(p)}
    tree, included, held = assemble(base, sources | open_sources, set(), now)
    if dry_run:
        print(f"Eligible source PRs: {sorted(included)}")
        return
    # Restore a previously superseded source before removing it from the group.
    for number in held & (sources.keys() - open_sources.keys()):
        gh(api_path(f"pulls/{number}"), "PATCH", {"state": "open"})
    if not included:
        if group:
            gh(api_path(f"pulls/{group['number']}"), "PATCH", {"state": "closed"})
        return
    publish_group(group, old_head, base, tree, included)
    for number in included.keys() & open_sources.keys():
        source = gh(api_path(f"pulls/{number}"))
        if source["state"] == "open" and source["head"]["sha"] == included[number]:
            gh(api_path(f"pulls/{number}"), "PATCH", {"state": "closed"})


def publish_group(group, old_head, base, tree, included):
    trailers = "\n".join(f"{TRAILER}{n}@{sha}" for n, sha in included.items())
    body = "Grouped Dependabot security updates checked against the seven-day release-age policy.\n\n"
    body += "\n".join(f"- #{n} at `{sha}`" for n, sha in included.items())
    if not old_head or group_state(old_head) != (base, included) or git("rev-parse", f"{old_head}^{{tree}}") != tree:
        signer = git("var", "GIT_AUTHOR_IDENT").rsplit(" ", 2)[0]
        head = commit_tree(tree, base, f"{TITLE}\n\n{trailers}\n\nSigned-off-by: {signer}")
        ref = f"refs/heads/{BRANCH}"
        # A previous merged group may have left its branch behind.
        remote = git("ls-remote", "--heads", "origin", ref).split()
        expected = old_head or (full_sha(remote[0]) if remote else "")
        git("push", f"--force-with-lease={ref}:{expected}", "origin", f"{head}:{ref}")
    if not group:
        gh(api_path("pulls"), "POST", {"title": TITLE, "body": body, "base": BASE, "head": BRANCH})
    elif group["body"] != body:
        gh(api_path(f"pulls/{group['number']}"), "PATCH", {"body": body})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=["aggregate", "check-age"])
    parser.add_argument("--dry-run", action="store_true")
    parser.add_argument("--head", type=full_sha)
    parser.add_argument("--pull-request", type=int)
    args = parser.parse_args()
    now = datetime.now(timezone.utc)
    if args.command == "aggregate":
        aggregate(now, args.dry_run)
    else:
        pr = gh(api_path(f"pulls/{args.pull_request}"))
        if pr["head"]["sha"] != args.head:
            raise ValueError("A newer PR head superseded this check")
        if is_source(pr):
            inspect_source(args.pull_request, args.head, full_sha(pr["base"]["sha"]), now)
        elif pr["head"]["ref"] == BRANCH and pr["head"]["repo"]["full_name"] == os.environ["GITHUB_REPOSITORY"]:
            git("fetch", "--quiet", "origin", args.head)
            verify_group(args.head, now)
        else:
            raise ValueError("Unexpected PR in the Dependabot age check")


if __name__ == "__main__":
    main()
