# Security Posture

This page describes configured controls and their limits for mssql-mcp. Configuration is not proof that a workflow has run successfully or that a distribution artifact was attested. For vulnerability reporting, see [SECURITY.md](../SECURITY.md). For the current twelve Scorecard findings, evidence requirements, dependency-lock maintenance, and unresolved prerequisites, see [Security and quality follow-up](security-quality-follow-up.md).

## Runtime Guard

Restricted mode combines application-level checks with database permissions; it is not a substitute for a least-privilege SQL login:

1. **AST allowlist** — ScriptDom parses T-SQL before execution. Non-SELECT statements, SELECT-INTO and sequence-allocation expressions (`NEXT VALUE FOR`) are rejected, along with the existing dangerous reference constructs. Only the explicit Unrestricted mode bypasses the execution Guard; startup accepts only the two documented case-insensitive names, not numeric/combined enum values. Parser or policy defects remain possible.
2. **Rollback wrapper** — Guard-accepted SQL is wrapped in `BEGIN TRANSACTION ... ROLLBACK TRANSACTION`. This is defense in depth for transactional effects, not a SQL Server read-only authorization boundary. It cannot guarantee that arbitrary SQL, external side effects, or a Guard bypass are harmless. The operator must restrict the login's grants.
3. **Command timeout** — the default 30-second Restricted-mode command timeout limits command execution; it is not an end-to-end request deadline or a CPU/memory quota. Retries, network delays, and cleanup can extend elapsed time.
4. **Result budget** — `MSSQL_MAX_RESULT_BYTES` defaults to 10 MB; zero disables it. Query readers stop retaining rows using a conservative JSON byte estimate, and truncated results carry a notice. Oversized raw plans are refused with `PLAN_TOO_LARGE` instead of returning broken partial XML. The budget is not a strict process RSS ceiling: a single cell, provider buffers, metadata, plan acquisition, and serialization still allocate.

See [ADR-0006: Guard AST allowlist](adr/0006-guard-ast-allowlist.md) for the full design.

File logging rejects linked/reparse components in the active path, its ancestors and rotation archives before opening/moving files. Use a private server-owned directory: portable pre-open checks are not atomic against concurrent path replacement. The demonstrated linked-parent bypass was repaired; rejection of a dangling final link already worked on the exercised Linux/.NET 10 environment.

## Supply chain controls

| Control | Configuration and limits |
|---|---|
| GitHub Actions pinning | Workflow actions use full commit SHAs; updates still require review of the selected commit. |
| Container pinning | Docker SDK/runtime images and the CI SQL Edge image use registry digests; pinning does not establish that the image is vulnerability-free. |
| npm provenance | Release staging requests provenance with `npm stage publish --provenance`; consumers must verify the provenance of the actual published version. |
| npm staged publishing | Release CI can only stage npm versions. Each of the six packages stays uninstallable until the maintainer approves it with npm 2FA (ADR-0037). The trusted publishers' stage-only setting is configured on npmjs.com, outside the repository. |
| Dependency cooldown | Dependabot waits 7 days after an upstream release before proposing GitHub Actions, NuGet, Docker and npm tooling updates; security updates are not delayed. |
| NuGet Trusted Publishing | Release uses OIDC login to obtain a short-lived publishing credential. The NuGet.org trusted-publisher configuration is an external prerequisite. This is publishing authentication, **not package provenance**. |
| NuGet provenance | Deliberately unavailable for `.nupkg` under ADR-0019: NuGet.org repository signing changes the uploaded bytes. Do not describe this channel as provenance-attested. |
| Release archive and SBOM attestation | The release workflow requests attestations for archives, checksums, and the generated CycloneDX SBOM. A successful release run and verification of downloaded artifacts are required evidence. Checksums alone do not authenticate a compromised publisher. |
| Release provenance bundle | Since 0.6.2, the release workflow publishes the Sigstore bundle produced by `actions/attest` as the release asset `provenance.sigstore.json`, so archive, checksum and SBOM attestations can be verified offline with `gh attestation verify --bundle`. Releases v0.5.5–v0.6.1 had the bundle back-filled from their existing attestations; the bundle does not cover NuGet packages (ADR-0019). |
| Release gate | Since 0.6.2 (ADR-0038): `preflight` requires the release commit to be on `main` with every push-triggered required check green; `verify` reruns build, `dotnet format --verify-no-changes`, unit tests and live-SQL integration tests; only then does the publishing job run, in a GitHub `release` environment that requires an approving reviewer. A repository ruleset requests GitHub Copilot code review on pull requests to `main`; it is advisory, runs only when the owner's Copilot plan includes code review, and did not run on the 0.6.2 pull requests. Environment and ruleset settings live in repository settings and cannot be proven from source files. |
| License redistribution | Since 0.6.2, `LICENSE`, `THIRD-PARTY-NOTICES.md` and verbatim `LICENSES/*.txt` (.NET runtime, ModelContextProtocol SDK, SqlClient, ScriptDom) are packed in the NuGet tool package (with `SECURITY.md`), copied next to the binary in every self-contained archive and the container image, and included in the npm main and per-platform packages. This satisfies MIT/Apache-2.0 notice-retention duties for redistributed components; it is not a full legal audit (see [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md)). |
| OpenSSF Scorecard | The workflow uploads findings on `main` and weekly; the [live report](https://securityscorecards.dev/viewer/?raw=github.com/codegiveness/mssql-mcp) measures repository practices, not an absence of vulnerabilities. |

See [ADR-0019](adr/0019-nuget-provenance-skip-attestation-adopt-trusted-publishing.md), [ADR-0032](adr/0032-security-signaling-and-supply-chain-attestation.md) and [ADR-0037](adr/0037-npm-staged-publishing.md).

## Branch protection

ADR-0033 records required `build`/`validate` checks, admin enforcement, CODEOWNERS, stale-review dismissal, linear history, and blocked force pushes/deletion. These are repository settings and must be inspected in GitHub when assessing enforcement; source files alone cannot prove their live state.

The required approving-review count remains **0**, deliberately, for a solo-maintained repository. CODEOWNERS is not proof of independent review and a maintainer cannot independently approve their own change. Signed-commit enforcement is deferred. The Scorecard Code-Review finding remains a real limitation until a separate qualified reviewer participates and actual review history accumulates; no second-account rubber stamp is a remediation.

See [ADR-0033](adr/0033-branch-protection-posture-for-solo-maintained-project.md). This work does not authorize a 1.x release or change the zero-major publication policy.

## Secret scanning

GitHub repository API inspection for this follow-up reported secret scanning and push protection enabled, with **0 open secret-scanning alerts**. This is a point-in-time observation, not proof that every secret format is detectable or that previously leaked credentials are safe.

## Dependency management and static analysis

| Control | Configuration and evidence requirement |
|---|---|
| Dependabot | `.github/dependabot.yml` schedules dependency updates; repository API inspection reported security updates enabled and **0 open Dependabot vulnerability alerts**. |
| NuGet dependency locking | `Directory.Build.props` enables generated lock files, with separate per-RID locks for publish graphs. CI and release restore in locked mode; build/publish/pack reuse the restored graph. Commit real generated versions and content hashes, and verify all publish profiles before calling this complete. |
| .NET analyzers | `AnalysisLevel=latest-recommended` and warnings-as-errors are enabled. Six named analyzer rules remain suppressed under ADR-0020; this is not equivalent to running security-specific SAST. |
| NuGet restore audit | `Directory.Build.props` audits direct and transitive packages at every severity, and a finding stops the restore. A new advisory can therefore stop CI, the Docker build or a release without a code change. Update the package, or reference the fixed version of a transitive package directly in the affected project. Use `NuGetAuditSuppress` only for one advisory URL, with a comment that explains why it does not apply. |
| CodeQL SAST | `.github/workflows/codeql.yml` selects `security-and-quality` for C# and JavaScript/TypeScript, with SHA-pinned actions and locked C# dependencies. Repository-owned Python sources were removed in the C# tooling cutover; the npm launcher and its JavaScript consumer tests remain analyzed. The active [native CodeQL ruleset](https://github.com/codegiveness/mssql-mcp/rules/24351321) requires analysis and blocks HIGH/CRITICAL security alerts on `main`, without bypass actors. Historical full-SARIF finding dispositions remain recorded in the [follow-up](security-quality-follow-up.md#hosted-rollout-findings); they are not proof of a new workflow run. |
| Fuzzing | `.github/workflows/fuzz.yml` runs SharpFuzz/libFuzzer against instrumented ScriptDom and Guard, with a separate crash-detection probe. Scheduled campaigns run for 600 seconds; main-only cache writes retain data-only corpora for subsequent campaigns. Local long-campaign and corpus-reuse evidence is recorded in the follow-up; hosted cache persistence remains unverified. A November 2026 campaign found that deeply nested parentheses make ScriptDom backtrack for tens of seconds (a 438-byte input took 30 s of CPU), and repeating a deep statement multiplies the cost. Since 0.6.2 the Guard and the statement classifier tokenize first and refuse input (`nesting_too_deep`) that nests deeper than 32 or exceeds a total nesting-cost budget charged per nesting peak (`SqlNestingLimit`). In local and reviewer searches over pathological shapes, the slowest accepted input parsed in about 1 s; that bounds the shapes tested, not every possible input. Input length itself is not capped, so very large ordinary SQL still parses in time proportional to its size. |
| Property-based tests | Since 0.6.2, FsCheck properties in `tests/mssql-mcp.Core.Tests/GuardPropertyTests.cs` generate SQL text and assert Guard invariants (read-only query shapes are accepted, write/DDL statements are rejected wherever they hide, and the Guard never throws) with shrinking and a fixed replay seed, and run in the ordinary `build` job. They complement, and do not replace, the SharpFuzz campaigns above; they are a generated-input check, not proof that the Guard has no bypass. |
| Secret scanning | Content-pinned Gitleaks scans full committed history and SQL/container credential patterns, with redacted metadata and scoped synthetic-fixture exceptions. Detector positives, negatives, deleted history and ignored `.env` behavior were exercised. Optional GitHub non-provider scanning and validity checks still report disabled; do not equate a successful settings API response with activation. |
| Workflow auditing | Content-pinned zizmor, actionlint and ShellCheck run tokenlessly on PR code. Local and hosted audits passed after removing credential persistence, release cache poisoning and shell-expression hazards. |
| Endpoint and injection scanning | `security-scan endpoints` scans tracked executable/build surfaces (`.github/`, Dockerfiles, project/target build files, npm/package manifests, tooling/source scripts) for URLs and container registries outside the reviewed `.github/endpoint-allowlist.txt`, IPv4/IPv6 literals, pipe-to-shell downloads, base64 decode/execute patterns and known paste, tunnel, webhook and out-of-band hosts. Loopback, unspecified, RFC 5737/3849 documentation addresses, RFC 2606/6761 names and `localhost` are exempt; private and link-local addresses are flagged. Lockfiles may resolve only from `https://registry.npmjs.org` or `https://api.nuget.org`. Known exfiltration hosts stay flagged even if allowlisted. `security-scan endpoints --history` reports additions from all committed history (including reverted changes) without failing the build; a history hit is a review lead, not proof of compromise. Synthetic positives, reverted history, allowlist override and negatives are verified by `verify-detectors`. |
| Artifact vulnerability scanning | Content-pinned Trivy scans the actual Docker image, CycloneDX SBOM, Inspector/c8 lock and npm publisher runtime lock with fresh advisories, failing on HIGH/CRITICAL findings. Local and hosted scans passed, including both clean source-based npm runtime closures. Release scans precede publication; packaging dry-run does not establish registry/OIDC success. |
| Security regressions and coverage | Hosted PR CI passed 486 live SQL/Guard cases and the actual Inspector 2.9.0 stdio handshake (9 tools, 1 database, correct annotations). Uploaded source-level coverage measured production Core + Tools at 84.2% line / 80.1% branch, and targeted shim regressions at 85.9% branch. Coverage is scoped measurement, not a security guarantee. |

Strict branch protection was read back after the C# cutover with **14 required checks bound to GitHub Actions** and administrator enforcement enabled. Only the obsolete `Analyze (python)` requirement was removed; `build`, `validate`, C#/JavaScript analyses, `sharpfuzz`, `security-regressions`, `secrets`, `workflow-audit`, `artifact-audit`, Docker, npm packaging, native smoke, version consistency and release policy remain required. The native CodeQL HIGH/CRITICAL gate remains active with no bypass actors. New hosted executions must pass before the migration is merged; historical passing checks are not proof of this cutover.

## Security audits

| Date | Type | Report |
|---|---|---|
| 2026-07-22 | Pre-public | [docs/security-audits/2026-07-22-pre-public.md](security-audits/2026-07-22-pre-public.md) |
| 2026-07-24 | Post-hardening | [docs/security-audits/2026-07-24-post-hardening.md](security-audits/2026-07-24-post-hardening.md) |
| 2026-07-25 | Hardening batch | [docs/security-audits/2026-07-25-hardening-batch.md](security-audits/2026-07-25-hardening-batch.md) |

## Security hardening batch (2026-07-25)

The [2026-07-25 report](security-audits/2026-07-25-hardening-batch.md) records a focused sprint spanning the npm shim and core server, with inverted PoC tests and the then-current pre-push suite (437 unit tests, 10 checks). Those historical results are not evidence of today's branch or newly added workflow execution.

| Finding | Fix | PoC test |
|---|---|---|
| F1: extractTarGz path/symlink traversal | tar entry validation before extraction | `npm/poc-tests.js` PB3 |
| F2: Cross-DB authz gap | `HAS_DBACCESS(name) = 1` check in `ValidateDatabaseSql` | `tests/mssql-mcp.Tools.Tests/PocCrossDbAuthzTests.cs` CB1-CB4 |
| F3: FileLoggerProvider path traversal | Path validation (reject `..`, reject symlinks) | `tests/mssql-mcp.Core.Tests/PocLeakTests3.cs` PB2 |
| F5: npm cache poisoning | sha256 re-verify on cache hit | `npm/poc-tests.js` PB5 |
| F6: PasswordObfuscator partial leak | Regex rewrite (consume full value) | `tests/mssql-mcp.Core.Tests/PocObfuscationPartialLeakTests.cs` PA2-PA6 |
| F7: fetchUrl redirect host pinning | Allowlist (`github.com` + `*.githubusercontent.com`) | `npm/poc-tests.js` PB4 |

Behavior change: 6 discovery tools (`list_schemas`, `list_objects`, `get_object_details`, `analyze_indexes`, `get_top_queries`, `analyze_db_health`) now reject databases the SQL login cannot access because `ValidateDatabaseSql` requires `HAS_DBACCESS(name) = 1`. The error message is unchanged, so no client parsing logic needs to change.

See [ADR-0035: Security hardening batch](adr/0035-security-hardening-batch.md) for full details.

## CODEOWNERS

[.github/CODEOWNERS](../.github/CODEOWNERS) assigns `@codegiveness` (the maintainer's GitHub account; no team exists) to every path, with extra precision for the Guard, ADRs, workflows, and npm distribution. Code-owner review is not required by branch rules (`require_code_owner_reviews` is false) because a solo maintainer cannot approve their own change, so CODEOWNERS only requests review and does not establish independent review for maintainer-authored changes.

## OpenSSF Best Practices

Submission at [bestpractices.dev](https://bestpractices.dev/) remains a manual human task. [Issue #68](https://github.com/codegiveness/mssql-mcp/issues/68) is historical self-assessment work, not evidence of a granted badge. The [self-assessment](./ossf-best-practices-self-assessment.md) must be checked against actual controls before a human submits it; until the external service grants a badge, the CII-Best-Practices finding remains unresolved.

## Threat model

mssql-mcp sits between an AI agent and a SQL Server. The trust boundaries are:

1. **Agent → Server** (MCP stdio) — the agent sends tool calls as JSON-RPC over stdin/stdout.
2. **Server → SQL Server** (SqlClient TCP) — the server opens a pooled connection using the operator-provided connection string.
3. **Operator → Server** (CLI/env config) — the operator configures the server via environment variables and CLI flags at startup.

| Threat | Mitigation | Residual risk |
|--------|------------|---------------|
| Destructive SQL by agent | AST allowlist and rollback wrapper in Restricted mode; least-privilege SQL grants | Parser/Guard defects, nontransactional effects, external side effects, or excessive grants can defeat application-level protection. |
| Credential leak to agent/logs | Password-pattern redaction at error/log boundaries | Redaction covers recognized connection-string syntax, not every secret or encoding. Novel formats, new error paths, SQL text, and runtime memory can expose secrets. |
| Cross-DB read by agent | Least-privilege SQL login; discovery `database` parameters checked for existence, online/multi-user state, and `HAS_DBACCESS` | These checks do not restrict a login already authorized to read sensitive data or implement table/row authorization. |
| Supply-chain tampering | SHA-pinned actions/images, locked NuGet graphs, archive checksums, requested npm/archive provenance, generated SBOM | NuGet provenance is absent; compromised maintainers, tools, registries, or source dependencies remain trust risks. Each artifact's evidence must be verified. |
| Unrestricted mode misuse | Explicit opt-in; destructive tool hints communicate intent | Hints are not authorization. Unrestricted execution commits changes within the login's SQL Server permissions. |
| Result size DoS | Conservative reader budget, response truncation notice, refusal of oversized raw XML plans | No strict RSS/CPU bound; individual values, provider buffers, metadata, and parsing/serialization can still be large. A zero budget disables protection. |
| Query timeout DoS | Configurable command timeout and cancellation handling | Command timeout is not a total request deadline; retries, parsing, memory pressure, network behavior, and SQL Server work can consume additional resources. |

See the [security audit reports](security-audits/) for detailed findings (AHD-1 through AHD-3) and their resolutions.
