#!/usr/bin/env python3
"""Coordinate a release from immutable, verified artifacts. No build commands live here."""
import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request

from release_lib import (NPM_PACKAGE, REPOSITORY, ROOT, SHA, TITLE, check_metadata, check_published_file, download,
                         emit, export_signature, gh, gh_items, make_inventory, next_version, python_version, run, sha256,
                         release_directory, verify_inventory, version_parts)

COSIGN_IMAGE_WITHOUT_SIGNATURE = 10
REGISTRY_INDEXING_TIMEOUT_SECONDS = 900
REGISTRY_INDEXING_RETRY_INTERVAL_SECONDS = 10
NPM_TAG_TIMEOUT_SECONDS = 120
NPM_TAG_RETRY_INTERVAL_SECONDS = 5
NPM_TAG_REQUEST_TIMEOUT_SECONDS = 10


def find_release(version):
    """Look up a pending or published tag. REST's by-tag endpoint excludes drafts."""
    version_parts(version)
    owner, name = REPOSITORY.split("/")
    query = """
        query($owner: String!, $name: String!, $tag: String!) {
          repository(owner: $owner, name: $name) {
            release(tagName: $tag) { databaseId isDraft }
          }
        }"""
    response = gh("graphql", "POST", {"query": query, "variables": {"owner": owner, "name": name, "tag": version}})
    return response["data"]["repository"]["release"]


def source_on_main(source_sha):
    if not SHA.fullmatch(source_sha):
        raise ValueError("A full source SHA is required")
    run("git", "merge-base", "--is-ancestor", source_sha, "origin/main")


def prepare(mode, tag):
    source_sha = os.environ["GITHUB_SHA"]
    if not SHA.fullmatch(source_sha):
        raise ValueError("Invalid workflow SHA")
    current = check_metadata()
    if mode != "validate":
        if os.environ.get("GITHUB_REPOSITORY") != REPOSITORY or os.environ.get("GITHUB_REF") != "refs/heads/main":
            raise ValueError("Publication is only allowed from this repository's main workflow")
        if os.environ.get("RELEASES_ENABLED") != "true":
            raise ValueError("Complete release setup, then set RELEASES_ENABLED=true")
        source_on_main(source_sha)
    if mode == "resume":
        channel = version_parts(tag)[3] or "stable"
        if channel == "dev":
            raise ValueError("Validation candidates cannot be published")
        # The protected resume job verifies the signed release against this tag and commit.
        source_sha = run("git", "rev-parse", "--verify", f"refs/tags/{tag}^{{commit}}", capture=True)
        source_on_main(source_sha)
        emit(version=tag, source_sha=source_sha, channel=channel, resume=True)
        return
    if mode == "stable":
        if tag != current or version_parts(tag)[3]:
            raise ValueError("Release Please tag does not match committed version metadata")
        version, channel = tag, "stable"
        check_tag(version, source_sha)
    elif mode in {"alpha", "beta"}:
        messages = run("git", "log", "--format=%B%x00", f"{current}..{source_sha}", capture=True).split("\0")
        base = next_version(current, [message.strip() for message in messages if message.strip()])
        version = f"{base}-{mode}.{os.environ['GITHUB_RUN_NUMBER']}"
        channel = mode
    else:
        version = f"{current}-dev.{os.environ['GITHUB_RUN_NUMBER']}"
        channel = "validate"
    emit(version=version, source_sha=source_sha, channel=channel, resume=False)


def check_tag(version, source_sha):
    actual = run("git", "rev-parse", f"refs/tags/{version}^{{commit}}", capture=True)
    if actual != source_sha:
        raise ValueError("Release tag does not point to the build source")


def remote_tag_commit(version):
    target = gh(f"repos/{REPOSITORY}/git/ref/tags/{version}")["object"]
    # Support historical annotated tags as well as lightweight release tags.
    for _ in range(10):
        if target["type"] == "commit":
            return target["sha"]
        if target["type"] != "tag":
            break
        target = gh(f"repos/{REPOSITORY}/git/tags/{target['sha']}")["object"]
    raise ValueError("Release tag does not resolve to a commit")


def check_remote_tag(version, source_sha):
    if remote_tag_commit(version) != source_sha:
        raise ValueError("Remote release tag does not match the signed source")


def stable_candidate(source_sha):
    """Only the tag's own main run may publish, including an already-created draft."""
    if not SHA.fullmatch(source_sha):
        raise ValueError("A full source SHA is required")
    version = check_metadata()
    release = find_release(version)
    # Release Please reads the live main branch. An earlier queued main run can
    # therefore create the draft for a later release-PR merge. That later run
    # must pick up the draft even when release_created is false on its own call.
    selected = release is not None and release["isDraft"] and remote_tag_commit(version) == source_sha
    emit(created=selected, tag=version if selected else "")


def check_ci(source_sha):
    """Require CI on the source and external checks on the reviewed PR head."""
    source_on_main(source_sha)
    checks = gh_items(f"repos/{REPOSITORY}/commits/{source_sha}/check-runs", "check_runs")
    required = next((check for check in sorted(checks, key=lambda x: x["id"], reverse=True)
                     if check["name"] == "CI / required" and check["app"]["slug"] == "github-actions"), None)
    if not required or required["conclusion"] != "success":
        raise ValueError("The source commit has no successful CI / required check")
    pulls = gh_items(f"repos/{REPOSITORY}/commits/{source_sha}/pulls")
    pulls = [pr for pr in pulls if pr.get("merged_at") and pr["base"]["ref"] == "main" and pr["merge_commit_sha"] == source_sha]
    if len(pulls) != 1:
        raise ValueError("Release source must be a reviewed PR merge on main")
    head = pulls[0]["head"]["sha"]
    checks = gh_items(f"repos/{REPOSITORY}/commits/{head}/check-runs", "check_runs")
    statuses = gh_items(f"repos/{REPOSITORY}/commits/{head}/status", "statuses")
    dco = next((check for check in sorted(checks, key=lambda x: x["id"], reverse=True)
                if check["name"] == "DCO" and check["app"]["slug"] == "dco"), None)
    if not dco or dco["conclusion"] != "success":
        raise ValueError("DCO has not passed on the merged PR")
    license_status = next((status for status in statuses if status["context"] == "License Compliance"), None)
    if not license_status or license_status["state"] != "success":
        raise ValueError("FOSSA License Compliance has not passed on the merged PR")


def verify(directory, version, source_sha, validation=False):
    manifest = verify_inventory(directory, version, source_sha, allow_validate=validation)
    ref = os.environ.get("GITHUB_REF", "refs/heads/main") if validation else "refs/heads/main"
    identity = rf"https://github\.com/SlimPlanet/SlimFaas/\.github/workflows/(main|release)\.yml@{re.escape(ref)}"
    run("cosign", "verify-blob", "--bundle", directory / "SHA256SUMS.sigstore.json",
        "--certificate-identity-regexp", identity, "--certificate-oidc-issuer", "https://token.actions.githubusercontent.com",
        directory / "SHA256SUMS")
    run("gh", "attestation", "verify", directory / "SHA256SUMS", "--bundle", directory / "provenance.sigstore.jsonl",
        "--repo", REPOSITORY, "--signer-workflow", f"{REPOSITORY}/.github/workflows/release.yml",
        "--source-digest", source_sha, "--source-ref", ref, "--deny-self-hosted-runners")
    return manifest


def save_draft(directory, version, source_sha):
    """Never overwrite an asset. A rerun must match the bytes already staged."""
    source_on_main(source_sha)
    refs = gh(f"repos/{REPOSITORY}/git/matching-refs/tags/{version}")
    matching = [ref for ref in refs if ref["ref"] == "refs/tags/" + version]
    if matching:
        run("git", "fetch", "origin", "tag", version)
        check_tag(version, source_sha)
    else:
        gh(f"repos/{REPOSITORY}/git/refs", "POST", {"ref": "refs/tags/" + version, "sha": source_sha})
    endpoint = f"repos/{REPOSITORY}/releases"
    release = find_release(version)
    if release is None:
        metadata = gh(endpoint, "POST", {
            "tag_name": version, "target_commitish": source_sha, "draft": True,
            "name": f"SlimFaas {version}",
            "body": f"Preview built from {source_sha}. See release.json for artifacts and provenance.",
        })
    else:
        metadata = gh(f"{endpoint}/{release['databaseId']}")
    if not metadata["draft"]:
        raise ValueError("Cannot change a published release; use resume to verify its completion")
    existing = {asset["name"] for asset in metadata["assets"]}
    with tempfile.TemporaryDirectory() as temporary:
        for path in sorted(directory.iterdir()):
            if path.name in existing:
                run("gh", "release", "download", version, "--repo", REPOSITORY, "--pattern", path.name, "--dir", temporary)
                if sha256(path) != sha256(Path(temporary) / path.name):
                    raise ValueError(f"Draft asset collision: {path.name}. Resume with the original candidate.")
            else:
                run("gh", "release", "upload", version, path, "--repo", REPOSITORY)


def npm_package_available(path, version):
    encoded = urllib.parse.quote(NPM_PACKAGE, safe="")
    npm_data = download(f"https://registry.npmjs.org/{encoded}/{version}")
    if npm_data is None:
        return False
    url = json.loads(npm_data)["dist"]["tarball"]
    if urllib.parse.urlparse(url).hostname != "registry.npmjs.org":
        raise ValueError("Unexpected npm tarball host")
    return check_published_file(path, download(url))


def missing_python_files(directory, py):
    pypi_data = download(f"https://pypi.org/pypi/slimfaas-client/{py}/json")
    existing = {} if pypi_data is None else {
        entry["filename"]: entry["digests"]["sha256"] for entry in json.loads(pypi_data)["urls"]
    }
    missing_python = []
    expected_python = [f"slimfaas_client-{py}-py3-none-any.whl", f"slimfaas_client-{py}.tar.gz"]
    if set(existing) - set(expected_python):
        raise ValueError("Unexpected files already published for this Python version")
    for name in expected_python:
        if name in existing:
            if existing[name] != sha256(directory / name):
                raise ValueError(f"PyPI version collision: {name}")
        else:
            missing_python.append(name)
    return missing_python


def registry_files(directory, version, registries=("npm", "NuGet", "PyPI")):
    """Verify visible files and return missing filenames by registry."""
    missing = {}
    if "npm" in registries:
        name = f"slimfaas-planet-saver-{version}.tgz"
        if not npm_package_available(directory / name, version):
            missing["npm"] = [name]
    if "NuGet" in registries:
        name = f"SlimFaasClient.{version}.nupkg"
        url = f"https://api.nuget.org/v3-flatcontainer/slimfaasclient/{version}/slimfaasclient.{version}.nupkg"
        if not check_published_file(directory / name, download(url), nuget=True):
            missing["NuGet"] = [name]
    if "PyPI" in registries:
        files = missing_python_files(directory, python_version(version))
        if files:
            missing["PyPI"] = files
    return missing


def wait_for_registry_indexing(directory, version):
    packages = {
        "npm": f"{NPM_PACKAGE}@{version}",
        "NuGet": f"SlimFaasClient@{version}",
        "PyPI": f"slimfaas-client@{python_version(version)}",
    }
    start = time.monotonic()
    deadline = start + REGISTRY_INDEXING_TIMEOUT_SECONDS
    pending = registry_files(directory, version)
    while pending:
        now = time.monotonic()
        details = ", ".join(f"{registry} {packages[registry]} ({', '.join(files)})"
                            for registry, files in pending.items())
        if now >= deadline:
            raise ValueError(f"Registry indexing timed out after {now - start:.0f}s. Still missing: {details}")
        delay = min(REGISTRY_INDEXING_RETRY_INTERVAL_SECONDS, deadline - now)
        print(f"Waiting for registry indexing ({now - start:.0f}s / {REGISTRY_INDEXING_TIMEOUT_SECONDS}s). "
              f"Pending: {details}. Next verification in {delay:.1f}s.", flush=True)
        time.sleep(delay)
        pending = registry_files(directory, version, pending.keys())


def image_digest(reference):
    result = subprocess.run(["regctl", "image", "digest", "--", reference], text=True, capture_output=True, check=False)
    if result.returncode == 0:
        return result.stdout.strip()
    # Authentication failures and transient errors must never be treated as absence.
    if "manifest unknown" in result.stderr.lower() or "not found" in result.stderr.lower() and "404" in result.stderr:
        return None
    raise RuntimeError(result.stderr)


def check_images(manifest):
    existing_images = {}
    for image in manifest["images"]:
        reference = f"{image['name']}:{manifest['version']}"
        existing = image_digest(reference)
        if existing is not None and existing != image["digest"]:
            raise ValueError(f"Registry image collision: {reference}")
        existing_images[reference] = existing
    return existing_images


def verify_image_signature(image):
    reference = f"{image['name']}@{image['digest']}"
    retry_delay_seconds = 10
    # Docker Hub can take time to expose the signature through the OCI referrers API.
    for retries_left in range(6, -1, -1):
        try:
            run("cosign", "verify", "--certificate-identity-regexp",
                r"https://github\.com/SlimPlanet/SlimFaas/\.github/workflows/(main|release)\.yml@refs/heads/main",
                "--certificate-oidc-issuer", "https://token.actions.githubusercontent.com", reference)
            return
        except subprocess.CalledProcessError as error:
            if error.returncode != COSIGN_IMAGE_WITHOUT_SIGNATURE or retries_left == 0:
                raise
            print(f"Cosign found no signature for {reference}. Retrying in {retry_delay_seconds} seconds.", flush=True)
            time.sleep(retry_delay_seconds)


def publish_images(directory, manifest):
    existing_images = check_images(manifest)
    for image in manifest["images"]:
        reference = f"{image['name']}:{manifest['version']}"
        existing = existing_images[reference]
        if existing is None:
            run("regctl", "image", "import", reference, directory / image["file"])
        if image_digest(reference) != image["digest"]:
            raise ValueError(f"Published OCI digest mismatch: {reference}")
        immutable = f"{image['name']}@{image['digest']}"
        run("cosign", "sign", "--yes", immutable)
        verify_image_signature(image)


def parse_npm_dist_tags(output):
    """npm 12 wraps the single package's dist-tags object in an array."""
    try:
        tags = json.loads(output)
    except json.JSONDecodeError as error:
        raise ValueError("Invalid npm dist-tags JSON") from error
    if isinstance(tags, list):
        if len(tags) != 1:
            raise ValueError("Expected exactly one npm dist-tags result")
        tags = tags[0]
    if not isinstance(tags, dict) or not all(isinstance(value, str) for value in tags.values()):
        raise ValueError("Expected an npm dist-tags object with string versions")
    return tags


def wait_for_npm_dist_tag(destination, version):
    """Poll the public endpoint used by npm dist-tag ls without repeating the write."""
    package = urllib.parse.quote(NPM_PACKAGE, safe="@")
    url = f"https://registry.npmjs.org/-/package/{package}/dist-tags"
    expected = f"{NPM_PACKAGE}@{destination} to point to {version}"
    start = time.monotonic()
    deadline = start + NPM_TAG_TIMEOUT_SECONDS
    observation = "no response"
    while (remaining := deadline - time.monotonic()) > 0:
        try:
            with urllib.request.urlopen(url, timeout=min(NPM_TAG_REQUEST_TIMEOUT_SECONDS, remaining)) as response:
                tags = parse_npm_dist_tags(response.read())
            actual = tags.get(destination)
            if actual == version:
                if time.monotonic() <= deadline:
                    return
                observation = "matching response arrived after the deadline"
                break
            observation = "tag missing" if actual is None else f"observed {actual!r}"
        except urllib.error.HTTPError as error:
            if error.code not in (408, 429, 500, 502, 503, 504):
                raise
            error.close()
            observation = f"HTTP {error.code}"
        except urllib.error.URLError as error:
            if not isinstance(error.reason, TimeoutError):
                raise
            observation = "connection timed out"
        except TimeoutError:
            observation = "read timed out"

        now = time.monotonic()
        # Reserve one second for a final read instead of sleeping through the deadline.
        delay = min(NPM_TAG_RETRY_INTERVAL_SECONDS, deadline - now - 1)
        if delay <= 0:
            break
        print(f"Waiting for {expected} ({now - start:.1f}s / {NPM_TAG_TIMEOUT_SECONDS}s), "
              f"{observation}. Next check in {delay:.1f}s.", flush=True)
        time.sleep(delay)
    raise ValueError(f"npm dist-tag verification timed out ({NPM_TAG_TIMEOUT_SECONDS}s limit). "
                     f"Expected {expected}, {observation}.")


def finalize(directory, manifest):
    wait_for_registry_indexing(directory, manifest["version"])
    for image in manifest["images"]:
        if image_digest(f"{image['name']}:{manifest['version']}") != image["digest"]:
            raise ValueError("Published image does not match the release manifest")
        verify_image_signature(image)
    check_remote_tag(manifest["version"], manifest["source_sha"])
    release = find_release(manifest["version"])
    if release is None:
        raise ValueError("The staged GitHub release is missing")
    channel = manifest["channel"]
    destination = "latest" if channel == "stable" else channel
    if channel == "stable":
        latest = gh(f"repos/{REPOSITORY}/releases/latest")
        if version_parts(latest["tag_name"].removeprefix("v"))[:3] > version_parts(manifest["version"])[:3]:
            raise ValueError("Refusing to move latest backwards; this release has been superseded")
    # npm >=11.21 supports OIDC for dist-tag operations as well as publish.
    run("npm", "dist-tag", "add", f"{NPM_PACKAGE}@{manifest['version']}", destination)
    wait_for_npm_dist_tag(destination, manifest["version"])
    for image in manifest["images"]:
        run("regctl", "image", "copy", f"{image['name']}@{image['digest']}", f"{image['name']}:{destination}")
        if image_digest(f"{image['name']}:{destination}") != image["digest"]:
            raise ValueError("Image channel promotion failed")
    if release["isDraft"]:
        run("gh", "release", "edit", manifest["version"], "--repo", REPOSITORY, "--draft=false",
            f"--prerelease={'false' if channel == 'stable' else 'true'}", f"--latest={'true' if channel == 'stable' else 'false'}")


def resume_run(manifest):
    # Rerun the original jobs so OIDC provenance still names the original source SHA.
    # A new workflow checking out an old commit would have a different OIDC source digest.
    run_id = str(manifest["run_id"])
    if not run_id.isdigit():
        raise ValueError("Invalid producer run ID")
    original = gh(f"repos/{REPOSITORY}/actions/runs/{run_id}")
    if original["head_sha"] != manifest["source_sha"] or original["head_repository"]["full_name"] != REPOSITORY:
        raise ValueError("Original workflow does not match the signed release source")
    if original["path"] not in {".github/workflows/main.yml", ".github/workflows/release.yml"}:
        raise ValueError("Unexpected producer workflow")
    if original["status"] != "completed":
        raise ValueError("Original release is still running")
    if original["conclusion"] == "success":
        print("Original release run already succeeded; no jobs rerun.")
        return
    run("gh", "api", "--method", "POST", f"repos/{REPOSITORY}/actions/runs/{run_id}/rerun-failed-jobs")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("prepare", "inventory", "export-signature", "verify", "save-draft", "check-ci",
                                           "registry-status", "publish-images", "finalize", "resume-run", "check-title", "stable-candidate"))
    parser.add_argument("--mode", choices=("stable", "validate", "alpha", "beta", "resume"), default="validate")
    parser.add_argument("--tag", default="")
    parser.add_argument("--version", default=os.environ.get("RELEASE_VERSION"))
    parser.add_argument("--sha", default=os.environ.get("RELEASE_SHA"))
    parser.add_argument("--channel", default=os.environ.get("RELEASE_CHANNEL"))
    parser.add_argument("--directory", type=release_directory, default=ROOT / "artifacts/release")
    args = parser.parse_args()
    if args.command == "prepare":
        prepare(args.mode, args.tag)
    elif args.command == "stable-candidate":
        stable_candidate(os.environ["GITHUB_SHA"])
    elif args.command == "check-title":
        check_metadata()
        event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text())
        if "pull_request" in event:
            pr = event["pull_request"]
            if not TITLE.fullmatch(pr["title"]):
                raise ValueError("PR title must be a Conventional Commit, e.g. fix(ci): validate releases")
            if re.search(r"(?im)^Release-As:", pr.get("body") or ""):
                raise ValueError("Release-As overrides are unsupported")
    elif args.command == "check-ci":
        check_ci(args.sha)
    elif args.command == "inventory":
        make_inventory(args.directory, args.version, args.sha, args.channel)
    elif args.command == "export-signature":
        export_signature(args.directory)
    else:
        manifest = verify(args.directory, args.version, args.sha, validation=args.command == "verify" and args.channel == "validate")
        if args.command == "save-draft":
            save_draft(args.directory, args.version, args.sha)
        elif args.command == "registry-status":
            missing = registry_files(args.directory, manifest["version"])
            pending = ROOT / "artifacts/pypi-pending"
            pending.mkdir(parents=True, exist_ok=True)
            for name in missing.get("PyPI", []):
                shutil.copy2(args.directory / name, pending / name)
            emit(npm_exists="npm" not in missing, nuget_exists="NuGet" not in missing, pypi_pending="PyPI" in missing)
        elif args.command == "publish-images":
            publish_images(args.directory, manifest)
        elif args.command == "finalize":
            finalize(args.directory, manifest)
        elif args.command == "resume-run":
            resume_run(manifest)


if __name__ == "__main__":
    main()
