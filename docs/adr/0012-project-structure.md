# Project structure: multi-project layered

Three-project solution separating pure logic (Core), MCP tool surface (Tools), and application wiring (App). Core has no MCP SDK dependency, making the Guard and SQL execution layer testable in isolation — the highest-value test surface, since Guard correctness is the safety claim of the whole project.

## Layout

```
mssql-mcp/
├── mssql-mcp.sln
├── src/
│   ├── mssql-mcp.Core/           # Guard, SqlExecutor, types — no MCP deps
│   │   ├── Configuration/
│   │   │   ├── AccessMode.cs
│   │   │   ├── CliDispatch.cs
│   │   │   ├── CliDispatchResult.cs
│   │   │   └── MssqlMcpOptions.cs
│   │   ├── Guard/
│   │   │   ├── IGuard.cs
│   │   │   └── SqlGuard.cs
│   │   ├── Logging/
│   │   │   ├── FileLoggerProvider.cs
│   │   │   ├── LoggingSetup.cs
│   │   │   ├── LogLevelParser.cs
│   │   │   ├── PasswordObfuscatingLoggerProvider.cs
│   │   │   └── PasswordObfuscator.cs
│   │   ├── ConnectionValidator.cs
│   │   ├── ISqlExecutor.cs
│   │   ├── SqlExecutor.cs
│   │   ├── SqlHelpers.cs
│   │   ├── StatementClassifier.cs
│   │   ├── TypeCoercion.cs
│   │   └── mssql-mcp.Core.csproj
│   ├── mssql-mcp.Tools/          # [McpServerTool] classes — refs Core + MCP SDK
│   │   ├── Json/
│   │   │   ├── DtoRecords.cs
│   │   │   └── McpJsonContext.cs
│   │   ├── DatabaseTools.cs      # list_databases, list_schemas, list_objects, get_object_details
│   │   ├── SqlTools.cs           # execute_sql, explain_query
│   │   ├── OpsTools.cs           # analyze_indexes, get_top_queries, analyze_db_health
│   │   ├── PlanTools.cs          # execution plan parsing helpers
│   │   ├── ToolErrors.cs         # shared error DTOs
│   │   └── mssql-mcp.Tools.csproj
│   └── mssql-mcp/                # Program.cs, DI, npm wrapper entrypoint
│       ├── Program.cs
│       ├── mssql-mcp.csproj      # Packable as dotnet tool package
│       └── (no appsettings.json — config is env vars + CLI flags per ADR-0015)
├── tests/
│   ├── mssql-mcp.Core.Tests/
│   └── mssql-mcp.Tools.Tests/
├── npm/                          # npm wrapper package (Node shim + per-platform optionalDependencies)
│   ├── package.json
│   ├── bin/mssql-mcp.js          # Permanent entry point — resolves per-platform binary
│   ├── platforms/                # Per-platform packages (populated by release pipeline)
│   │   ├── linux-x64/
│   │   ├── linux-arm64/
│   │   ├── osx-x64/
│   │   ├── osx-arm64/
│   │   └── win-x64/
│   └── test.js                   # Shim smoke test
└── docs/adr/
```

## Project graph

```
mssql-mcp.Core  ←── mssql-mcp.Tools  ←── mssql-mcp (App)
                     [McpServerTool]       [Program.cs, DI, npm shim]
```

- **Core**: `Microsoft.Data.SqlClient`, `Microsoft.SqlServer.TransactSql.ScriptDom`, `Microsoft.Extensions.Options`. No MCP SDK. No `Microsoft.Extensions.Hosting`.
- **Tools**: `ModelContextProtocol` (ADR-0008), `mssql-mcp.Core`. Tool classes only — no business logic, no SQL execution.
- **App**: `Microsoft.Extensions.Hosting`, `mssql-mcp.Tools`, `mssql-mcp.Core`. DI wiring, logging setup, stdio transport, CLI arg parsing, npm entrypoint.

## Amendment 2026-12-24: server definition in Tools

The services, the nine tool registrations, their annotations and the server instructions moved from `Program.cs` to `McpServerSetup.AddMssqlMcpServer` in `mssql-mcp.Tools`. The app keeps the command line, logging and the stdio transport. Tests can therefore start the same server definition over an in-memory transport.

## Naming

- Solution: `mssql-mcp.sln` (root)
- Projects: `mssql-mcp.Core`, `mssql-mcp.Tools`, `mssql-mcp` (App — no suffix, matches NuGet/dotnet-tool package name)
- Test projects: `mssql-mcp.Core.Tests`, `mssql-mcp.Tools.Tests`
- Test framework: **xUnit** (matches MCP SDK's own tests, Microsoft's ASP.NET Core / EF Core tests, dominant in .NET 2026)
- npm package: `mssql-mcp` (matches dotnet tool name for cross-channel consistency)
- GitHub repo: `mssql-mcp`

## Considered Options

- **B. Multi-project layered** ✅ — chosen
- A. Single-project flat — rejected: forces Guard tests to drag in MCP SDK; dead-code risk (untracked utility files accumulate); weaker signal of intent for public OSS
- C. Single-project + npm subdir only — rejected: same problems as A

## Consequences

- Core tests instantiate `SqlGuard` and `SqlExecutor` directly — no MCP transport, no stdio, no hosting. Fastest, highest-signal test loop.
- Tools tests verify `[McpServerTool]` attribute wiring and input schema shape — can use the SDK's `McpServerTool` introspection without booting a full server.
- Cross-project references enforce wiring at compile time — if a Core type (e.g., `SqlGuard`) isn't referenced by Tools or App, the build fails. Prevents dead-code accumulation structurally.
- Three `.csproj` files (~30 lines of XML total) is the cost. Negligible.
- If we ever swap the MCP SDK (ADR-0008 v2 upgrade), blast radius is one project (Tools).

## Repository tooling cutover

Maintainer-directed C# maximization moves repository-owned checks and orchestration into
the nonshipping `tools/MssqlMcp.RepoTool` console project, with behavioral regressions in
`tests/MssqlMcp.RepoTool.Tests`. Both are registered in the solution. The tool has no
application-project dependency and does not inherit SqlClient's native-SNI package reference.
This permits policy checks and authoritative version stamping before server compilation.

Run `dotnet run --project tools/MssqlMcp.RepoTool -- <command> [arguments]`. The commands own
release policy, version consistency/stamping, redistribution, README validation, combined
coverage summaries, pinned security/npm installation, scanner orchestration, official
Inspector smoke coordination, and native fuzz campaigns. The former JS/Python/Bash scripts
are removed without compatibility aliases.

Retain the npm JavaScript launcher and consumer tests: recovery must work before the .NET
binary exists. Retain the official Inspector, upstream npm, security auditors, SharpFuzz,
and libFuzzer as external engines. YAML/JSON/XML/Dockerfile/SQL remain native data/configuration.
This changes the repository maintenance interface, not the MCP server/tool surface or the
existing npm bootstrap, Windows runtime, and publication contracts.

