# Dependency Management Policy

This page describes how SlimFaas selects, updates, pins and retires third-party dependencies. It is referenced from the project's [OpenSSF Security Insights manifest](../security-insights.yml) and complements the [Security Policy](../SECURITY.md).

## Ecosystems

| Ecosystem | Where it is declared | Lockfile |
| --- | --- | --- |
| .NET / NuGet | every `*.csproj` under `src/`, `tests/`, `samples/`, `benchmarks/`, `tools/`, `client/dotnet/`; versions are declared once in `Directory.Packages.props` (Central Package Management) | `Directory.Packages.props` pins declared package versions; release builds capture the resolved transitive graph in generated `packages.lock.json` evidence |
| npm / pnpm | `src/SlimFaasPlanetSaver`, `src/SlimFaasSite`, `samples/FibonacciReact` | `pnpm-lock.yaml` |
| npm | `src/SlimFaas/ClientApp` and `src/SlimFaasMcp/ClientApp` (embedded dashboards) | `package-lock.json` |
| Python | `client/python/slimfaas-client` | `uv.lock` |
| Container base images | every `Dockerfile` | pinned image tags |
| GitHub Actions | `.github/workflows/*.yml` | full commit SHAs |

## Selecting a dependency

- Prefer packages with an active maintainer, a recent release and a public issue tracker.
- The licence must be on the [CNCF allowed third-party licence list](https://github.com/cncf/foundation/blob/main/policies-guidance/allowed-third-party-license-policy.md) and pass the FOSSA License Compliance check that runs on every pull request. Check direct **and** transitive dependencies; FOSSA can flag differently licensed vendored or example files inside a distribution. `GPL-2.0-only`, `GPL-3.0-only` and other copyleft licences are not accepted in runtime code without an explicit CNCF exception.
- Runtime projects (SlimFaas, SlimData, SlimFaasMcp) are compiled with Native AOT and trimming. A dependency must be AOT and trim compatible; reflection-based serialisation or dynamic code generation is a blocker.
- Keep the dependency surface small: a new runtime dependency needs a justification in the pull request description.

## Updating dependencies

[Dependabot](../.github/dependabot.yml) opens grouped security PRs per ecosystem across the configured directories. npm and pnpm share the JavaScript group. NuGet, Python, Docker and GitHub Actions each have their own group. Scheduled version updates are disabled with `open-pull-requests-limit: 0`.

Dependabot can open a PR as soon as a fix is available. The **Dependabot release age** CI check verifies that every added version, including resolved transitive dependencies, has been published for at least 168 hours. It uses GitHub's automatic read-only token. GitHub's dependency diff and registry dates from deps.dev cover npm, NuGet and PyPI. The check also inspects changed declarations, container tag push dates and the GitHub release corresponding to each updated action SHA.

Require **CI / required** on `main` to enforce the age check before merging. If a grouped PR is too young, the log reports when its newest version becomes eligible. Choose **Re-run failed jobs** after that time. Missing or inconsistent publication evidence also blocks the check and needs investigation.

- Every update runs the full CI: unit tests, coverage, SonarCloud, FOSSA, Docker builds and the native AOT publish for the runtime projects.
- Major updates and base-image changes are reviewed by a maintainer and tested with the local end-to-end demo (`dotnet run --project src/SlimFaas -- local validate -f ../../slimfaas.local.yaml`) before merge.
- After any change, regenerate every affected lockfile and commit it together with the manifest change.

## Pinning

- Lockfiles are committed. CI installs JavaScript packages with `pnpm install --frozen-lockfile` or `npm ci`; the Python client keeps `uv.lock` committed and installs with `uv sync`.
- `global.json` pins the .NET SDK used by CI and contributors.
- NuGet versions are pinned centrally in `Directory.Packages.props`; restore fails on drift (a `Version` attribute in a csproj, or a reference with no central `PackageVersion`), and transitive pinning is enabled so a vulnerable transitive package can be held from the same file.
- When a newer version of a dependency is rejected (licence, AOT regression, security), pin the last accepted version with an explicit direct constraint and a comment explaining why, so a future lockfile refresh cannot silently reintroduce it. Record the hold and its reason in the pull request summary.
- External GitHub Actions are pinned by full commit SHA. Release tools are pinned by version and platform SHA-256 in `.bin/release-tools.json`; maintainers review upstream releases and update this file with the published checksums.

## Vulnerabilities in dependencies

- Dependabot security alerts are enabled on the repository. Maintainers triage new alerts within 7 days.
- A vulnerability that affects SlimFaas at runtime is fixed by upgrading the dependency and publishing a patch release; a CVE in a base image is fixed by updating the base image and rebuilding.
- If no fixed version exists, the maintainers evaluate a replacement or a mitigation and document the decision in the tracking issue.
- Vulnerabilities in SlimFaas itself follow the [Security Policy](../SECURITY.md).

## Software Bill of Materials

Release SBOMs scan distributed files together with their resolved NuGet graphs and JavaScript/Python lockfiles. Native AOT binaries alone are insufficient. Build-only components from frontend lockfiles remain identified as build inputs in the accompanying dependency evidence. See the [SBOM section of the README](../README.md#software-bill-of-materials-sbom) for how to obtain or generate one.

## Removing a dependency

A dependency is removed or replaced when it becomes unmaintained, fails the licence policy, breaks AOT compatibility, or is no longer needed. The removal is a normal pull request with the lockfile regenerated.
