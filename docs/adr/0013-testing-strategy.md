# Testing strategy: unit-only in CI, integration opt-in locally

Unit tests run on every push with zero external dependencies. Integration tests live in the repo tagged `[Trait("Category", "Integration")]` and skip unless `INTEGRATION=true` env var is set. The Guard safety claim rests on unit tests; transaction rollback (ADR-0007's backstop) is verified manually before each release.

## Test split

### Unit tests (always, CI)

| Surface | Cases | How |
|---|---|---|
| Guard AST validation | ~30 (every allow/deny: SELECT, WITH...SELECT, UPDATE, INSERT, DELETE, DROP, SELECT INTO, OPENROWSET, four-part names, DECLARE, EXECUTE, etc.) | `SqlGuard.Validate(sql)` pure function, no DB |
| Type coercion | ~15 (bigint→string, decimal→string, dates→ISO 8601, binary→base64, NULL→null, etc.) | Pure coercion function, no DB |
| Tool attribute wiring | ~10 (all 9 tools: `[McpServerTool]` present, `ReadOnly`/`Destructive` flags correct per mode, input schema shape) | Reflection, no DB |
| CLI arg parsing | ~5 | Parse args, verify options |
| Password obfuscation | ~3 | Regex replacement on log strings |
| Sentinel comment prefixing | ~2 | String prefix check |

Target: **~50-80 unit tests for v1**. Quality over quantity — every test proves a specific behavior.

### Integration tests (opt-in, local)

| Surface | How |
|---|---|
| `SqlExecutor` end-to-end | Real SQL Server, verify connection/timeout/retry/sentinel |
| Guard transaction rollback | INSERT in Restricted mode, verify row count 0 after |
| Discovery tools' SQL | Against real schema |
| Ops tools' DMV queries | Need real server with Query Store enabled |
| End-to-end MCP stdio roundtrip | Boot server, speak JSON-RPC over stdin/stdout pipes |

Tagged `[Trait("Category", "Integration")]`. Skipped unless `INTEGRATION=true` env var set. Require `MSSQL_CONNECTION_STRING` pointing at a real SQL Server.

## Integration DB

**Azure SQL Edge container** for local manual verification. Not in CI — arm64-incompatible, ~30s startup, ~1GB image. No cross-platform CI story justifies the flak.

## Considered Options

- **D. Skip integration tests in CI + Azure SQL Edge locally** ✅ — chosen
- A. Azure SQL Edge container in CI — rejected: arm64-incompatible, slow, flaky
- B. LocalDB — rejected: Windows-only, no cross-platform CI
- C. Real Azure SQL — rejected: cost, secrets, flakiness

## Consequences

- The Guard safety claim (ADR-0006) is fully covered by unit tests — AST allow/deny cases prove the validation logic without needing a DB.
- Transaction rollback (ADR-0007) is a backstop for AST misses, verified manually before each release. Not on every PR.
- A common failure mode is avoided: tests that require a live DB in `beforeAll`, test dead code, and have zero mocks. Our unit tests have no DB dependency and test the actual shipped code paths.
- xUnit's `[Trait]` filtering lets CI run `dotnet test --solution mssql-mcp.sln -- --filter-not-trait Category=Integration` cleanly through Microsoft Testing Platform.
- `global.json` selects Microsoft Testing Platform, required by xUnit.net 4 on the .NET 10 SDK.
- Test project graph mirrors production: `mssql-mcp.Core.Tests` → tests Core; `mssql-mcp.Tools.Tests` → tests Tools (with Core as transitive dep).

## 2026-11-19 amendment

The repository moved to .NET 11 (SDK 11.0.100). Microsoft Testing Platform remains selected in `global.json`; xUnit.v3 is 4.0.3 and `Microsoft.NET.Test.Sdk` is 18.12.0. The ".NET 10 SDK" wording above records the original decision.

## 2026-12-24 amendment: the MCP contract is pinned

`McpContractTests` starts the real server definition over an in-memory transport, without a database. It compares the instructions and every tool's name, description, parameters and hints with `tests/mssql-mcp.Tools.Tests/Contract/*.json`, once for each access mode. A difference fails the test, so a change that clients can see is always a reviewed change of these files.

`mcp-smoke` also runs a query through `execute_sql`. It accepts the path of a server executable, and CI uses that to speak MCP to the published, trimmed Linux binary against SQL Server. The approach follows the `InMemoryTransport` sample of [modelcontextprotocol/csharp-sdk](https://github.com/modelcontextprotocol/csharp-sdk/tree/main/samples/InMemoryTransport).
