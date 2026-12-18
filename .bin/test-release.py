#!/usr/bin/env python3
"""Release failure injection tests. No credentials, network, or registries required."""
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import re
import subprocess
import tarfile
import tempfile
import unittest
from unittest.mock import call, patch
import urllib.error
import zipfile

import release_lib as lib

spec = importlib.util.spec_from_file_location("release", Path(__file__).with_name("release.py"))
release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release)
SOURCE = "a" * 40
VERSION = "0.85.0-alpha.42"
PRODUCTS = {"native": [{"product": "SlimFaas", "rid": "linux-x64"}],
            "images": [{"name": "slimfaas", "platforms": "linux/amd64,linux/arm64"}]}


def zip_bytes(entries):
    output = io.BytesIO()
    with zipfile.ZipFile(output, "w") as archive:
        for name, value in entries.items():
            archive.writestr(name, value)
    return output.getvalue()


def image_fixture(path, source=SOURCE, architectures=("amd64", "arm64", "unknown"), empty_attestations=False):
    blobs = {}

    def descriptor(value):
        data = json.dumps(value).encode()
        digest = hashlib.sha256(data).hexdigest()
        blobs["blobs/sha256/" + digest] = data
        return {"digest": "sha256:" + digest, "size": len(data)}

    children = []
    for arch in architectures:
        config_value = {"os": "unknown" if arch == "unknown" else "linux", "architecture": arch,
                             "config": {"Labels": {"org.opencontainers.image.revision": source,
                                                   "org.opencontainers.image.version": VERSION}}}
        empty = arch == "unknown" and empty_attestations
        config = descriptor({} if empty else config_value)
        child = {"schemaVersion": 2, "config": config, "layers": []}
        if empty:
            child["artifactType"] = "application/vnd.docker.attestation.manifest.v1+json"
        children.append(descriptor(child))
    root = descriptor({"schemaVersion": 2, "manifests": children})
    blobs["index.json"] = json.dumps({"schemaVersion": 2, "manifests": [root]}).encode()
    with tarfile.open(path, "w") as archive:
        for name, data in blobs.items():
            item = tarfile.TarInfo(name)
            item.size = len(data)
            archive.addfile(item, io.BytesIO(data))


class Versions(unittest.TestCase):
    def test_dependabot_security_updates_have_valid_titles_and_no_cooldown(self):
        config = re.sub(r"#.*", "", (lib.ROOT / ".github/dependabot.yml").read_text())
        self.assertNotRegex(config, r"\bcooldown:")
        prefixes = re.findall(r"""\bprefix:\s*["']?([^\s"',}]+)""", config)
        self.assertTrue(prefixes)
        self.assertEqual(len(prefixes), config.count("package-ecosystem:"))
        self.assertNotRegex(config, r"""\binclude:\s*["']?scope\b""", "Dependabot would append a second scope")
        for prefix in prefixes:
            with self.subTest(prefix=prefix):
                self.assertIsNotNone(lib.TITLE.fullmatch(f"{prefix}: bump the security group"))

    def test_dependabot_site_title_requires_one_scope(self):
        self.assertIsNotNone(lib.TITLE.fullmatch("deps(pnpm:site): bump minimatch"))
        self.assertIsNone(lib.TITLE.fullmatch("deps(pnpm:site)(deps): bump minimatch"))

    def test_conventional_commits_and_breaking_changes(self):
        for commits, expected in [(["fix: correct routing"], "0.84.17"),
                                  (["feat(api): stream"], "0.85.0"),
                                  (["fix!: remove old API"], "1.0.0"),
                                  (["feat: new API\n\nBREAKING CHANGE: removed v1"], "1.0.0")]:
            with self.subTest(commits=commits):
                self.assertEqual(lib.next_version("0.84.16", commits), expected)

    def test_free_text_cannot_select_a_channel_or_bump(self):
        self.assertEqual(lib.next_version("0.84.16", ["docs: explain release alpha beta"]), "0.84.17")
        with self.assertRaisesRegex(ValueError, "Release-As"):
            lib.next_version("0.84.16", ["docs: notes\nRelease-As: 10.0.0"])

    def test_pep440(self):
        for version, expected in [(VERSION, "0.85.0a42"), ("1.0.0-beta.7", "1.0.0b7"),
                                  ("1.0.0-dev.1", "1.0.0.dev1"), ("1.0.0", "1.0.0")]:
            self.assertEqual(lib.python_version(version), expected)

    def test_reject_aliases_and_shell_paths(self):
        for version in ["v0.84.16", "../0.84.16", "0.84.016", "1.0.0-alpha", "1.0.0+sha", "1.0.0\n"]:
            with self.subTest(version=version), self.assertRaises(ValueError):
                lib.version_parts(version)

    def test_cli_output_directory_cannot_escape_artifacts(self):
        for path in (lib.ROOT, lib.ROOT / "artifacts/../.github", Path(tempfile.gettempdir())):
            with self.subTest(path=path), self.assertRaisesRegex(ValueError, "outside"):
                lib.release_directory(path)
        self.assertEqual(lib.release_directory(lib.ROOT / "artifacts/release"),
                         (lib.ROOT / "artifacts/release").resolve())


class Inventory(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.directory = Path(self.temporary.name).resolve()
        self.catalog = patch.object(lib, "products", return_value=PRODUCTS)
        self.catalog.start()
        self.addCleanup(self.catalog.stop)
        for name in lib.payload_names(VERSION):
            (self.directory / name).write_bytes(b"built and tested artifact")
            for sbom in lib.sbom_names(name):
                (self.directory / sbom).write_text('{"test": true}')
        image_fixture(self.directory / "slimfaas.oci.tar")
        self.manifest = lib.make_inventory(self.directory, VERSION, SOURCE, "alpha")
        self.bundle = self.directory / "SHA256SUMS.sigstore.json"
        self.detached = self.directory / "SHA256SUMS.sig"
        lib.write_json(self.bundle, {"messageSignature": {"signature": "c2lnbmF0dXJl"}})
        lib.export_signature(self.directory)

    def test_complete_candidate(self):
        self.assertEqual(self.detached.read_bytes(), b"c2lnbmF0dXJl\n")
        self.assertEqual(self.manifest["detached_signature"], self.detached.name)
        self.assertNotIn(self.detached.name, (self.directory / "SHA256SUMS").read_text())
        self.assertEqual(lib.verify_inventory(self.directory, VERSION, SOURCE), self.manifest)

    def test_detached_signature_must_match_the_bundle(self):
        self.detached.write_bytes(b"b3RoZXI=\n")
        with self.assertRaisesRegex(ValueError, "SHA256SUMS.sig"):
            lib.verify_inventory(self.directory, VERSION, SOURCE)
        self.detached.unlink()
        with self.assertRaisesRegex(ValueError, "SHA256SUMS.sig"):
            lib.verify_inventory(self.directory, VERSION, SOURCE)

    def test_export_rejects_missing_empty_or_invalid_signatures(self):
        self.detached.unlink()
        for message in (None, {}, {"signature": ""}, {"signature": "not base64!"}):
            with self.subTest(message=message):
                lib.write_json(self.bundle, {"messageSignature": message})
                with self.assertRaises(ValueError):
                    lib.export_signature(self.directory)
                self.assertFalse(self.detached.exists())

    def test_detached_signature_cannot_be_a_symlink(self):
        self.detached.unlink()
        self.detached.symlink_to(self.bundle)
        with self.assertRaisesRegex(ValueError, "symlink"):
            lib.export_signature(self.directory)
        with self.assertRaisesRegex(ValueError, "symlink"):
            lib.verify_inventory(self.directory, VERSION, SOURCE)

    def test_legacy_manifest_verifies_without_a_detached_signature(self):
        self.manifest.pop("detached_signature")
        metadata = self.directory / "release.json"
        sums = self.directory / "SHA256SUMS"
        original = lib.sha256(metadata)
        lib.write_json(metadata, self.manifest)
        sums.write_text(sums.read_text().replace(original, lib.sha256(metadata)))
        with self.assertRaisesRegex(ValueError, "Unexpected detached signature"):
            lib.verify_inventory(self.directory, VERSION, SOURCE)
        self.detached.unlink()
        with patch.object(release, "run") as command:
            self.assertEqual(release.verify(self.directory, VERSION, SOURCE), self.manifest)
        self.assertEqual([c.args[:2] for c in command.call_args_list], [("cosign", "verify-blob"), ("gh", "attestation")])

    def test_validation_candidate_requires_explicit_permission(self):
        manifest = lib.make_inventory(self.directory, VERSION, SOURCE, "validate")
        with self.assertRaisesRegex(ValueError, "channel mismatch"):
            lib.verify_inventory(self.directory, VERSION, SOURCE)
        self.assertEqual(lib.verify_inventory(self.directory, VERSION, SOURCE, allow_validate=True), manifest)

    def test_rejects_mismatched_image_metadata_before_using_it(self):
        replacements = (("name", "axaguildev/other", "image set"),
                        ("file", "other.oci.tar", "image filename"),
                        ("digest", "sha256:" + "b" * 64, "OCI digest"))
        for field, replacement, error in replacements:
            with self.subTest(field=field):
                original = self.manifest["images"][0]
                manifest = {**self.manifest, "images": [{**original, field: replacement}]}
                metadata = self.directory / "release.json"
                lib.write_json(metadata, manifest)
                sums = {item["name"]: item["sha256"] for item in manifest["files"]}
                sums[metadata.name] = lib.sha256(metadata)
                (self.directory / "SHA256SUMS").write_text(
                    "".join(f"{digest}  {name}\n" for name, digest in sorted(sums.items())))
                with patch.object(lib, "oci_identity", wraps=lib.oci_identity) as identity:
                    with self.assertRaisesRegex(ValueError, error):
                        lib.verify_inventory(self.directory, VERSION, SOURCE)
                    if field == "digest":
                        identity.assert_called_once_with(self.directory / original["file"])
                    else:
                        identity.assert_not_called()

    def test_missing_or_corrupt_artifact_is_fatal(self):
        path = self.directory / "SlimFaas-linux-x64.zip"
        path.write_bytes(b"tampered")
        with self.assertRaisesRegex(ValueError, "checksum"):
            lib.verify_inventory(self.directory, VERSION, SOURCE)
        path.unlink()
        with self.assertRaisesRegex(ValueError, "checksum"):
            lib.verify_inventory(self.directory, VERSION, SOURCE)

    def test_corrupt_index_and_wrong_source_are_fatal(self):
        with self.assertRaisesRegex(ValueError, "source SHA"):
            lib.verify_inventory(self.directory, VERSION, "b" * 40)
        (self.directory / "SHA256SUMS").write_text("")
        with self.assertRaisesRegex(ValueError, "Checksum index"):
            lib.verify_inventory(self.directory, VERSION, SOURCE)

    def test_duplicated_manifest_entry_is_fatal(self):
        self.manifest["files"].append(self.manifest["files"][0])
        lib.write_json(self.directory / "release.json", self.manifest)
        with self.assertRaisesRegex(ValueError, "duplicated"):
            lib.verify_inventory(self.directory, VERSION, SOURCE)

    def test_unlisted_files_and_absent_sbom_are_fatal(self):
        extra = self.directory / "unexpected.exe"
        extra.touch()
        with self.assertRaisesRegex(ValueError, "Unlisted"):
            lib.verify_inventory(self.directory, VERSION, SOURCE)
        extra.unlink()
        next(self.directory.glob("*.sbom.spdx.json")).unlink()
        with self.assertRaisesRegex(ValueError, "Missing SBOM"):
            lib.make_inventory(self.directory, VERSION, SOURCE, "alpha")

    def test_wrong_image_source_is_fatal(self):
        image_fixture(self.directory / "slimfaas.oci.tar", source="b" * 40)
        with self.assertRaisesRegex(ValueError, "OCI source/version"):
            lib.make_inventory(self.directory, VERSION, SOURCE, "alpha")

    def test_identity_failure_prevents_any_publication(self):
        failure = subprocess.CalledProcessError(1, "cosign")
        with patch.object(release, "run", side_effect=failure) as command:
            with self.assertRaises(subprocess.CalledProcessError):
                release.verify(self.directory, VERSION, SOURCE)
            self.assertEqual(command.call_count, 1)
            self.assertIn("--certificate-oidc-issuer", command.call_args.args)

    def test_provenance_requires_exact_source_and_workflow(self):
        with patch.object(release, "run") as command:
            release.verify(self.directory, VERSION, SOURCE)
        invocation = command.call_args.args
        self.assertIn(SOURCE, invocation)
        self.assertIn("--signer-workflow", invocation)
        self.assertIn("--deny-self-hosted-runners", invocation)


class WorkflowConcurrency(unittest.TestCase):
    def test_only_pull_requests_can_replace_queued_and_running_builds(self):
        # actionlint does not yet validate concurrency.queue. Guard the two
        # workflows that share the release group against dropping a release.
        workflows = lib.ROOT / ".github/workflows"
        main = (workflows / "main.yml").read_text(encoding="utf-8").splitlines()
        release = (workflows / "release.yml").read_text(encoding="utf-8").splitlines()
        reliability = (workflows / "slimdata-local-chaos.yml").read_text(encoding="utf-8").splitlines()
        for workflow in (main, release):
            self.assertTrue(any(line.startswith("  group:") and "'slimfaas-release'" in line for line in workflow))
        self.assertIn("  queue: max", release)
        self.assertIn("  cancel-in-progress: false", release)
        self.assertIn("  queue: ${{ github.event_name == 'pull_request' && 'single' || 'max' }}", main)
        for workflow in (main, reliability):
            self.assertIn("  cancel-in-progress: ${{ github.event_name == 'pull_request' }}", workflow)
            self.assertTrue(any(line.startswith("  group:") and "github.event.pull_request.number" in line
                                for line in workflow))


class ReleaseCi(unittest.TestCase):
    def setUp(self):
        head = "b" * 40
        commits = f"repos/{lib.REPOSITORY}/commits"
        checks = [{"id": i, "name": f"build {i}"} for i in range(175)]
        self.required = {"id": 1000, "name": "CI / required", "app": {"slug": "github-actions"}, "conclusion": "success"}
        self.dco = {"id": 1, "name": "DCO", "app": {"slug": "dco"}, "conclusion": "success"}
        self.fossa = {"context": "License Compliance", "state": "success"}
        pull = {"merged_at": "2026-12-09", "base": {"ref": "main"}, "merge_commit_sha": SOURCE, "head": {"sha": head}}
        self.source_checks = [{"check_runs": checks[:100]}, {"check_runs": checks[100:] + [self.required]}]
        pages = {
            f"{commits}/{SOURCE}/check-runs": self.source_checks,
            f"{commits}/{SOURCE}/pulls": [[{"merged_at": None}], [pull]],
            f"{commits}/{head}/check-runs": [{"check_runs": checks[:100]}, {"check_runs": [self.dco]}],
            f"{commits}/{head}/status": [{"statuses": [{"context": "lint"}]}, {"statuses": [self.fossa]}],
        }

        def gh_api(*args, **kwargs):
            endpoint = args[-1].split("?")[0]
            response = pages[endpoint]
            if "--paginate" in args:
                self.assertIn("--slurp", args)
                return json.dumps(response)
            return json.dumps(response[0])

        self.enterContext(patch.object(lib, "run", side_effect=gh_api))
        self.enterContext(patch.object(release, "source_on_main"))

    def test_accepts_required_checks_on_later_pages(self):
        release.check_ci(SOURCE)

    def test_newest_trusted_check_must_succeed_across_pages(self):
        first_page = self.source_checks[0]["check_runs"]
        first_page[0] = dict(self.required, id=999)
        first_page[1] = dict(self.required, id=1001, app={"slug": "other-app"})
        self.required["conclusion"] = "failure"
        with self.assertRaisesRegex(ValueError, "CI / required"):
            release.check_ci(SOURCE)

    def test_requires_trusted_dco_and_successful_license_status_on_the_pr_head(self):
        self.dco["app"] = {"slug": "other-app"}
        with self.assertRaisesRegex(ValueError, "DCO"):
            release.check_ci(SOURCE)
        self.dco["app"] = {"slug": "dco"}
        self.fossa["state"] = "pending"
        with self.assertRaisesRegex(ValueError, "FOSSA"):
            release.check_ci(SOURCE)


class RegistryIndexing(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.directory = self.root / "artifacts/release"
        self.directory.mkdir(parents=True)
        self.npm = f"https://registry.npmjs.org/%40axa-fr%2Fslimfaas-planet-saver/{VERSION}"
        self.tarball = "https://registry.npmjs.org/package.tgz"
        self.nuget = f"https://api.nuget.org/v3-flatcontainer/slimfaasclient/{VERSION}/slimfaasclient.{VERSION}.nupkg"
        self.pypi = "https://pypi.org/pypi/slimfaas-client/0.85.0a42/json"
        self.wheel = "slimfaas_client-0.85.0a42-py3-none-any.whl"
        self.sdist = "slimfaas_client-0.85.0a42.tar.gz"
        package = zip_bytes({"lib/client.dll": b"client"})
        (self.directory / f"SlimFaasClient.{VERSION}.nupkg").write_bytes(package)
        (self.directory / f"slimfaas-planet-saver-{VERSION}.tgz").write_bytes(b"npm")
        for name in (self.wheel, self.sdist):
            (self.directory / name).write_bytes(name.encode())
        self.responses = {
            self.npm: json.dumps({"dist": {"tarball": self.tarball}}),
            self.tarball: b"npm",
            self.nuget: package,
            self.pypi: self.python_metadata(self.wheel, self.sdist),
        }
        self.download = self.enterContext(patch.object(release, "download", side_effect=self.responses.__getitem__))
        self.elapsed = 0
        self.clock = self.enterContext(patch.object(release, "time"))
        self.clock.monotonic.side_effect = lambda: 1000 + self.elapsed
        self.clock.sleep.side_effect = self.advance
        self.output = self.enterContext(patch("sys.stdout", new_callable=io.StringIO))
        self.command = self.enterContext(patch.object(release, "run"))

    def python_metadata(self, *files):
        return json.dumps({"urls": [{"filename": name, "digests": {"sha256": lib.sha256(self.directory / name)}}
                                    for name in files]})

    def advance(self, seconds):
        self.assertGreater(seconds, 0)
        self.elapsed += seconds
        self.assertLessEqual(self.elapsed, 900)

    def test_all_registries_available_immediately(self):
        release.wait_for_registry_indexing(self.directory, VERSION)
        self.clock.sleep.assert_not_called()
        self.assertEqual(self.download.call_count, 4)
        self.command.assert_not_called()

    def test_registry_status_only_stages_missing_python_files_without_waiting(self):
        self.responses[self.nuget] = None
        self.responses[self.pypi] = self.python_metadata(self.wheel)
        with patch.object(release, "ROOT", self.root), patch("sys.argv", ["release.py", "registry-status"]), \
                patch.object(release, "verify", return_value={"version": VERSION}), patch.object(release, "emit") as emit:
            release.main()
        emit.assert_called_once_with(npm_exists=True, nuget_exists=False, pypi_pending=True)
        pending = self.root / "artifacts/pypi-pending"
        self.assertEqual(list(pending.iterdir()), [pending / self.sdist])
        self.assertEqual((pending / self.sdist).read_bytes(), self.sdist.encode())
        self.clock.sleep.assert_not_called()

    def check_nuget_delay(self, visible_at, expected_wait):
        def download(url):
            if url == self.nuget and self.elapsed < visible_at:
                return None
            return self.responses[url]

        self.download.side_effect = download
        release.wait_for_registry_indexing(self.directory, VERSION)
        retries = expected_wait // 10
        self.assertEqual(self.clock.sleep.call_args_list, [call(10)] * retries)
        self.assertEqual(self.download.call_args_list, [
            call(self.npm), call(self.tarball), call(self.nuget), call(self.pypi),
        ] + [call(self.nuget)] * retries)
        self.assertIn(f"Pending: NuGet SlimFaasClient@{VERSION}", self.output.getvalue())
        self.assertIn("320s / 900s", self.output.getvalue())
        self.command.assert_not_called()

    def test_only_missing_registry_is_polled_for_nine_minutes(self):
        self.check_nuget_delay(540, 540)

    def test_package_indexed_just_before_deadline_is_accepted_on_final_check(self):
        self.check_nuget_delay(899, 900)

    def test_timeout_lists_all_missing_files_and_prevents_promotion(self):
        self.responses[self.tarball] = None
        self.responses[self.nuget] = None
        self.responses[self.pypi] = self.python_metadata(self.wheel)
        with self.assertRaisesRegex(ValueError, "timed out after 900s") as error:
            release.finalize(self.directory, {"version": VERSION, "images": []})
        for expected in (f"npm {lib.NPM_PACKAGE}@{VERSION}", f"NuGet SlimFaasClient@{VERSION}",
                         "PyPI slimfaas-client@0.85.0a42", self.sdist):
            self.assertIn(expected, str(error.exception))
        self.assertNotIn(self.wheel, str(error.exception))
        self.assertEqual(self.download.call_args_list.count(call(self.nuget)), 91)
        self.assertEqual(self.elapsed, 900)
        self.command.assert_not_called()

    def test_slow_read_shortens_last_sleep(self):
        with patch.object(release, "registry_files", side_effect=[{"npm": ["package.tgz"]}, {}]) as check:
            self.clock.monotonic.side_effect = [1000, 1897.5]
            release.wait_for_registry_indexing(self.directory, VERSION)
        self.clock.sleep.assert_called_once_with(2.5)
        self.assertEqual(check.call_count, 2)

    def test_integrity_failure_stops_even_when_another_package_is_missing(self):
        self.responses[self.npm] = None
        self.responses[self.nuget] = zip_bytes({"lib/client.dll": b"changed"})
        with self.assertRaisesRegex(ValueError, "collision"):
            release.finalize(self.directory, {"version": VERSION, "images": []})
        self.clock.sleep.assert_not_called()
        self.command.assert_not_called()

    def test_unexpected_registry_errors_are_fatal(self):
        self.download.side_effect = lib.download
        for code in (401, 403, 429, 500, 503):
            with self.subTest(code=code), urllib.error.HTTPError(self.npm, code, "failure", {}, None) as error, \
                    patch("urllib.request.urlopen", side_effect=error):
                with self.assertRaises(urllib.error.HTTPError):
                    release.finalize(self.directory, {"version": VERSION, "images": []})
        self.clock.sleep.assert_not_called()
        self.command.assert_not_called()

    def test_empty_metadata_is_not_a_missing_package(self):
        for url in (self.npm, self.pypi):
            with self.subTest(url=url), patch.dict(self.responses, {url: b""}):
                with self.assertRaises(json.JSONDecodeError):
                    release.wait_for_registry_indexing(self.directory, VERSION)
        self.clock.sleep.assert_not_called()


class ChannelPromotion(unittest.TestCase):
    def setUp(self):
        self.image = {"name": "axaguildev/slimfaas", "digest": "sha256:" + "a" * 64}
        self.manifest = {"version": VERSION, "source_sha": SOURCE, "channel": "alpha", "images": [self.image]}
        self.enterContext(patch.object(release, "registry_files", return_value={}))
        self.enterContext(patch.object(release, "image_digest", return_value=self.image["digest"]))
        self.enterContext(patch.object(release, "verify_image_signature"))
        self.enterContext(patch.object(release, "check_remote_tag"))
        self.enterContext(patch.object(release, "find_release", return_value={"databaseId": 123, "isDraft": True}))
        self.command = self.enterContext(patch.object(release, "run"))
        self.add = call("npm", "dist-tag", "add", f"{lib.NPM_PACKAGE}@{VERSION}", "alpha")
        self.read = self.enterContext(patch("urllib.request.urlopen"))
        self.clock = self.enterContext(patch.object(release, "time"))
        self.elapsed = 0
        self.clock.monotonic.side_effect = lambda: 1000 + self.elapsed
        self.clock.sleep.side_effect = self.advance
        self.output = self.enterContext(patch("sys.stdout", new_callable=io.StringIO))

    def advance(self, seconds):
        self.assertGreater(seconds, 0)
        self.elapsed += seconds
        self.assertLessEqual(self.elapsed, 120)

    @staticmethod
    def response(tags):
        return io.BytesIO(json.dumps(tags).encode())

    def test_verified_legacy_and_npm_12_tags_allow_docker_then_github_promotion(self):
        tags = {"latest": "0.84.16", "alpha": VERSION}
        for response in (tags, [tags]):
            with self.subTest(response=response):
                self.command.reset_mock()
                self.read.return_value = self.response(response)
                release.finalize(Path("unused"), self.manifest)
                self.clock.sleep.assert_not_called()
                self.assertEqual(self.command.call_args_list, [
                    self.add,
                    call("regctl", "image", "copy", f"{self.image['name']}@{self.image['digest']}",
                         f"{self.image['name']}:alpha"),
                    call("gh", "release", "edit", VERSION, "--repo", lib.REPOSITORY,
                         "--draft=false", "--prerelease=true", "--latest=false"),
                ])

    def test_stale_then_missing_latest_only_retries_reads_before_promotion(self):
        self.manifest.update(channel="stable", version="0.92.1")
        self.read.side_effect = [self.response({"latest": "0.92.0"}), self.response({}),
                                 self.response({"latest": "0.92.1"})]
        with patch.object(release, "gh", return_value={"tag_name": "0.92.0"}):
            release.finalize(Path("unused"), self.manifest)
        url = "https://registry.npmjs.org/-/package/@axa-fr%2Fslimfaas-planet-saver/dist-tags"
        self.assertEqual(self.read.call_args_list, [call(url, timeout=10)] * 3)
        self.assertEqual(self.clock.sleep.call_args_list, [call(5), call(5)])
        self.assertIn("observed '0.92.0'", self.output.getvalue())
        self.assertIn("tag missing", self.output.getvalue())
        self.assertEqual(self.command.call_args_list, [
            call("npm", "dist-tag", "add", f"{lib.NPM_PACKAGE}@0.92.1", "latest"),
            call("regctl", "image", "copy", f"{self.image['name']}@{self.image['digest']}",
                 f"{self.image['name']}:latest"),
            call("gh", "release", "edit", "0.92.1", "--repo", lib.REPOSITORY,
                 "--draft=false", "--prerelease=false", "--latest=true"),
        ])

    def test_stale_tag_times_out_without_promoting_docker_or_github(self):
        self.read.side_effect = lambda *a, **kw: self.response({"alpha": "0.85.0-alpha.41", "latest": VERSION})
        with self.assertRaisesRegex(ValueError, "timed out .*120s limit") as error:
            release.finalize(Path("unused"), self.manifest)
        self.assertIn(f"{lib.NPM_PACKAGE}@alpha to point to {VERSION}", str(error.exception))
        self.assertIn("observed '0.85.0-alpha.41'", str(error.exception))
        self.assertEqual(self.elapsed, 119)
        self.assertEqual(self.read.call_args.kwargs["timeout"], 1)
        self.assertEqual(self.command.call_args_list, [self.add])

    def test_slow_matching_response_after_deadline_cannot_promote(self):
        def late_read(url, timeout):
            self.elapsed = 121
            return self.response({"alpha": VERSION})

        self.read.side_effect = late_read
        with self.assertRaisesRegex(ValueError, "after the deadline"):
            release.finalize(Path("unused"), self.manifest)
        self.clock.sleep.assert_not_called()
        self.assertEqual(self.command.call_args_list, [self.add])

    def test_transient_dist_tag_read_errors_can_recover(self):
        self.read.side_effect = [TimeoutError(), urllib.error.URLError(TimeoutError()),
                                 urllib.error.HTTPError("url", 503, "busy", {}, None),
                                 urllib.error.HTTPError("url", 429, "busy", {}, None),
                                 self.response({"alpha": VERSION})]
        release.finalize(Path("unused"), self.manifest)
        self.assertEqual(self.clock.sleep.call_args_list, [call(5)] * 4)
        self.assertEqual(self.command.call_args_list.count(self.add), 1)

    def test_failed_write_is_never_retried_or_verified(self):
        self.command.side_effect = subprocess.CalledProcessError(1, "npm")
        with self.assertRaises(subprocess.CalledProcessError):
            release.finalize(Path("unused"), self.manifest)
        self.assertEqual(self.command.call_args_list, [self.add])
        self.read.assert_not_called()
        self.clock.sleep.assert_not_called()

    def test_permanent_read_errors_stop_immediately(self):
        for code in (400, 401, 403, 404):
            with self.subTest(code=code), urllib.error.HTTPError("url", code, "failure", {}, None) as error:
                self.command.reset_mock()
                self.read.side_effect = error
                with self.assertRaises(urllib.error.HTTPError):
                    release.finalize(Path("unused"), self.manifest)
                self.assertEqual(self.command.call_args_list, [self.add])
                self.clock.sleep.assert_not_called()

    def test_invalid_tags_block_docker_and_github_immediately(self):
        tags = {"alpha": VERSION}
        for output in ("invalid json", "[]", json.dumps([tags, tags]), "null", "[42]", "[[]]",
                       json.dumps({**tags, "latest": 42})):
            with self.subTest(output=output):
                self.command.reset_mock()
                self.read.return_value = io.BytesIO(output.encode())
                with self.assertRaisesRegex(ValueError, "npm"):
                    release.finalize(Path("unused"), self.manifest)
                self.assertEqual(self.command.call_args_list, [self.add])
                self.clock.sleep.assert_not_called()


class CollisionAndResume(unittest.TestCase):
    def test_release_lookup_includes_pending_tags_and_propagates_api_failures(self):
        for result in (None, {"databaseId": 123, "isDraft": True}, {"databaseId": 123, "isDraft": False}):
            with self.subTest(result=result), patch.object(release, "gh", return_value={"data": {"repository": {"release": result}}}) as api:
                self.assertEqual(release.find_release(VERSION), result)
                endpoint, method, data = api.call_args.args
                self.assertEqual((endpoint, method), ("graphql", "POST"))
                self.assertIn("release(tagName: $tag)", data["query"])
                self.assertEqual(data["variables"], {"owner": "SlimPlanet", "name": "SlimFaas", "tag": VERSION})
        with patch.object(release, "gh", side_effect=subprocess.CalledProcessError(1, "gh")):
            with self.assertRaises(subprocess.CalledProcessError):
                release.find_release(VERSION)

    def test_stage_uploads_to_the_draft_returned_by_creation(self):
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            asset = directory / "release.json"
            asset.write_text("{}")
            with patch.object(release, "source_on_main"), patch.object(release, "find_release", return_value=None), \
                    patch.object(release, "gh", side_effect=[[], {}, {"draft": True, "assets": []}]) as api, \
                    patch.object(release, "run") as command:
                release.save_draft(directory, VERSION, SOURCE)
            endpoint, method, data = api.call_args.args
            self.assertEqual((endpoint, method), (f"repos/{lib.REPOSITORY}/releases", "POST"))
            self.assertEqual((data["tag_name"], data["target_commitish"], data["draft"]), (VERSION, SOURCE, True))
            command.assert_called_once_with("gh", "release", "upload", VERSION, asset, "--repo", lib.REPOSITORY)

    def test_stage_compares_existing_draft_assets_by_id(self):
        directory = Path(self.enterContext(tempfile.TemporaryDirectory()))
        asset = directory / "release.json"
        existing = {"draft": True, "assets": [{"name": asset.name}]}

        def download_asset(*args):
            if args[:3] == ("gh", "release", "download"):
                (Path(args[-1]) / asset.name).write_text("{}")

        for contents in ("{}", "changed"):
            asset.write_text(contents)
            with self.subTest(contents=contents), patch.object(release, "source_on_main"), patch.object(release, "check_tag"), \
                    patch.object(release, "find_release", return_value={"databaseId": 123, "isDraft": True}), \
                    patch.object(release, "gh", side_effect=[[{"ref": f"refs/tags/{VERSION}"}], existing]) as api, \
                    patch.object(release, "run", side_effect=download_asset) as command:
                if contents == "{}":
                    release.save_draft(directory, VERSION, SOURCE)
                else:
                    with self.assertRaisesRegex(ValueError, "collision"):
                        release.save_draft(directory, VERSION, SOURCE)
                self.assertEqual(api.call_args.args, (f"repos/{lib.REPOSITORY}/releases/123",))
                self.assertEqual([call.args[:3] for call in command.call_args_list],
                                 [("git", "fetch", "origin"), ("gh", "release", "download")])

    def test_stage_refuses_a_published_release(self):
        with patch.object(release, "source_on_main"), patch.object(release, "check_tag"), \
                patch.object(release, "find_release", return_value={"databaseId": 123, "isDraft": False}), \
                patch.object(release, "gh", side_effect=[[{"ref": f"refs/tags/{VERSION}"}], {"draft": False}]), \
                patch.object(release, "run") as command:
            with self.assertRaisesRegex(ValueError, "published release"):
                release.save_draft(Path("unused"), VERSION, SOURCE)
            command.assert_called_once_with("git", "fetch", "origin", "tag", VERSION)

    def test_only_the_source_run_selects_an_existing_stable_draft(self):
        version = "0.85.0"
        for state, tag_sha, expected in ((True, SOURCE, True), (True, "b" * 40, False),
                                         (False, SOURCE, False), (None, SOURCE, False)):
            metadata = None if state is None else {"databaseId": 123, "isDraft": state}
            with self.subTest(draft=state, tag_sha=tag_sha), \
                    patch.object(release, "check_metadata", return_value=version), \
                    patch.object(release, "find_release", return_value=metadata), \
                    patch.object(release, "remote_tag_commit", return_value=tag_sha), \
                    patch.object(release, "emit") as emit:
                release.stable_candidate(SOURCE)
                emit.assert_called_once_with(created=expected, tag=version if expected else "")

    def test_activation_preserves_existing_environment_approvals(self):
        spec = importlib.util.spec_from_file_location("activation", Path(__file__).with_name("configure-release-repository.py"))
        activation = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(activation)
        existing = {"can_admins_bypass": False, "protection_rules": [
            {"type": "wait_timer", "wait_timer": 5},
            {"type": "required_reviewers", "prevent_self_review": True,
             "reviewers": [{"type": "Team", "reviewer": {"id": 42, "name": "Maintainers"}}]}]}
        settings = activation.environment_settings(existing)
        self.assertEqual(settings["reviewers"], [{"type": "Team", "id": 42}])
        self.assertEqual(settings["wait_timer"], 5)
        self.assertTrue(settings["prevent_self_review"])
        self.assertFalse(settings["can_admins_bypass"])
        self.assertNotIn("reviewers", activation.environment_settings({}))

    def test_platform_images_are_combined_without_changing_their_blobs(self):
        spec = importlib.util.spec_from_file_location("merge_images", Path(__file__).with_name("merge-release-images.py"))
        merger = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(merger)
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            inputs = [directory / "amd64.tar", directory / "arm64.tar"]
            for path, arch in zip(inputs, ("amd64", "arm64")):
                image_fixture(path, architectures=(arch, "unknown"), empty_attestations=True)
            output = directory / "combined.tar"
            merger.merge_archives(inputs, output)
            _, platforms = lib.oci_identity(output)
            self.assertEqual([entry["platform"] for entry in platforms], ["linux/amd64", "linux/arm64"])
            with tarfile.open(output) as combined:
                for path in inputs:
                    with tarfile.open(path) as original:
                        for member in original:
                            if member.name.startswith("blobs/"):
                                self.assertEqual(original.extractfile(member).read(), combined.extractfile(member.name).read())
            with self.assertRaisesRegex(ValueError, "exactly amd64 and arm64"):
                merger.merge_archives([inputs[0], inputs[0]], output)

    def test_corrupt_tool_download_does_not_replace_installed_tool(self):
        spec = importlib.util.spec_from_file_location("installer", Path(__file__).with_name("install-release-tools.py"))
        installer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(installer)
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            tool = directory / "cosign"
            tool.write_bytes(b"previous verified tool")
            with patch("urllib.request.urlopen", return_value=io.BytesIO(b"corrupt download")):
                with self.assertRaisesRegex(ValueError, "Checksum mismatch"):
                    installer.install(["cosign"], directory)
            self.assertEqual(tool.read_bytes(), b"previous verified tool")

    def test_tool_download_rejects_traversal_and_unexpected_endpoints(self):
        spec = importlib.util.spec_from_file_location("installer", Path(__file__).with_name("install-release-tools.py"))
        installer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(installer)
        valid = "https://github.com/cli/cli/releases/download/v2.102.0/gh.tar.gz"
        self.assertEqual(installer.download_url(valid), valid)
        for value in (valid.replace("https:", "http:"), valid + "?redirect=evil", valid + "#fragment",
                      valid.replace("github.com", "github.com.evil"), valid.replace("v2.102.0", ".."),
                      valid.replace("v2.102.0", "%2e%2e"), valid.replace("v2.102.0", "../..")):
            with self.subTest(value=value), self.assertRaises(ValueError):
                installer.download_url(value)

    def test_package_collision_and_nuget_repository_signature(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "client.nupkg"
            original = {"lib/client.dll": b"the binary", "client.nuspec": b"version metadata"}
            path.write_bytes(zip_bytes(original))
            self.assertFalse(lib.check_published_file(path, None))
            self.assertTrue(lib.check_published_file(path, zip_bytes(dict(original, **{".signature.p7s": b"registry signature"})), nuget=True))
            with self.assertRaisesRegex(ValueError, "collision"):
                lib.check_published_file(path, zip_bytes({"lib/client.dll": b"different"}), nuget=True)
            with self.assertRaisesRegex(ValueError, "collision"):
                lib.check_published_file(path, b"different")

    def test_404_means_absent(self):
        with urllib.error.HTTPError("url", 404, "missing", {}, None) as error, \
                patch("urllib.request.urlopen", side_effect=error):
            self.assertIsNone(lib.download("https://example.test/package"))

    def test_zip_path_traversal(self):
        with tempfile.TemporaryDirectory() as temporary:
            for name in ("../escape", "/escape", "C:\\escape", "a\\..\\escape"):
                with self.subTest(name=name), self.assertRaises(ValueError):
                    lib.safe_extract_zip(io.BytesIO(zip_bytes({name: b"unsafe"})), temporary)

    def test_resume_only_failed_jobs_of_original_run(self):
        original = {"head_sha": SOURCE, "head_repository": {"full_name": lib.REPOSITORY},
                    "path": ".github/workflows/main.yml", "status": "completed", "conclusion": "failure"}
        with patch.object(release, "gh", return_value=original), patch.object(release, "run") as command:
            release.resume_run({"run_id": "123", "source_sha": SOURCE})
            self.assertEqual(command.call_count, 1)
            self.assertTrue(command.call_args.args[-1].endswith("/123/rerun-failed-jobs"))
            original["head_sha"] = "b" * 40
            with self.assertRaisesRegex(ValueError, "source"):
                release.resume_run({"run_id": "123", "source_sha": SOURCE})
            self.assertEqual(command.call_count, 1)

    def test_resume_prepares_from_the_tag_without_draft_access(self):
        main_sha = "b" * 40
        with patch.dict(os.environ, GITHUB_SHA=main_sha, GITHUB_REPOSITORY=lib.REPOSITORY, GITHUB_REF="refs/heads/main", RELEASES_ENABLED="true"), \
                patch.object(release, "source_on_main") as on_main, patch.object(release, "run", return_value=SOURCE) as command, \
                patch.object(release, "find_release", side_effect=AssertionError("Read-only job consulted a draft")), \
                patch.object(release, "emit") as emit:
            release.prepare("resume", VERSION)
        command.assert_called_once_with("git", "rev-parse", "--verify", f"refs/tags/{VERSION}^{{commit}}", capture=True)
        self.assertEqual([call.args for call in on_main.call_args_list], [(main_sha,), (SOURCE,)])
        emit.assert_called_once_with(version=VERSION, source_sha=SOURCE, channel="alpha", resume=True)

    def test_resume_rejects_validation_versions_and_missing_tags(self):
        with patch.dict(os.environ, GITHUB_SHA=SOURCE, GITHUB_REPOSITORY=lib.REPOSITORY, GITHUB_REF="refs/heads/main", RELEASES_ENABLED="true"), \
                patch.object(release, "source_on_main"), patch.object(release, "emit") as emit, \
                patch.object(release, "run", side_effect=subprocess.CalledProcessError(1, "git")) as command:
            with self.assertRaisesRegex(ValueError, "Validation candidates"):
                release.prepare("resume", "0.85.0-dev.6")
            command.assert_not_called()
            with self.assertRaises(subprocess.CalledProcessError):
                release.prepare("resume", VERSION)
            emit.assert_not_called()

    def test_preview_cannot_run_from_fork_or_branch(self):
        for repository, ref in [("someone/SlimFaas", "refs/heads/main"), (lib.REPOSITORY, "refs/heads/topic")]:
            with patch.dict(os.environ, GITHUB_SHA=SOURCE, GITHUB_REPOSITORY=repository, GITHUB_REF=ref, RELEASES_ENABLED="true"):
                with self.assertRaisesRegex(ValueError, "main workflow"):
                    release.prepare("alpha", "")

    def test_publish_images_waits_for_the_signature_without_republishing(self):
        image = {"name": "axaguildev/slimfaas", "digest": "sha256:" + "a" * 64, "file": "slimfaas.oci.tar"}
        directory = Path("unused")
        tagged = f"{image['name']}:{VERSION}"
        immutable = f"{image['name']}@{image['digest']}"
        verify = call("cosign", "verify", "--certificate-identity-regexp",
                      r"https://github\.com/SlimPlanet/SlimFaas/\.github/workflows/(main|release)\.yml@refs/heads/main",
                      "--certificate-oidc-issuer", "https://token.actions.githubusercontent.com", immutable)
        missing = subprocess.CalledProcessError(10, "cosign")
        with patch.object(release, "image_digest", side_effect=[None, image["digest"]]), \
                patch.object(release, "run", side_effect=[None, None, missing, None]) as command, \
                patch.object(release.time, "sleep") as sleep:
            release.publish_images(directory, {"version": VERSION, "images": [image]})
        self.assertEqual(command.call_args_list, [
            call("regctl", "image", "import", tagged, directory / image["file"]),
            call("cosign", "sign", "--yes", immutable),
            verify,
            verify,
        ])
        sleep.assert_called_once_with(10)

    def test_finalize_never_promotes_channels_when_image_signature_verification_fails(self):
        image = {"name": "axaguildev/slimfaas", "digest": "sha256:" + "a" * 64}
        manifest = {"version": VERSION, "images": [image]}
        # Cosign uses 10 for an absent signature and 12 when none match the policy.
        for exit_code, attempts in [(10, 7), (12, 1)]:
            with self.subTest(exit_code=exit_code), patch.object(release, "registry_files", return_value={}), \
                    patch.object(release, "image_digest", return_value=image["digest"]), \
                    patch.object(release, "run", side_effect=subprocess.CalledProcessError(exit_code, "cosign")) as command, \
                    patch.object(release.time, "sleep") as sleep:
                with self.assertRaises(subprocess.CalledProcessError) as raised:
                    release.finalize(Path("unused"), manifest)
                self.assertEqual(raised.exception.returncode, exit_code)
                self.assertEqual(sleep.call_args_list, [call(10)] * (attempts - 1))
                self.assertEqual([attempt.args[:2] for attempt in command.call_args_list], [("cosign", "verify")] * attempts)

    def test_queries_registry_digest_with_a_positional_reference(self):
        reference = f"axaguildev/slimfaas:{VERSION}"
        digest = "sha256:" + "a" * 64
        result = subprocess.CompletedProcess(args=[], returncode=0, stdout=digest + "\n")
        with patch.object(release.subprocess, "run", return_value=result) as command:
            self.assertEqual(release.image_digest(reference), digest)
        command.assert_called_once_with(["regctl", "image", "digest", "--", reference],
                                        text=True, capture_output=True, check=False)

    def test_historical_v_tag_cannot_replace_canonical_tag(self):
        with patch.object(release, "run", return_value="b" * 40) as command:
            with self.assertRaisesRegex(ValueError, "source"):
                release.check_tag("0.84.16", SOURCE)
            self.assertIn("refs/tags/0.84.16^{commit}", command.call_args.args)

    def test_remote_tag_must_still_match_before_finalization(self):
        with patch.object(release, "gh", return_value={"object": {"type": "commit", "sha": "b" * 40}}):
            with self.assertRaisesRegex(ValueError, "signed source"):
                release.check_remote_tag("0.84.16", SOURCE)
        with patch.object(release, "gh", side_effect=[
            {"object": {"type": "tag", "sha": "b" * 40}},
            {"object": {"type": "commit", "sha": SOURCE}},
        ]):
            release.check_remote_tag("0.84.16", SOURCE)


if __name__ == "__main__":
    unittest.main(verbosity=2)
