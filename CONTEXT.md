# mssql-mcp

A Model Context Protocol (MCP) server for Microsoft SQL Server, built in C#/.NET 11. Lets AI agents (Claude Desktop, Cursor, etc.) safely query and interact with SQL Server databases through a controlled tool surface.

## Language

**Access Mode**:
The server's safety posture, selected at startup via `--access-mode`. **Restricted** = read-only with layered validation (default). **Unrestricted** = full DML/DDL access (opt-in).
_Avoid_: read-write mode, safe mode, permission level

**Restricted Mode**:
Default access mode. SQL execution is gated by the Guard: AST allowlist validation, read-only transaction enforcement, command timeout, and byte-size transport safety net. All tools carry `readOnlyHint=True`.
_Avoid_: read-only mode, safe mode

**Unrestricted Mode**:
Opt-in access mode (`--access-mode unrestricted`). Permits DML and DDL via `execute_sql` (same tool, different Guard behavior). Destructive operations carry `destructiveHint=True`.
_Avoid_: admin mode, full access mode

**Guard**:
The multi-layer safety validation applied to SQL in Restricted mode. Four layers: (1) T-SQL AST allowlist via ScriptDom (Visitor-based, iterates all batches and nested statements), (2) read-only transaction enforcement (`BEGIN TRAN ... ROLLBACK`), (3) command timeout (default 30s), (4) byte-size transport safety net (default 10 MB, truncate with notice).
_Avoid_: validator, safety filter, SQL checker

**Agent**:
The MCP client (Claude Desktop, Cursor, Windsurf, etc.) that calls the server's tools. The server never initiates communication.
_Avoid_: client, user, caller (use "Agent" for the MCP client; "end user" for the human who installed the server)

**Tool**:
A single MCP method the Agent can call. Each tool has a name, input schema (JSON Schema), and returns a `CallToolResult`. Tools are discovered by the Agent at connection time.
_Avoid_: function, method, endpoint, action

**Content**:
One item inside a `CallToolResult`. The MCP spec defines `TextContent`, `ImageContent`, `AudioContent`, and `EmbeddedResource`. We use `TextContent` exclusively in the current 0.x tool surface — structured data is JSON-encoded inside the text.
_Avoid_: payload, response body, message

**Configuration Precedence**:
Rule for resolving runtime config values: CLI flag (if present) > env var > hardcoded default. The single exception is `MSSQL_CONNECTION_STRING`, which takes precedence over the `--connection-string` flag because secrets live in env, not argv.
_Avoid_: override chain, config hierarchy

**Onboarding Surface**:
The set of artifacts a first-time user touches to go from "heard about it" to "agent returns a query result." Four layers, in order: install one-liner, harness-specific config snippet, verify-it-works command, troubleshooting/FAQ. A repo "feels instant" when all four layers exist and the first two are copy-pasteable with zero reading.
_Avoid_: DX, user experience, getting started

**Zero-Config Proof Command**:
A command that proves the install succeeded without requiring any configuration. Must exit 0 on a clean machine with only the tool itself installed. Distinct from a connection validator (which proves the DB wiring and therefore requires a connection string). A command that needs configuration to succeed must not appear in the hero position of the README — it belongs after the configuration step. The test: "can the dumbest user who reads nothing else paste this and see success?" If no, it's in the wrong section.
_Avoid_: smoke test, health check, install verify

**Harness**:
An MCP client application that hosts the server and drives tool calls (Claude Desktop, Cursor, Windsurf, Cline, Continue, Zed, VS Code, Codex CLI, opencode, etc.). Distinguished from the Agent (the AI) and the end user (the human). The server is harness-agnostic over stdio, but each harness has its own config file format and location.
_Avoid_: client, host, editor (use "Harness" for the MCP client app; "Agent" for the AI inside it)

**Postinstall-Independent Install**:
An install path that produces a working binary even when npm's `postinstall` lifecycle script is skipped (via `--ignore-scripts`, corporate config, or npx cache quirks). Achieved by bundling the native binary inside platform-specific npm packages declared as `optionalDependencies`, so npm itself installs the correct binary for the host platform with no lifecycle script involvement. The reference benchmark is `npx -y @colbymchenry/codegraph` working on a clean machine with only Node installed and `ignore-scripts=true`.
_Avoid_: reliable install, robust install

**Harness Verification Record**:
The historical per-harness artifact required by ADR-0022: config file paths per OS, log locations, and successful MCP connection indicators. The mandatory six-record publication gate is retired by [ADR-0036](docs/adr/0036-continue-zero-major-releases.md). A record is evidence only when actually collected; current snippets and troubleshooting paths are examples, not claims that those records exist. User-reported production use with Oh My Pi and OpenCode is distinct from automated stdio proof and does not certify six other harnesses, dated usage logs, or specific client/OS/configuration versions.
_Avoid_: harness test, client checklist

**Unknown-Argument Dispatch**:
The `Program.cs` code path that runs before `MssqlMcpOptions.Parse()` and handles commands that do not need a connection string: `--version` (print version, exit 0), `--help`/`-h` (print usage, exit 0), and any unrecognized argument (print usage with error prefix, exit 1). Without this dispatch, unknown arguments fall through to `Parse()`, which throws a connection-string error — confusing because the user wasn't trying to start the server. See ADR-0031.
_Avoid_: arg parser, command router, CLI dispatcher

**Security Posture**:
The consolidated supply-chain and process evidence that proves the server is safe to adopt, distinct from the runtime Guard mechanics (which are described in the README's Security section and the Guard glossary entry). The posture is collected in `docs/security-posture.md` and links to: OpenSSF Scorecard (live score + badge), OpenSSF Best Practices (self-assessed checklist badge), SBOM (CycloneDX artifact on each Release), security audit reports (`docs/security-audits/`), SECURITY.md (vulnerability reporting process), branch protection + CODEOWNERS enforcement, and Trusted Publishing + provenance attestation. An adopter doing due diligence reads the posture doc; an agent using the server relies on the Guard.
_Avoid_: security policy, security section, security audit (use "Security Posture" for the consolidated evidence page; "SECURITY.md" for the vulnerability reporting policy; "security audit" for a point-in-time audit report)

**SBOM**:
Software Bill of Materials — a machine-readable inventory of every dependency in the build, produced as a CycloneDX `.bom.json` artifact. Generated in CI by `cyclonedx-dotnet` from `mssql-mcp.slnx`, attested via `actions/attest@v4` on each GitHub Release, and attached as a Release asset. Adopters feed it into vulnerability scanners (Dependency-Track, Grype). Distinct from GitHub's dependency graph (which is UI-only and not an artifact). See ADR-0032.
_Avoid_: dependency list, dependency graph, manifest

## Release Workflow

**Release**:
A versioned cut of the repo, tagged `v0.Y.Z` (optionally with a SemVer prerelease suffix), published to NuGet, npm, and GitHub Releases. Releases continue in 0.x; major versions >= 1 are blocked for both automatic and manual publication by the C# repository tool's `check-release-policy` command. ADR-0036 retires the v1 RC/promotion path and 30-day calendar, not the Guard, security, distribution, or pre-push controls. Old launch issues #1/#11/#20/#22/#34 are retired milestones, not completed original tests.
_Avoid_: deploy, ship (as a noun), publish (use for the per-registry push)

**Manifest**:
The single file `.release-please-manifest.json` holding the canonical version string. All other version references derive from it.
_Avoid_: version file, config (too generic)

**Version stamp**:
A literal version string embedded in a tracked file (`mssql-mcp.csproj`, `npm/package.json`, all five `npm/platforms/<rid>/package.json` files, or `server.json`). Stamps are derivatives of the Manifest; they must always match it.
_Avoid_: version literal, version marker

**Stamp** (verb):
To write the canonical version into tracked files. `dotnet run --project tools/MssqlMcp.RepoTool -- sync-all-stamps` synchronizes the csproj, main npm version and optional dependencies, all five platform npm versions, and server.json before a release build. Run it after a manifest change when preparing committed stamps as well.
_Avoid_: bump (reserved for the act of incrementing the version), write (too generic)

**Release PR**:
The auto-generated pull request from release-please that bumps the Manifest and `CHANGELOG.md`. Merging it creates the tag; the C# repository tool's `sync-all-stamps` command synchronizes derivative stamps before release builds. A manifest/stamp mismatch in a working branch must be settled before the normal consistency/pre-push check passes.
_Avoid_: version PR, bump PR

**Consistency check**:
The CI workflow (`version-consistency.yml`) and local C# command (`dotnet run --project tools/MssqlMcp.RepoTool -- check-version-consistency`) that verify every version stamp matches the Manifest. Runs on every PR and every push to `main`.
_Avoid_: version lint, version validation (too vague)

**Bootstrap SHA**:
The commit hash (`2458379`) after which release-please begins scanning for release-relevant commits. Set in `.github/release-please-config.json`. All commits at or before this SHA are treated as already released.
_Avoid_: starting commit, baseline

**Release policy check**:
The reusable C# repository tool's `check-release-policy` gate: validate the manifest before release-please, validate generated tags before dispatch, and validate the manifest plus selected pushed/manual tag before artifact production or publication. The policy CI job also checks bot-generated release PRs. `bump-minor-pre-major: true` steers normal automatic bumps within 0.x but is not the security boundary; the validator rejects forced majors and malformed input. See [ADR-0036](docs/adr/0036-continue-zero-major-releases.md).
_Avoid_: graduation gate, promotion clock (retired requirements)
