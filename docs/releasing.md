# Releasing SlimFaas

SlimFaas uses one version for the runtime, native local bundles, container images,
Planet Saver, and the .NET and Python clients. Stable releases are approved by
reviewing and merging the release PR maintained by Release Please. The release
PR updates `version.txt`, package metadata and `CHANGELOG.md` together. Its merge
starts the automated build, verification and publication process.

This process applies after the migration is activated. Historical releases and
tags remain available, but do not retroactively acquire signatures or SBOMs.
The migration starts at the published version `0.89.2` and preserves the existing
changelog. New tags are `X.Y.Z`, without a `v` prefix.

## Daily use

Use a Conventional Commit PR title and squash merge reviewed PRs:

| Title | Next stable version |
| --- | --- |
| `fix: correct request routing` | Patch |
| `feat: add a trigger` | Minor |
| `feat!: remove an old API` or a `BREAKING CHANGE:` footer | Major, including before 1.0 |
| `docs: explain releases`, `test: ...`, `ci: ...` | No release by themselves |

The words `release`, `alpha` or `beta` in a commit do not publish anything.
`Release-As:` overrides are rejected. Maintainers review the proposed changelog
and common version in the release PR; merging it is the usual human approval.
Do not create a second release while an earlier release is incomplete.
Main and manual release runs share a serial queue, retaining up to 100 pending
runs instead of replacing a pending release when another run arrives. Recover
failed releases before merging another release PR.
Only the main run whose source SHA matches the stable tag publishes its draft.
It can pick up a draft created by an earlier queued run, so a moving main branch
does not make the release depend on Release Please's `release_created` output.
GitHub validates this `concurrency.queue` setting; the actionlint configuration
narrowly ignores its [known unsupported-key diagnostic](https://github.com/rhysd/actionlint/issues/657)
until upstream actionlint supports it.

To request a preview, run **Actions → Release → Run workflow**, select `main`
and `alpha` or `beta`. The version is the next calculated stable version followed
by `-alpha.<run number>` or `-beta.<run number>`. For example, `0.85.0-alpha.42`
becomes `0.85.0a42` on PyPI (PEP 440). Preview builds never change `latest`.
Other builds are retained as GitHub Actions artifacts only.

```bash
gh workflow run release.yml --ref main -f mode=validate
gh workflow run release.yml --ref main -f mode=alpha
```

The second command publishes a real preview. Only run it after completing the
registry setup below. Every candidate is built from the workflow's exact commit
SHA; an arbitrary tag, branch or SHA cannot be passed as a publication source.

## Pipeline and artifacts

Each pull request keeps only the latest run of **SlimFaas main CI** and the
latest applicable **SlimData Local reliability** run. A new run cancels older
queued and running checks in the same workflow for that PR. Other PRs,
manually started reliability campaigns and the shared release queue are independent.

1. `ci.yml` runs release failure tests, actionlint, .NET and Python tests, dashboard
   tests, native browser tests, Planet Saver coverage and the documentation build.
2. `release-build.yml` builds the native RID matrix, smoke-tests the standalone
   bundles, builds each image platform on a matching native runner and combines the unchanged
   blobs into multi-platform OCI archives, and builds
   and installs npm, NuGet and Python packages in clean consumers. PRs, including
   forks, use these same build jobs without publishing credentials.
3. Syft scans each distribution together with its resolved dependency evidence.
   Native AOT distributions include generated NuGet `packages.lock.json` files
   and embedded frontend lockfiles. Local bundles also include the sample services'
   restore graphs. Images retain these graphs in `/usr/share/slimfaas/dependencies`.
   SPDX and CycloneDX documents are generated per artifact and image platform.
   Lockfile scans include build dependencies; they are not claims that every listed
   development tool executes in the deployed application.
4. `release.yml` signs `SHA256SUMS` with keyless Cosign, exports the same signature
   as `SHA256SUMS.sig`, then generates GitHub build provenance for the candidate.
   The signed index covers `release.json`, all payloads, dependency
   evidence and SBOMs. Verification binds them to the expected SHA and workflow.
5. After CI, DCO and FOSSA checks pass, the signed candidate is attached to a draft
   GitHub release. Registry jobs download the same run's `signed-candidate`
   Actions artifact with read-only repository permissions. Each job verifies the
   candidate against the expected version and source commit before publishing.
   Existing versions are checked for collisions. Docker images are signed by digest.
6. Finalization verifies the staged GitHub assets, registry contents and image
   signatures, promotes the npm and Docker channels, and publishes the GitHub release. Stable releases become
   `latest`; previews update only their `alpha` or `beta` channel.
7. After a stable release is finalized, the main workflow builds the
   documentation from the same commit and deploys it to
   [slimfaas.dev](https://slimfaas.dev/) through GitHub Pages. Pull requests
   and previews still validate the static export. The deploy job checks that
   the release is still `latest` before updating the site.

The distribution matrix is in [release-products.json](../.github/release-products.json).
Each file has `<filename>.sbom.spdx.json` and `<filename>.sbom.cdx.json`; image
SBOM names also include `linux-amd64` or `linux-arm64`. Native ZIP names remain
compatible with the installer. NuGet symbol packages (`.snupkg`) are signed release
assets on GitHub; the pipeline publishes the `.nupkg` to NuGet.org. NuGet may add
its repository signature to the package: verification compares all original ZIP
entries while allowing only this additional signature.

Registries do not share a transaction. A failed run can leave some versions
published, or some channel pointers updated. The GitHub release stays a draft
until all checks and promotions have succeeded. Never delete/recreate a published
version or move its tag to recover. Roll forward with a new patch when necessary.

## One-time activation

The workflows default to publishing disabled (`RELEASES_ENABLED` is unset).
Configuration outside this repository is required; merging the migration alone
does not establish registry trust.

1. Wait for old publication runs to finish. Merge the migration after the required
   checks and maintainer review. Use squash merges with the PR title as the commit
   title; keep the DCO sign-off in the commit body. Do not enable old tag-based or
   keyword-based publishers in parallel.
2. Create a dedicated GitHub App, installed only on `SlimPlanet/SlimFaas`, with
   repository **Contents**, **Pull requests**, and **Issues** read/write and Metadata
   read. Store its ID as `RELEASE_APP_ID` and its private key as
   `RELEASE_APP_PRIVATE_KEY` in the main-only `release-bot` environment. Set `signoff` in `release-please-config.json` to the
   bot's verified name/email identity and confirm the bot's first PR passes DCO.
   The App must not bypass branch protection. A maintainer merges its release PR.
3. Create the environments `release-bot`, `release`, `npm`, `nuget`, `pypi`, and `docker`. Restrict
   deployment branches to `main`; do not add another mandatory approval, because
   the release PR already requires human review. Move Docker credentials into the
   `docker` and `release` environments (`DOCKER_USERNAME`, `DOCKER_PASSWORD`) and
   scope the token to the nine Docker Hub repositories listed in the product matrix.
   Remove repository-wide copies once the environment secrets are in place.
4. Configure trusted publishers for owner `SlimPlanet`, repository `SlimFaas`:

   | Registry | Package | Workflow / environment |
   | --- | --- | --- |
   | npm | `@axa-fr/slimfaas-planet-saver` | `main.yml` and `release.yml`, environment `npm` for publish |
   | npm | same package | `main.yml` and `release.yml`, environment `release` for dist-tag management |
   | PyPI | `slimfaas-client` | caller workflows `main.yml` and `release.yml`, environment `pypi` |
   | NuGet | `SlimFaasClient` | caller workflows `main.yml` and `release.yml`, environment `nuget` |

   Register both workflow paths. Stable PyPI publication and finalization run
   directly in `main.yml`; previews run directly in `release.yml`, because PyPI
   does not support trusted publication inside a reusable workflow. Other stable
   publication jobs are called from `main.yml`. Restrict trust
   to `main` where the registry exposes that setting. For npm, explicitly permit
   direct publishing for the `npm` identities and dist-tag operations for the
   `release` identities (npm CLI 12.2.3 is pinned). Set `NUGET_USER` in the `nuget`
   environment to the NuGet.org username of the person who created the policy,
   including when an organization owns it. No npm, PyPI or NuGet API key
   is read by these workflows. See the official [npm](https://docs.npmjs.com/trusted-publishers/),
   [PyPI](https://docs.pypi.org/trusted-publishers/adding-a-publisher/), and
   [NuGet](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing) setup guides.
5. Configure `main` protection after observing the new checks: forbid force pushes
   and deletion, require one approval and CODEOWNER review, enforce the rules for
   administrators, and require `CI / required`, `DCO`, and `License Compliance`.
   Bind each check to its actual GitHub App. Keep SonarCloud required where it runs;
   the aggregate CI check permits its absence for fork and Dependabot PRs only.
   Do not globally require a secret-dependent Sonar check that cannot run on forks.
6. Enable [immutable releases](https://docs.github.com/en/code-security/concepts/supply-chain-security/immutable-releases)
   in repository Settings → General → Releases. All assets are attached while the
   release is a draft; publication locks the tag and assets. The activation helper
   below prepares the GitHub settings from checks actually observed on a merged PR.
7. Run `validate` on `main`, configure `RELEASES_ENABLED=true`, then explicitly run
   an alpha. Check its installations and signatures and confirm every `latest`
   pointer is unchanged. Only then merge the first stable release PR. Remove old
   `GIT_TOKEN`, `NPM_TOKEN`, `NUGET_API_KEY`, and `PYPI_API_TOKEN` secrets after
   confirming no other workflow uses them.
8. Before the next stable release, select **GitHub Actions** in **Settings →
   Pages → Build and deployment → Source**. Keep the existing custom domain
   `slimfaas.dev` and allow `main` to deploy to the `github-pages` environment.
   The workflow uploads the static export directly to Pages.

```bash
# Read-only inspection; --apply is allowed only after the migration is on main.
python3 .bin/configure-release-repository.py --pr 368
python3 .bin/configure-release-repository.py --pr 368 --apply
```

The helper does not create the GitHub App, change registry account settings, move
secret values, or enable publication. These require their respective account owners.

## Verification for consumers

Choose the expected version and full commit SHA from the reviewed release. Obtain
the verification script from a trusted checkout, not from an unverified archive.
Use GitHub CLI and the pinned Cosign version from `.bin/release-tools.json`:

```bash
VERSION=0.85.0-alpha.42
SOURCE_SHA=replace_with_the_reviewed_40_character_commit_sha
gh release download "$VERSION" --repo SlimPlanet/SlimFaas --dir artifacts/release
python3 .bin/install-release-tools.py gh cosign regctl
export PATH="$PWD/artifacts/release-tools:$PATH"
python3 .bin/release.py verify --version "$VERSION" --sha "$SOURCE_SHA"

# Verify an individual image, using its digest from the verified release.json.
cosign verify axaguildev/slimfaas@sha256:REPLACE_WITH_VERIFIED_DIGEST \
  --certificate-identity-regexp 'https://github\.com/SlimPlanet/SlimFaas/\.github/workflows/(main|release)\.yml@refs/heads/main' \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com
```

The script checks all file hashes and sizes, the complete artifact matrix, image
digests, the checksum index signature, the GitHub Actions issuer, the release
workflow identity and the exact source digest in the provenance. A checksum alone
does not authenticate the publisher. Pin image digests when deploying.

`SHA256SUMS.sig` contains the Base64 signature from `SHA256SUMS.sigstore.json`.
This lets tools such as CLOMonitor's OpenSSF Scorecard discover signed releases
by filename. Use the full Sigstore bundle for identity verification. When the
signed `release.json` declares `detached_signature`, the verifier also checks
that the file exists and matches the bundle. Earlier releases such as `0.91.0`
remain verifiable with their original assets.

## Testing and recovery

Local checks:

```bash
python3 .bin/test-release.py
python3 .bin/install-release-tools.py actionlint
artifacts/release-tools/actionlint
dotnet test
python3 .bin/build-release.py packages --version "$(cat version.txt)" --sha "$(git rev-parse HEAD)"
python3 .bin/build-release.py native --product SlimFaas --rid osx-arm64 \
  --version "$(cat version.txt)" --sha "$(git rev-parse HEAD)"
```

Use the current `version.txt` and host RID. Package building requires Node 26,
pnpm 12.29.0, .NET 11, Python 3.12+ and uv 0.13.15. Preview stamping changes package
metadata only in the build checkout; run preview builds in a disposable checkout.
The native bundle test runs the runtime, functions and jobs with an empty PATH.
On a source checkout, also validate `slimfaas.local.yaml`, run `local up`, and call
`/status-functions` and `/function/fibonacci1/hello/local` as described in
[native local mode](native-local-mode.md).

The failure tests cover version parsing, PEP 440, disallowed refs, tag mismatches,
path traversal, missing/tampered files, signature failures, registry errors and
collisions, and refusal to promote channels after failure. The `validate` mode
uses the production builders and exercises the registry jobs' download and
verification steps in a read-only job. The signed candidate is retained in Actions.
Only an explicit alpha can prove the real registry permissions work.

### Troubleshooting finalization

For alpha, beta and stable releases, `finalize` checks npm, NuGet and PyPI
immediately. It polls only registries with missing files every 10 seconds for
up to 15 minutes. A monotonic deadline shortens the last wait so the workflow
can check once more at the deadline. It proceeds as soon as every file is
verified. These retries only read registry data. They never publish packages.

The log shows elapsed time, the next delay and each pending registry, package,
version and filename. On timeout, check the listed files against the original
publication logs and the registry's indexing status. PyPI needs both the wheel
and source archive under the PEP 440 version. If indexing finishes later, use
the recovery procedure below. Authentication errors, unexpected responses and
integrity mismatches stop verification immediately. Investigate any collision
against the signed candidate before retrying.

Release jobs retry image signature verification up to six times at 10-second
intervals when Cosign reports that no signature is visible in Docker Hub.
Cosign must verify the signature before the release can proceed.

After a single `npm dist-tag add`, finalization reads the public npm dist-tags
endpoint immediately. If the tag is missing or stale, it retries the read every
5 seconds for up to 2 minutes. Request timeouts and HTTP 408, 429, 500, 502,
503 and 504 follow the same retry policy. A failed write, authentication error
or malformed response stops finalization immediately. Docker channel promotion
and GitHub publication require an exact match between the requested `alpha`,
`beta` or `latest` tag and the signed version.

On timeout, compare the last observation in the log with
`npm dist-tag ls @axa-fr/slimfaas-planet-saver`. The tag may already have moved.
If it matches, use **Re-run failed jobs** on the original run. If it points to
a newer release, investigate before retrying.

If npm returns `E404` for the publish request, check that the package's trusted
publisher matches the workflow and environment above and allows direct
publication. If NuGet returns HTTP 401 with no matching trust policy, verify the
policy against the workflow and environment and check the policy creator's
username in `NUGET_USER`.

### Recovering a partial release

For a transient publication failure or after fixing the registry trust settings,
use **Re-run failed jobs** on the original Actions run. Once the draft contains
the signed candidate, the equivalent manual command is below.

```bash
gh workflow run release.yml --ref main -f mode=resume -f tag=0.85.0-alpha.42
```

Resume resolves the tag's commit on `main`. The protected recovery job verifies
the release assets against that commit, reads the signed producer run ID, and
requests failed jobs of that original run. This preserves its OIDC source SHA; it never starts a
new build for an already-published candidate. Successful publications are compared
before being skipped. Different bytes or digests fail closed. If staging stopped
before uploading the signed candidate, use the original run for a retry.

A rerun, including `resume`, always uses the original workflow commit. Merging
a fix cannot change the parser used by an earlier run. If a workflow defect
blocks finalization after publication, record the producer run ID and current
channel targets. Keep the draft, tag, signed assets and provenance intact.
Verify them against the original source SHA using the consumer checks above.
Do not rebuild, overwrite or republish that version, move its tag, or bypass
verification by publishing the draft manually. If the original run cannot
finish, retain it for audit and roll forward with a new approved version.

If a preview failed before the first registry write and requires a workflow
fix, check the staging and publication logs for each registry. The draft can
already contain the complete signed candidate.
Keep the failed tag and draft for audit. After merging the fix and checking CI
on `main`, dispatch a new preview to get a new version.

Unsigned artifacts expire after 7 days. Registry job retries need the original
`signed-candidate` Actions artifact, which is retained for 30 days. Staged
draft assets persist. Recover within GitHub's workflow rerun window. If that window expires, retain
the failed draft for audit and prepare a new version instead of rebuilding it.

If GitHub Pages fails after a stable release has finalized, use **Re-run failed
jobs** on that main run while its Pages artifact is available. The artifact is
retained for 30 days. A retry skips deployment if a newer release is now `latest`.

These controls follow OpenSSF/Sigstore supply-chain practices used by CNCF
projects; they do not constitute a CNCF certification or a claimed SLSA level.
