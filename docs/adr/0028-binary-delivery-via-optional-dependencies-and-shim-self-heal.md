# Binary delivery via optionalDependencies + shim self-heal

Replace the `postinstall`-based binary download with platform-specific `optionalDependencies` that bundle the prebuilt binary, plus a shim that self-heals from GitHub Releases when an optional dep is absent. Supersedes the "install.js contract (npm postinstall)" section of ADR-0014.

## Context

ADR-0014 established a postinstall contract: `npm install` runs `install.js`, which downloads the correct RID archive from GitHub Releases, verifies its SHA256, extracts it, and overwrites the Node shim at `bin/mssql-mcp` with the real native binary. The contract was deliberately strict — fail loudly on any error, no silent fallback, no retry.

This contract broke in practice. `npx -y @codegiveness/mssql-mcp` failed with "binary not installed" because postinstall did not run (or ran and failed silently). Common causes: npm's `--ignore-scripts` flag, corporate npm configs setting `ignore-scripts=true`, npx cache quirks that skip lifecycle scripts, and proxy/firewall blocks on the GitHub Releases download. The shim at `bin/mssql-mcp` detected the absence and printed a dead-end error with no recovery path.

The reference benchmark is `npx -y @colbymchenry/codegraph`, which works reliably on a clean machine with only Node installed. Codegraph achieves this via: (1) a thin main npm package, (2) platform-specific `optionalDependencies` each bundling the native binary, (3) a shim that resolves the optional dep and self-heals from GitHub Releases into `~/.codegraph/bundles/` when the optional dep is absent. No postinstall involvement at all.

The new constraint, confirmed in grilling: the user has Node + `npx` but nothing else (no .NET SDK, no global installs), and the install must NOT depend on postinstall running.

## Decision

### 1. Binary delivery via `optionalDependencies` (no postinstall)

Publish 5 per-platform npm packages, one per RID, each containing the prebuilt binary at the package root:

| Package | RID | Binary type |
|---|---|---|
| `@codegiveness/mssql-mcp-linux-x64` | `linux-x64` | self-contained |
| `@codegiveness/mssql-mcp-linux-arm64` | `linux-arm64` | self-contained |
| `@codegiveness/mssql-mcp-osx-x64` | `osx-x64` | self-contained |
| `@codegiveness/mssql-mcp-osx-arm64` | `osx-arm64` | self-contained |
| `@codegiveness/mssql-mcp-win-x64` | `win-x64` | framework-dependent (.NET 10 runtime required) |

Each per-platform package declares `os` and `cpu` fields so npm installs only the matching one:

```json
{
  "name": "@codegiveness/mssql-mcp-linux-x64",
  "version": "0.3.0",
  "os": ["linux"],
  "cpu": ["x64"],
  "files": ["mssql-mcp"]
}
```

The main package `@codegiveness/mssql-mcp` declares all 5 as `optionalDependencies` and has **no `postinstall` script** and **no `install.js`**:

```json
{
  "name": "@codegiveness/mssql-mcp",
  "version": "0.3.0",
  "bin": { "mssql-mcp": "bin/mssql-mcp.js" },
  "optionalDependencies": {
    "@codegiveness/mssql-mcp-linux-x64": "0.3.0",
    "@codegiveness/mssql-mcp-linux-arm64": "0.3.0",
    "@codegiveness/mssql-mcp-osx-x64": "0.3.0",
    "@codegiveness/mssql-mcp-osx-arm64": "0.3.0",
    "@codegiveness/mssql-mcp-win-x64": "0.3.0"
  },
  "scripts": {},
  "files": ["bin/mssql-mcp.js"]
}
```

npm installs the correct per-platform package as part of the normal dependency resolution — no lifecycle script involved. This works even when `--ignore-scripts` is set.

### 2. Two-tier shim with runtime self-heal

The `bin/mssql-mcp.js` shim (replacing the old `bin/mssql-mcp` Node shim) runs on every invocation. It resolves the binary in this order:

1. **Happy path — optional dep present.** Resolve `@codegiveness/mssql-mcp-<rid>/mssql-mcp` via `require.resolve`. If found, exec it.
2. **Self-heal path — optional dep absent.** Download the matching RID archive from GitHub Releases into `~/.mssql-mcp/bin/<version>/<rid>/`, verify SHA256 against the sidecar, extract, `chmod 755` (Unix), and exec. Subsequent invocations hit the cache — no network.

The self-heal path is the safety net for environments where optionalDeps are stripped (`--no-optional`, corporate npm mirrors). It is not the primary mechanism — the optionalDep is.

### 3. Cache location

Downloaded binaries cache at `~/.mssql-mcp/bin/<version>/<rid>/mssql-mcp` (Unix) or `mssql-mcp.exe` (Windows). Matches the codegraph precedent (`~/.codegraph/bundles/`). Survives reboots, predictable for users who need to inspect or clear it.

### 4. Self-heal controls

- **`MSSQL_MCP_NO_DOWNLOAD=1`** — disables the self-heal download entirely. When set and the optional dep is absent, the shim prints the manual download URL and `dotnet tool install` fallback, then exits non-zero. For locked-down environments where outbound network is blocked.
- **SHA256 verification** — the self-heal path verifies the archive hash against the `.sha256` sidecar, reusing the existing `parseChecksumFile` + `sha256Hex` logic from `install.js`.

### 5. Error message contract

Every failure mode prints: (1) the problem and RID, (2) the direct GitHub Releases URL for manual download, (3) the `dotnet tool install -g codegiveness.mssql-mcp` fallback. No dead ends. Three failure modes:

- **Unsupported platform** — no RID match. Print supported RIDs and the `dotnet tool` fallback.
- **Windows .NET 10 missing** — framework-dependent binary can't start. Print the runtime download URL and the `dotnet tool` fallback.
- **Self-heal download failed or disabled** — network error, 404, checksum mismatch, or `MSSQL_MCP_NO_DOWNLOAD=1`. Print the manual download URL and the `dotnet tool` fallback.

### 6. `install.js` deleted; `mssql-mcp-cli` deprecated

- `npm/install.js` is deleted. Its RID mapping, download, checksum, and extract logic moves into `bin/mssql-mcp.js` (the shim), augmented with the cache + self-heal path.
- The `postinstall` script is removed from `package.json`.
- `mssql-mcp-cli` (the old unscoped package) is deprecated on npm, not republished. Existing v0.2.0 stays installable for backward compatibility; the npm deprecation notice directs users to `@codegiveness/mssql-mcp`.

### 7. Release pipeline: single sequential publish job, main last

The existing build matrix produces 5 RID archives + checksums (unchanged). A new publish job (after the matrix) downloads all 5 archives, extracts each into a per-platform package directory, writes the per-platform `package.json` with matching `name`/`os`/`cpu`/`version`, and runs `npm publish` for each of the 5 per-platform packages, then publishes the main package last. Sequential, fail-fast. The main package publishes only after all 5 per-platform packages succeed, so users never see a main package whose optionalDeps can't resolve.

Publishing authentication uses npm Trusted Publishing (OIDC), not a stored `NPM_TOKEN`. The GitHub-hosted release job grants `id-token: write`, runs Node 24 and invokes the content-locked npm 12.2.3 CLI installed by `dotnet run --project tools/MssqlMcp.RepoTool -- install-npm-cli`. The installer verifies upstream source SHA-256 and dependency/engine equivalence, retains unchanged upstream package files, discards the unused bundled/development tree and installs `.config/npm-cli` production dependencies with SRI verification and lifecycle scripts disabled. Inspector/c8 remain independently locked in `.config/npm-tools`; both locks pass HIGH/CRITICAL scans before publication. This is an upstream source installation, not a byte-identical release tarball or hand-patched fork. Publishing preserves provenance, disabled lifecycle scripts, sequential platform-first/main-last ordering and the 0.x guard. Each of the six packages must authorize GitHub owner `codegiveness`, repository `mssql-mcp`, workflow `release.yml` and no environment restriction; linking a GitHub profile is insufficient. Account-owned browser/2FA approval must not be bypassed or replaced with a token. [npm Trusted Publishing requirements](https://docs.npmjs.com/trusted-publishers/).

Since [ADR-0037](0037-npm-staged-publishing.md), the job runs `npm stage publish` instead of `npm publish`, in the same order. The trusted publishers allow staging only, and a maintainer approves each staged package with 2FA, platform packages before the main package.

### 8. Windows: framework-dependent, honest failure

Windows (`win-x64`) retains the framework-dependent binary and .NET 10 runtime requirement. It is delivered through the `win-x64` optional dependency without postinstall. The shim detects a missing runtime and prints the runtime download URL plus the `dotnet tool install` fallback. ADR-0002 now selects managed SNI and explicitly excludes native SNI assets; framework-dependent publishing alone was not an effective licensing workaround.

## Considered Options

- **A. Bundle via optionalDependencies + shim self-heal ✅** — chosen. Industry-standard pattern (esbuild, playwright, codegraph). Eliminates the entire class of postinstall-didn't-run failures. Self-heal is a safety net for the minority case where optionalDeps are stripped. Cost: 6 npm packages per release instead of 1.
- **B. Lazy runtime download only (no optionalDeps)** — rejected. Trades one flaky moment (install) for another (first run). A stdio MCP server can't show download progress. Write-access to cache dir can fail in containers. No resilience gain over postinstall.
- **C. Keep postinstall, improve the error message** — rejected. Doesn't solve the `--ignore-scripts` case; just makes the failure prettier. Still fundamentally broken when GitHub Releases is unreachable at install time.
- **D. Bundle via optionalDependencies, no self-heal (single-tier)** — rejected. Not truly one-shot when optionalDeps are stripped. The self-heal path costs bounded complexity (existing install.js logic relocated) for high resilience.

## Consequences

- **`npx -y @codegiveness/mssql-mcp` works postinstall-free.** The binary arrives via npm's dependency resolution, not a lifecycle script. This is the core fix.
- **6 npm packages per release** instead of 1. The release pipeline gains a publish job that handles all 6 sequentially. Maintenance cost: one publish script, not a second codebase — the per-platform packages are just `package.json` + binary.
- **`install.js` is deleted.** Its logic is relocated into the shim. The smoke test (`npm/test.js`) is updated to test the shim's RID mapping and checksum logic instead of `install.js` exports.
- **`mssql-mcp-cli` is frozen at v0.2.0 and deprecated.** Existing users keep working; migration is opt-in via the npm deprecation notice.
- **ADR-0014's postinstall contract is superseded.** The "fail loudly, no fallback, no retry" contract is replaced by: optionalDep for the happy path, self-heal download with cache for the unhappy path, fail loudly only when both fail. The rest of ADR-0014 (tag-triggered release, CI on main, dual stability contract, graduation triggers) is untouched.
- **Windows is not one-shot.** The existing .NET 10 runtime dependency remains. The shim makes the failure honest and actionable. Native SNI is now excluded independently of self-contained/framework-dependent deployment; changing the Windows runtime distribution is outside this cutover.
- **Self-heal download can fail at runtime.** First run on a stripped-optionalDep environment does a network download. If that fails (air-gapped, proxy), the error message provides the manual download URL. `MSSQL_MCP_NO_DOWNLOAD=1` lets locked-down environments skip the attempt and fail immediately with guidance.
- **Cache at `~/.mssql-mcp/bin/`** is a new user-visible directory. Documented in README's Installation section. Users can clear it; the shim re-downloads on next run.

## Amendment 2026-11-19: Windows self-contained, runtime-missing path removed

`@codegiveness/mssql-mcp-win-x64` now carries a self-contained, single-file, untrimmed binary (ADR-0002), so Windows no longer depends on an installed .NET runtime. The shim's "Windows .NET missing" failure mode and `failWindowsDotNetMissing` are removed; a spawn error on Windows is reported like on any other platform. Sections 5 and 8 and the "Windows is not one-shot" consequence describe the earlier behavior. The `dotnet tool install` fallback remains in all other error messages and needs the .NET 11 runtime.

## Amendment 2026-11-19: reviewed glob/minimatch overrides in the npm runtime

npm 12.2.3 depends on `glob ^13.0.6` and `minimatch ^10.2.5`, which fall inside GHSA-3g3m-2fjr-6pw4 and GHSA-g3hv-75wg-m249, and no patched 13.x/10.x or newer npm release exists. `.config/npm-cli/package.json` therefore deviates from upstream in exactly these ranges: direct `glob ^14.0.6` and `minimatch ^11.0.10`, plus `overrides` that point every transitive copy at them (`$glob`, `$minimatch`; npm rejects a literal override that differs from a direct dependency). `.config/npm-tools/package.json` uses the same ranges as plain overrides. The installer's manifest check stays strict: version and engines must equal upstream, dependencies must equal upstream with only these two reviewed replacements, and `overrides` must be exactly the two entries. It fails with a review prompt when upstream changes either replaced range. Drop the overrides once npm ships patched ranges. Upstream `tar ^7.5.22` is deliberately not overridden: every 7.x release is affected by tar advisories fixed only in 8.x, but tar 8's web-stream API breaks `pacote`/`libnpmdiff` packing (npm/pacote#561 is open and no npm or pacote release supports it). `.config/npm-cli/.trivyignore` therefore records a time-boxed exception (expires 2027-02-28) for the 21 tar CVE IDs, honored only by dependency scans of that lock: the runtime only creates tarballs (`npm pack`, `npm stage publish`) and extracts self-built local tarballs, and its `npm ci` install extracts only sha512-integrity-pinned registry tarballs with `--ignore-scripts`. Remove the exception once pacote ships tar 8 (npm/pacote#561 merged) and the runtime moves to `tar >= 8.0.2`.

## Amendment 2026-12-24: the tar exception also covers Scorecard

OpenSSF Scorecard reports the same `tar` advisories, because it does not read `.trivyignore`. `.config/npm-cli/osv-scanner.toml` records the exception for it with the same reason and the same end date. It lists 22 advisories: the 21 of `.trivyignore`, and the moderate GHSA-p96f-8xj2-g85p, which also affects only the reading of archives. npm/pacote#561 was still open on this date. Remove both files together.

## Amendment 2026-12-23: promzard replaced by a stub in the npm runtime

npm 12.2.3 pulls in `promzard 4.0.0` through `init-package-json`. CVE-2026-127109 (GHSA-fc4x-77cm-c82f, high) affects it and no patched release exists; the upstream fix is npm/promzard#123. Only `npm init` uses the package, and this runtime runs only `pack`, `install --offline` and `stage publish`, none of which load it. `.config/npm-cli/package.json` therefore points `promzard` at the local `promzard-disabled` package, whose only code throws, so the vulnerable code is not installed. A `.trivyignore` entry would have kept it installed. The installer's manifest check accepts exactly this one added dependency and override. Remove the stub when the pinned npm ships a fixed `promzard`.
