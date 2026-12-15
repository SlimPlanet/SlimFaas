# Contributing

Install [Git LFS](https://git-lfs.com/) for documentation media and recordings. To set it up for this checkout only, run

```sh
GIT_LFS_SKIP_SMUDGE=1 git clone https://github.com/SlimPlanet/SlimFaas.git
cd SlimFaas
git lfs install --local
git lfs pull
```

For an existing checkout, run the last two commands from the repository root.
To download only the media for the site, replace the last command with
`git lfs pull --include="docs/images/**,docs/media/**,docs/*.gif"`.

Follow the [benchmark retention policy](docs/benchmarking.md#benchmark-and-evidence-retention)
for local cleanup and access to historical archives. Keep new raw evidence in
`artifacts/` and publish compact reports with their hashes.

Keep dashboard screenshots under `docs/images/dashboard/` and reference each one from a public
guide or [dashboard validation](docs/dashboard-validation.md). Keep temporary captures in
`artifacts/`. Run `pnpm test` and `pnpm build` in `src/SlimFaasSite` before submitting changes.
Check new large binary formats with `git check-attr filter -- path/to/file`. Add a pattern to
`.gitattributes` with `git lfs track` before staging a new format.

## Build quality

Warnings are errors and every .NET analyzer is enabled for the whole repository (`Directory.Build.props`, `.editorconfig`, `eng/*.globalconfig`). New code must build clean; suppressions are scoped and justified. NuGet versions live only in `Directory.Packages.props`: a `PackageReference` in a csproj never carries a `Version` attribute, and adding a package means adding one `PackageVersion` line there. See the "Build quality" section of [AGENTS.md](./AGENTS.md) for the rules.

## Dependency updates

Update NuGet versions centrally and regenerate each affected JavaScript lockfile with its package manager: npm for the SlimFaas and MCP dashboards; pnpm for Planet Saver, the documentation site and FibonacciReact. Docker dashboard builds use `npm ci`, and pnpm builds use `--frozen-lockfile`, so commit the manifest and lockfile together.

Keep ESLint on 9 while `eslint-plugin-react` excludes ESLint 10 from its peer range. The documentation site keeps TypeScript 6 because its Next.js TypeScript ESLint toolchain requires TypeScript below 6.1; the Vite dashboards use TypeScript 7. Recheck upstream peer requirements before lifting these constraints.

Planet Saver uses Vitest 5 with the matching coverage provider. Keep Mermaid on 11: Mermaid 12 adds `elkjs` under EPL-2.0, which is outside the CNCF license allowlist. Revisit this hold only when a compliant dependency distribution or an explicit CNCF exception is available.

The documentation site overrides Mermaid's `katex` dependency to 0.19.1 to address GHSA-238p-pmpm-9mq7; recheck mathematical diagram rendering when changing this override. It excludes Next.js's optional `sharp` dependency and its LGPL-licensed libvips binaries: this site exports static pages with `images.unoptimized: true`, so it does not use the native image optimizer. Revisit this exclusion if image optimization is enabled.

Use xUnit assertions in .NET client tests. FluentAssertions 8 requires a commercial license for commercial use and is not part of the CNCF license allowlist. Review direct and transitive package distributions and require a passing FOSSA License Compliance check before merging dependency updates; declared SPDX metadata alone is insufficient.

Validate updates with the full .NET suite, affected frontend checks and the native local demo. For example:

```bash
dotnet test -p:SkipClientAppBuild=true
(cd src/SlimFaas/ClientApp && npm ci && npm test && npm run build)
(cd src/SlimFaasMcp/ClientApp && npm ci && npm test && npm run build)
(cd src/SlimFaasPlanetSaver && pnpm install --frozen-lockfile && pnpm run coverage && pnpm build)
(cd src/SlimFaasSite && pnpm install --frozen-lockfile && pnpm test && pnpm build)
(cd samples/FibonacciReact && pnpm install --frozen-lockfile && pnpm lint && pnpm build)
```

See [How SlimFaas Works](docs/how-it-works.md#container-build-dependencies) for the container build baseline and [Native Local Mode](docs/native-local-mode.md) for the local smoke checks.

## Pull Request

Please respect the following [PULL_REQUEST_TEMPLATE.md](./PULL_REQUEST_TEMPLATE.md)

## Issue

Please respect the following [ISSUE_TEMPLATE.md](./ISSUE_TEMPLATE.md)
