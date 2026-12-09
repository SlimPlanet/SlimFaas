"""Check release ages across all directories in a Dependabot security pull request."""
import argparse
from datetime import datetime, timedelta, timezone
from functools import cache
import json
import os
from pathlib import PurePosixPath
import re
import tomllib
from urllib.parse import quote
import xml.etree.ElementTree as ET

from release_lib import SHA, download, gh, run

AGE = timedelta(days=7)
UV_LOCK = "uv.lock"
PACKAGE_SYSTEMS = {"npm": "npm", "nuget": "nuget", "pip": "pypi", "pypi": "pypi"}


def timestamp(value):
    result = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if result.tzinfo is None:
        raise ValueError(f"Missing timezone in {value!r}")
    return result


@cache
def released_at(system, name, version):
    parts = [quote(s, safe="") for s in (name, version)]
    data = download(f"https://api.deps.dev/v3/systems/{system}/packages/{parts[0]}/versions/{parts[1]}")
    if not data or not (published := json.loads(data).get("publishedAt")):
        raise ValueError(f"No registry publication date for {system}/{name}@{version}")
    return timestamp(published)


def contents_at(revision, filename):
    return run("git", "show", f"{revision}:{filename}", capture=True)


def package_declarations(content):
    result = {}
    manifest = json.loads(content)
    for section in ("dependencies", "devDependencies", "optionalDependencies", "peerDependencies"):
        result.update(((section, k), v) for k, v in manifest.get(section, {}).items())
    return result


def file_packages(filename, content):
    if filename.endswith("Directory.Packages.props"):
        return {("nuget", item.attrib["Include"], item.attrib["Version"])
                for item in ET.fromstring(content).iter("PackageVersion")}
    return {("pypi", item["name"], item["version"]) for item in tomllib.loads(content)["package"]
            if "registry" in item["source"]}


@cache
def mcr_tags(repository):
    url = f"https://mcr.microsoft.com/api/v1/catalog/{repository}/tags?reg=mar"
    data = download(url)
    return {item["name"]: item for item in json.loads(data)} if data else {}


def image_date(image):
    ref, _, digest = image.partition("@")
    repository, tag_separator, tag = ref.rpartition(":")
    if not tag_separator or not re.fullmatch(r"[a-z0-9._-]+(?:/[a-z0-9_-][a-z0-9._-]*)*", repository) or not re.fullmatch(r"[\w.-]+", tag):
        raise ValueError(f"Unknown image tag: {image}")
    if repository.startswith("mcr.microsoft.com/"):
        item = mcr_tags(repository.removeprefix("mcr.microsoft.com/")).get(tag, {})
        modified, current_digest = item.get("lastModifiedDate"), item.get("digest")
    else:
        repository = repository.removeprefix("docker.io/")
        if "/" not in repository:
            repository = "library/" + repository
        if "." in repository.split("/")[0]:
            raise ValueError(f"Unsupported image registry: {image}")
        data = download(f"https://hub.docker.com/v2/repositories/{repository}/tags/{tag}")
        item = json.loads(data) if data else {}
        modified, current_digest = item.get("tag_last_pushed"), item.get("digest")
    if not modified or (digest and digest != current_digest):
        raise ValueError(f"No matching image publication for {image}")
    return timestamp(modified)


def actions_in(content):
    return set(re.findall(r"^\s*(?:-\s*)?uses:\s*[\x22\x27]?([\w.-]+/[\w./-]+)@([^\s\x22\x27#]+)"
                          r"[\x22\x27]?(?:[ \t]+#[ \t]*(\S+))?", content, re.M))


def action_date(action, sha, tag):
    repo = "/".join(action.split("/")[:2])
    if not SHA.fullmatch(sha) or not re.fullmatch(r"[\w.-]+", tag):
        raise ValueError(f"No pinned release tag on {action}@{sha}")
    path = f"repos/{repo}"
    if gh(f"{path}/commits/{tag}")["sha"] != sha:
        raise ValueError(f"{repo} tag {tag} does not match {sha}")
    release = gh(f"{path}/releases/tags/{tag}")
    if not release.get("published_at") or release["draft"]:
        raise ValueError(f"No published release for {action}@{sha}")
    return timestamp(release["published_at"])


def python_requirements(content):
    project = tomllib.loads(content)["project"]
    requirements = set(project.get("dependencies", []))
    for group in project.get("optional-dependencies", {}).values():
        requirements.update(group)
    return requirements


def python_manifest_dates(filename, before, after, head):
    lock = str(PurePosixPath(filename).with_name(UV_LOCK))
    versions = file_packages(UV_LOCK, contents_at(head, lock))
    for requirement in python_requirements(after) - python_requirements(before):
        name = re.match(r"[a-zA-Z0-9][a-zA-Z0-9_.-]*", requirement)[0]
        matches = [(package, version) for _, package, version in versions
                   if re.sub(r"[-_.]+", "-", package.lower()) == re.sub(r"[-_.]+", "-", name.lower())]
        if not matches:
            raise ValueError(f"No locked registry version for {requirement}")
        for package, version in matches:
            yield package, released_at("pypi", package, version)


def npm_manifest_dates(before, after):
    previous = package_declarations(before)
    for key, spec in package_declarations(after).items():
        if previous.get(key) != spec:
            name = key[1]
            yield name, released_at("npm", name, spec.lstrip("^~"))


def extra_evidence(filename, before, after, head):
    name = PurePosixPath(filename).name
    if name == "package.json":
        yield from npm_manifest_dates(before, after)
    elif name == "pyproject.toml":
        yield from python_manifest_dates(filename, before, after, head)
    elif name in {"Directory.Packages.props", UV_LOCK}:
        for system, package, version in file_packages(name, after) - file_packages(name, before):
            yield package, released_at(system, package, version)
    elif name.lower().startswith("dockerfile"):
        pattern = r"(?im)^FROM[ \t]+(?:--platform=\S+[ \t]+)?(\S+)"
        for image in set(re.findall(pattern, after)) - set(re.findall(pattern, before)):
            yield image, image_date(image)
    elif filename.startswith((".github/workflows/", ".github/actions/")):
        for action, sha, tag in actions_in(after) - actions_in(before):
            yield action, action_date(action, sha, tag)


def release_evidence(files, changes, parent, head):
    """Cover every changed manifest and lockfile, including transitive graph additions."""
    covered = set()
    inspect_files = set()
    for change in changes:
        if change["change_type"] != "added":
            continue
        filename = change["manifest"]
        system = PACKAGE_SYSTEMS.get(change["ecosystem"])
        if system is None:
            if change["ecosystem"] not in {"actions", "github-actions", "docker"}:
                raise ValueError(f"Unknown ecosystem for {filename}: {change['ecosystem']}")
            inspect_files.add(filename)
            continue
        name, version = change["name"], change["version"]
        yield f"{system}/{name}@{version}", released_at(system, name, version)
        covered.add(filename)
    for filename in sorted((files - covered) | inspect_files):
        extra = list(extra_evidence(filename, contents_at(parent, filename), contents_at(head, filename), head))
        if not extra:
            raise ValueError(f"No verifiable release data for {filename}")
        yield from extra


def require_age(evidence, now):
    newest = max(evidence, key=lambda item: item[1], default=None)
    if newest is None:
        raise ValueError("No verifiable dependency releases in the pull request")
    dependency, published = newest
    eligible = published + AGE
    if now < eligible:
        raise ValueError(f"{dependency} is eligible on {eligible.isoformat()}")


def dependency_changes(repository, parent, head):
    changes = []
    page = 1
    while True:
        path = f"repos/{repository}/dependency-graph/compare/{parent}...{head}?per_page=100&page={page}"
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


def check_pull_request(repository, base, head, now):
    if not SHA.fullmatch(base) or not SHA.fullmatch(head):
        raise ValueError("Both pull request revisions must be full commit SHAs")
    parent = run("git", "merge-base", base, head, capture=True)
    files = set(run("git", "diff", "--name-only", "--no-renames", parent, head, capture=True).splitlines())
    changes = dependency_changes(repository, parent, head)
    require_age(release_evidence(files, changes, parent, head), now)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", required=True)
    parser.add_argument("--head", required=True)
    args = parser.parse_args()
    check_pull_request(os.environ["GITHUB_REPOSITORY"], args.base, args.head, datetime.now(timezone.utc))
