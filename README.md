# mssql-mcp

<!-- mcp-name: io.github.codegiveness/mssql-mcp -->
<img src="docs/assets/social-preview.png" width="640" alt="mssql-mcp: an MCP server in C#/.NET that gives your AI assistant Microsoft SQL Server tools to list databases, inspect schemas and run read-only SQL with AST validation and transaction rollback; installs with npx or as a .NET tool on Linux, macOS and Windows.">

[![CI](https://github.com/codegiveness/mssql-mcp/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/codegiveness/mssql-mcp/actions/workflows/ci.yml)
[![GitHub release](https://img.shields.io/github/v/release/codegiveness/mssql-mcp)](https://github.com/codegiveness/mssql-mcp/releases)
[![NuGet](https://img.shields.io/nuget/v/codegiveness.mssql-mcp?logo=nuget)](https://www.nuget.org/packages/codegiveness.mssql-mcp)
[![npm (scoped)](https://img.shields.io/npm/v/@codegiveness/mssql-mcp?logo=npm)](https://www.npmjs.com/package/@codegiveness/mssql-mcp)
[![.NET](https://img.shields.io/badge/.NET-11-blue)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/github/license/codegiveness/mssql-mcp)](./LICENSE)
[![OpenSSF Scorecard](https://api.scorecard.dev/projects/github.com/codegiveness/mssql-mcp/badge)](https://scorecard.dev/viewer/?uri=github.com/codegiveness/mssql-mcp)
[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/15156/badge)](https://www.bestpractices.dev/en/projects/15156)
[![SBOM](https://img.shields.io/badge/SBOM-CycloneDX-blue)](./docs/security-posture.md#supply-chain-controls)
[![Security Policy](https://img.shields.io/badge/Security-Policy-blue)](./SECURITY.md)

An MCP server that lets AI agents safely query Microsoft SQL Server — read-only by default, with AST validation, transaction rollback, and timeouts.

> **Security & trust.** The server runs in **Restricted mode** (read-only) by default. Provide a **least-privilege connection string** — a SQL login that can only SELECT from the databases you want the agent to see. Secrets are passed via the `MSSQL_CONNECTION_STRING` environment variable, never command-line arguments. See [SECURITY.md](./SECURITY.md) and [docs/security-posture.md](./docs/security-posture.md) for the full security posture (OpenSSF Scorecard, SBOM, branch protection, supply-chain attestation).

## Contents

- [Quick start](#quick-start)
- [Installation](#installation)
  - [Platform matrix](#platform-matrix)
  - [How the binary is delivered](#how-the-binary-is-delivered)
  - [Docker](#docker)
  - [Windows note](#windows-note)
- [Supported clients](#supported-clients)
- [Validate it works](#validate-it-works)
- [Why this exists](#why-this-exists)
- [Access modes](#access-modes)
- [Tools](#tools)
- [Examples](#examples)
- [Authentication](#authentication)
- [Configuration](#configuration)
  - [CLI reference](#cli-reference)
- [Troubleshooting](#troubleshooting)
- [Security](#security)
- [Development](#development)
- [Trademarks & licensing](#trademarks--licensing)
- [Contributing](#contributing)
- [Stability](#stability)
- [Architecture & decisions](#architecture--decisions)

## Quick start

**1. Verify the binary runs on your machine.**

macOS / Linux / Windows:

```bash
npx -y @codegiveness/mssql-mcp --version
```

Alternatively, install the .NET tool (requires the [.NET 11 runtime](https://dotnet.microsoft.com/download)):

```bash
dotnet tool install -g codegiveness.mssql-mcp
mssql-mcp --version
```

You should see the mssql-mcp version printed. If it prints, the install is good. If it fails, see [Troubleshooting](#troubleshooting).

**2. Add the server to your MCP client.**

For example, a Claude Desktop configuration uses `~/Library/Application Support/Claude/claude_desktop_config.json` (macOS) or `%APPDATA%\Claude\claude_desktop_config.json` (Windows). This is a configuration example, not a recorded manual verification; confirm the location/schema for your client version:

```jsonc
{
  "mcpServers": {
    "mssql-mcp": {
      "command": "npx",
      "args": ["-y", "@codegiveness/mssql-mcp"],
      "env": {
        "MSSQL_CONNECTION_STRING": "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
      }
    }
  }
}
```

Replace every `<...>` placeholder with your real SQL Server details. For other clients, see [Supported clients](#supported-clients) below.

**3. Validate the connection.**

```bash
npx -y @codegiveness/mssql-mcp --validate
```

Prints `[startup] Connection validated successfully.` — you're done. See [Validate it works](#validate-it-works) for what to do if it fails.

## Installation

The Quick start above covers the common path. This section covers platform details, Docker, and Windows-specific notes.

### Platform matrix

| RID | Self-contained | Archive | Notes |
|---|---|---|---|
| `linux-x64` | yes | `.tar.gz` | `npx -y @codegiveness/mssql-mcp` just works |
| `linux-arm64` | yes | `.tar.gz` | `npx -y @codegiveness/mssql-mcp` just works |
| `osx-x64` | yes | `.tar.gz` | Intel Macs |
| `osx-arm64` | yes | `.tar.gz` | Apple Silicon |
| `win-x64` | yes | `.zip` | Single-file, untrimmed; no .NET runtime required |

The x64 builds need a processor with the x86-64-v2 instruction set (SSE4.2 and POPCNT), which .NET 11 [requires](https://learn.microsoft.com/en-us/dotnet/core/compatibility/jit/11/minimum-hardware-requirements). See [Server stops at startup on an old or virtual CPU](#server-stops-at-startup-on-an-old-or-virtual-cpu).

All platforms use managed SNI; native SNI assets are explicitly excluded from every archive and the NuGet tool package. Windows selects SqlClient's [managed networking switch](https://github.com/dotnet/SqlClient/blob/v7.1.2/BUILDGUIDE.md#using-managed-sni-on-windows). The `dotnet tool install` package is framework-dependent and requires the .NET 11 runtime. See [Architecture & decisions](#architecture--decisions).

The Entra authentication extension was removed from unreleased builds because its
native broker dependency prohibits redistribution. SQL password and Windows
Integrated Authentication remain supported; `Authentication=Active Directory ...`
modes are no longer supported. See [Authentication](#authentication).

### How the binary is delivered

The npm package uses per-platform `optionalDependencies` (`@codegiveness/mssql-mcp-<rid>`) — npm's dependency resolution installs the matching package automatically, no `postinstall` script involved. This works even with `--ignore-scripts`.

The shim (`npm/bin/mssql-mcp.js`) runs on every invocation:

1. Resolves the per-platform optional dependency via `require.resolve` and execs the binary directly (happy path).
2. If the optional dependency is absent (`--no-optional`, corporate mirrors), checks the cache at `~/.mssql-mcp/bin/<version>/<rid>/`. If cached, execs it.
3. If not cached, downloads the flat archive from the matching GitHub Release, verifies the `.sha256` sidecar, extracts, `chmod 755` (Unix), caches, and execs. Set `MSSQL_MCP_NO_DOWNLOAD=1` to skip the download attempt.

Every failure mode prints the RID, the GitHub Releases URL for manual download, and the `dotnet tool install -g codegiveness.mssql-mcp` fallback.

### Docker

A `Dockerfile` is included for containerized deployments (Linux x64, self-contained):

```bash
docker build -t mssql-mcp .
docker run --rm -e MSSQL_CONNECTION_STRING="Server=...;Database=...;User Id=...;Password=...;Encrypt=True;TrustServerCertificate=True;" mssql-mcp --validate
```

To point your MCP client at the Docker image, use `docker` as the command:

```jsonc
{
  "mcpServers": {
    "mssql-mcp": {
      "command": "docker",
      "args": ["run", "--rm", "-i", "-e", "MSSQL_CONNECTION_STRING", "mssql-mcp"],
      "env": {
        "MSSQL_CONNECTION_STRING": "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
      }
    }
  }
}
```

The `-i` flag keeps stdin open for the MCP stdio transport. The image must be built first: `docker build -t mssql-mcp .`

### Windows note

`npx -y @codegiveness/mssql-mcp` on Windows delivers a self-contained single-file build via `optionalDependencies`; no .NET runtime needs to be installed. Alternatively, install the .NET tool, which requires the .NET 11 runtime:

```bash
dotnet tool install -g codegiveness.mssql-mcp
```

## Supported clients

mssql-mcp uses MCP over stdio and is designed to work with compatible **harnesses** (MCP client applications). The user reports successful production use with **Oh My Pi** and **OpenCode**. This is user-reported evidence, not a dated 30-day usage log or a recorded verification of specific OS versions, client versions, configuration paths, or logs.

**Evidence limits:** the automated [MCP stdio smoke check](./AGENTS.md#mcp-stdio-smoke-test--mandatory) exercises initialization, tool discovery, and a real SQL Server tool call. It does not verify each GUI harness. In particular, the six historical examples—Claude Desktop, Cursor, VS Code/Copilot, Windsurf, Cline/Roo Code, and Continue—are **configuration examples, not claimed manually verified integrations**. The other snippets below are examples as well. Confirm your installed client's current configuration schema and file location, then replace the `<...>` placeholders with your SQL Server details. Manual six-harness verification is no longer a release gate; see [ADR-0036](./docs/adr/0036-continue-zero-major-releases.md).

The placeholder connection string used throughout is:

```text
Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;
```

> **Windows / dotnet tool users:** If you installed via `dotnet tool install -g codegiveness.mssql-mcp`, replace `"command": "npx"` and `"args": ["-y", "@codegiveness/mssql-mcp"]` with `"command": "mssql-mcp"` (no `args`) in any snippet below.

### Claude Desktop

Edit `~/Library/Application Support/Claude/claude_desktop_config.json` (macOS) or `%APPDATA%\Claude\claude_desktop_config.json` (Windows):

```jsonc
{
  "mcpServers": {
    "mssql-mcp": {
      "command": "npx",
      "args": ["-y", "@codegiveness/mssql-mcp"],
      "env": {
        "MSSQL_CONNECTION_STRING": "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
      }
    }
  }
}
```

### Claude Code

Edit `~/.claude.json` (user-level) or `.mcp.json` in your project root:

```jsonc
{
  "mcpServers": {
    "mssql-mcp": {
      "command": "npx",
      "args": ["-y", "@codegiveness/mssql-mcp"],
      "env": {
        "MSSQL_CONNECTION_STRING": "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
      }
    }
  }
}
```

### Cursor

Edit `~/.cursor/mcp.json` (macOS/Linux) or `%USERPROFILE%\.cursor\mcp.json` (Windows):

```jsonc
{
  "mcpServers": {
    "mssql-mcp": {
      "command": "npx",
      "args": ["-y", "@codegiveness/mssql-mcp"],
      "env": {
        "MSSQL_CONNECTION_STRING": "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
      }
    }
  }
}
```

### VS Code / GitHub Copilot

Edit `.vscode/mcp.json` in your workspace (or `~/.vscode/mcp.json` for global):

```jsonc
{
  "mcpServers": {
    "mssql-mcp": {
      "command": "npx",
      "args": ["-y", "@codegiveness/mssql-mcp"],
      "env": {
        "MSSQL_CONNECTION_STRING": "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
      }
    }
  }
}
```

### Windsurf

Edit `~/.codeium/windsurf/mcp_config.json`:

```jsonc
{
  "mcpServers": {
    "mssql-mcp": {
      "command": "npx",
      "args": ["-y", "@codegiveness/mssql-mcp"],
      "env": {
        "MSSQL_CONNECTION_STRING": "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
      }
    }
  }
}
```

### Cline / Roo Code

Edit `~/Library/Application Support/Code/User/globalStorage/saoudrizwan.claude-dev/settings/cline_mcp_settings.json` (VS Code extension path):

```jsonc
{
  "mcpServers": {
    "mssql-mcp": {
      "command": "npx",
      "args": ["-y", "@codegiveness/mssql-mcp"],
      "env": {
        "MSSQL_CONNECTION_STRING": "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
      }
    }
  }
}
```

### Continue

Edit `~/.continue/config.json`:

```jsonc
{
  "mcpServers": {
    "mssql-mcp": {
      "command": "npx",
      "args": ["-y", "@codegiveness/mssql-mcp"],
      "env": {
        "MSSQL_CONNECTION_STRING": "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
      }
    }
  }
}
```

### OpenCode

Edit `~/.config/opencode/opencode.json` (user-level) or `opencode.json` in your project root. opencode uses a `"mcp"` key (not `"mcpServers"`), `"command"` as an array, and `"environment"` (not `"env"`):

```text
{
  "mcp": {
    "mssql-mcp": {
      "type": "local",
      "command": ["npx", "-y", "@codegiveness/mssql-mcp"],
      "enabled": true,
      "environment": {
        "MSSQL_CONNECTION_STRING": "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
      }
    }
  }
}
```

### Codex CLI

Edit `~/.codex/config.toml`:

```toml
[mcp_servers.mssql-mcp]
command = "npx"
args = ["-y", "@codegiveness/mssql-mcp"]

[mcp_servers.mssql-mcp.env]
MSSQL_CONNECTION_STRING = "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
```

### Gemini CLI

Edit `~/.gemini/settings.json`:

```jsonc
{
  "mcpServers": {
    "mssql-mcp": {
      "command": "npx",
      "args": ["-y", "@codegiveness/mssql-mcp"],
      "env": {
        "MSSQL_CONNECTION_STRING": "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
      }
    }
  }
}
```

### Antigravity IDE

Edit `~/.gemini/antigravity/mcp_config.json`:

```jsonc
{
  "mcpServers": {
    "mssql-mcp": {
      "command": "npx",
      "args": ["-y", "@codegiveness/mssql-mcp"],
      "env": {
        "MSSQL_CONNECTION_STRING": "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
      }
    }
  }
}
```

### Hermes Agent

Edit `~/.hermes/config.yaml`:

```yaml
mcp_servers:
  mssql-mcp:
    command: npx
    args:
      - "-y"
      - "@codegiveness/mssql-mcp"
    env:
      MSSQL_CONNECTION_STRING: "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
```

### Kiro

Edit `~/.kiro/settings/mcp.json`:

```jsonc
{
  "mcpServers": {
    "mssql-mcp": {
      "command": "npx",
      "args": ["-y", "@codegiveness/mssql-mcp"],
      "env": {
        "MSSQL_CONNECTION_STRING": "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
      }
    }
  }
}
```

### Zed

Edit `~/.config/zed/settings.json` (macOS/Linux) or `%APPDATA%\Zed\settings.json` (Windows). The `mssql-mcp` server goes under `assistant.mcp_servers`:

```text
{
  "assistant": {
    "mcp_servers": {
      "mssql-mcp": {
        "command": "npx",
        "args": ["-y", "@codegiveness/mssql-mcp"],
        "env": {
          "MSSQL_CONNECTION_STRING": "Server=<your-server>;Database=<your-database>;User Id=<your-username>;Password=<your-password>;Encrypt=True;TrustServerCertificate=True;"
        }
      }
    }
  }
}
```

## Validate it works

After adding the config, run `--validate` from your terminal. This proves the server can start and connect to SQL Server — without needing the harness at all:

```bash
npx -y @codegiveness/mssql-mcp --validate
```

**What success looks like:**

```
[startup] Connection validated successfully.
```

Exit code 0. The binary runs, the connection string is valid, and SQL Server accepted it.

**What failure looks like:**

```
[startup] Connection validation failed [tag]: <obfuscated error>
```

Exit code 1. The `tag` tells you the category:

| Tag | Meaning | Next step |
|---|---|---|
| `timeout` | Server didn't respond in time | Check the hostname/port, firewall rules, and that SQL Server accepts TCP connections. |
| `connection` | Network-level failure (refused, DNS, etc.) | Verify the `Server=` value, that SQL Server is running, and that port 1433 (or your custom port) is reachable. |
| `auth` | Login failed | Double-check `User Id` and `Password`, or the Windows identity and database grants for Integrated Authentication. |
| `certificate` | TLS/SSL handshake failed | See [Troubleshooting: connection / login failed](#connection-failed--login-failed) below — usually `TrustServerCertificate=True` is needed for self-signed certs. |

If `--validate` passes but your harness can't see the server, the problem is in the harness config — see [Troubleshooting: agent can't see the server](#agent-cant-see-the-server).

## Why this exists

`mssql-mcp` gives AI agents a small, well-typed tool surface backed by AST validation, rollback wrappers, timeouts, and a byte-size transport safety net. Use a least-privilege SQL login: application checks are not a database authorization boundary.

| Feature | mssql-mcp |
|---|---|
| Guardrails | AST validation + transaction rollback |
| Destructive SQL | Rejected by the Guard by default |
| Tool surface | 9 typed tools |
| Transport safety | Byte-size limit on stdio |
| Language | C#/.NET 11 |
| Target DB | SQL Server |

## Access modes

mssql-mcp ships in two modes, selected at startup via `--access-mode` or `MSSQL_ACCESS_MODE`. Only the case-insensitive names `restricted` and `unrestricted` are accepted; numeric and combined enum values are rejected:

- **Restricted (default)** — read-only. The Guard enforces an AST allowlist, wraps every query in `BEGIN TRAN ... ROLLBACK`, applies a per-query command timeout, and truncates oversized results with a notice. All tools carry `readOnlyHint=true`. This is the mode to use with AI agents.
- **Unrestricted (opt-in)** — full DML/DDL via `execute_sql`. The Guard is bypassed for `execute_sql`, destructive operations carry `destructiveHint=true`, and the default query timeout is unlimited. Use this only when the human operator has explicitly authorized schema changes or writes. `explain_query` is still Guarded in both modes (it never executes the query).

```bash
mssql-mcp --access-mode unrestricted
# or
MSSQL_ACCESS_MODE=unrestricted mssql-mcp
```

## Tools

Nine tools, all `readOnlyHint=true` in Restricted mode. `execute_sql` gains `destructiveHint=true` in Unrestricted mode.

| Tool | Description |
|---|---|
| `list_databases` | List all databases with an `is_current` flag (system DBs excluded). |
| `list_schemas` | List schemas in the current or specified database. |
| `list_objects` | List tables/views/procedures/functions with schema, type, and limit filters (default 1000). |
| `get_object_details` | Return columns, parameters, indexes, and triggers for a specific object. |
| `execute_sql` | Execute a T-SQL batch. SELECT in Restricted; DML/DDL in Unrestricted. |
| `explain_query` | Show the execution plan summary (or raw XML) without executing the query. |
| `analyze_indexes` | Missing-index analysis from `sys.dm_db_missing_index_*` DMVs (workload-wide or per-query). |
| `get_top_queries` | Top queries by CPU/duration/reads from `sys.dm_exec_query_stats`. |
| `analyze_db_health` | Summary health check: size, VLFs, fragmentation, stats staleness, blocking. |

For full input schemas and return shapes, see [ADR-0016](./docs/adr/0016-tool-input-schemas.md).

<details>
<summary>Tool parameters and return shapes</summary>

### list_databases

| Parameter | Type | Required | Default | Description |
|---|---|---|---|---|
| _(none)_ | | | | |

Returns: JSON array of `{name, is_current}` objects (system DBs excluded).

### list_schemas

| Parameter | Type | Required | Default | Description |
|---|---|---|---|---|
| `database` | string | no | current db | Database to list schemas in (cross-DB-validated) |

Returns: JSON array of `{name, schema_id}` objects.

### list_objects

| Parameter | Type | Required | Default | Max | Description |
|---|---|---|---|---|---|
| `database` | string | no | current db | — | Cross-DB-validated |
| `schema` | string | no | all | — | Filter by schema name |
| `type` | enum | no | all | — | `TABLE`, `VIEW`, `PROCEDURE`, `FUNCTION` |
| `limit` | int | no | 1000 | 5000 | Protects agent context window |
| `search` | string | no | all | — | Text the name must contain; literal, not a `LIKE` pattern |

Returns: JSON array of `{name, schema, type}` objects. Truncation notice prepended if limit hit.

### get_object_details

| Parameter | Type | Required | Default | Description |
|---|---|---|---|---|
| `database` | string | no | current db | Cross-DB-validated |
| `schema` | string | **yes** | | |
| `name` | string | **yes** | | |
| `type` | enum | no | auto | Same enum as `list_objects` |
| `section` | enum | no | none | `foreign_keys`, `constraints` or `definition` |

Returns: Columns, parameters, indexes, and triggers for the object. Returns `OBJECT_NOT_FOUND` error if no match.

With `section`, returns only that section:

- `foreign_keys` (tables): one row per column pair, `outgoing` and `incoming`, with both tables, the delete and update actions, and whether the key is disabled or untrusted.
- `constraints` (tables): primary key, unique, check and default constraints, one row per key column.
- `definition` (views, procedures, functions): the SQL text. If SQL Server withholds it (encrypted or CLR module, or no `VIEW DEFINITION` permission), `definition` is `null` and `note` says so.

### execute_sql

| Parameter | Type | Required | Description |
|---|---|---|---|
| `sql` | string | **yes** | Single T-SQL batch. Guard validates in Restricted mode. |

Returns: JSON array of row objects (SELECT) or status objects (DML/DDL in Unrestricted mode).

When `execute_sql` or `explain_query` SQL names a wrong column or table, the `SQL` error also carries the real names, so the next query can be correct without a separate metadata call:

- **Wrong column (`SQL207`):** `available_columns.tables` lists `schema`, `table` and `columns` of the table that the alias or table name refers to, or of every table in scope when the column has no qualifier. At most 8 tables, 100 columns per table and about 4 KB of names.
- **Wrong table (`SQL208`):** `similar_relations.relations` lists the `schema` and `name` of up to 10 existing tables, views and synonyms with the same or a similar name, closest first.

```json
{"error":"SQL","code":"SQL207","message":"Invalid column name 'id'.","severity":16,"line":3,"procedure":"","available_columns":{"tables":[{"schema":"dbo","table":"Feature","columns":["feature_id","title"],"truncated":false}],"truncated":false}}
```

`truncated` is `true` where a list was cut. Only names visible to the SQL login appear. The fields are left out when the table is not certain (for example a CTE, derived table, function, temporary table, linked server or `MERGE`), when the error comes from inside a procedure, function, view or trigger, when nothing similar exists, and when the lookup fails or exceeds about 1.5 seconds. Successful queries run no lookup.

### explain_query

| Parameter | Type | Required | Default | Description |
|---|---|---|---|---|
| `sql` | string | **yes** | | The query to get an execution plan for |
| `format` | enum | no | `summary` | `summary` or `xml` |

Returns: `summary` — JSON object with estimated cost, missing indexes, warnings, top 5 ops. `xml` — raw SHOWPLAN_XML. Never executes the query.

### analyze_indexes

| Parameter | Type | Required | Default | Description |
|---|---|---|---|---|
| `database` | string | no | current db | Cross-DB-validated |
| `query` | string | no | none | If provided, per-query analysis; if omitted, workload-wide |

Returns: JSON array of missing-index recommendations from `sys.dm_db_missing_index_*` DMVs.

### get_top_queries

| Parameter | Type | Required | Default | Max | Description |
|---|---|---|---|---|---|
| `database` | string | no | current db | — | Cross-DB-validated |
| `order_by` | enum | no | `avg_cpu` | — | `avg_cpu`, `total_cpu`, `avg_duration`, `total_duration`, `total_logical_reads`, `execution_count` |
| `limit` | int | no | 10 | 100 | |

Returns: JSON array of top queries from `sys.dm_exec_query_stats`.

### analyze_db_health

| Parameter | Type | Required | Default | Description |
|---|---|---|---|---|
| `database` | string | no | current db | Cross-DB-validated |

Returns: JSON array of 5 summary objects (size, VLF count, fragmentation, stats staleness, blocking).

</details>

## Examples

### list_databases

Agent calls:

```json
{"method": "tools/call", "params": {"name": "list_databases"}}
```

Server returns:

```json
[
  {"name": "mydb", "is_current": true},
  {"name": "reporting", "is_current": false}
]
```

### execute_sql

Agent calls:

```json
{"method": "tools/call", "params": {"name": "execute_sql", "arguments": {"sql": "SELECT TOP 5 id, name FROM Users"}}}
```

Server returns:

```json
[
  {"id": 1, "name": "Alice"},
  {"id": 2, "name": "Bob"},
  {"id": 3, "name": "Carol"},
  {"id": 4, "name": "Dave"},
  {"id": 5, "name": "Eve"}
]
```

### explain_query

Agent calls:

```json
{"method": "tools/call", "params": {"name": "explain_query", "arguments": {"sql": "SELECT * FROM Orders WHERE customer_id = 42"}}}
```

Server returns:

```json
{
  "estimatedTotalCost": 0.0033,
  "missingIndexes": [],
  "warnings": [],
  "topOperations": [
    {"operation": "Index Seek", "estimatedCost": 0.0033, "estimatedRows": 1, "object": "AppDb.dbo.Orders.PK_Orders"}
  ]
}
```

### analyze_db_health

Agent calls:

```json
{"method": "tools/call", "params": {"name": "analyze_db_health", "arguments": {"database": "mydb"}}}
```

Server returns:

```json
[
  {"check": "database_size", "size_mb": 2048, "log_mb": 256},
  {"check": "vlf", "vlf_count": 24},
  {"check": "index_fragmentation", "total_indexes": 150, "fragmented_gt_30pct": 12, "worst": "dbo.Orders (87%)"},
  {"check": "stats_staleness", "total_stats": 150, "stale_gt_7d": 3, "max_staleness_days": 14},
  {"check": "blocking", "blocked_sessions": 0}
]
```

## Authentication

mssql-mcp uses the connection string you provide — it does not authenticate on its own. The connection string determines the auth mode.

### SQL Server authentication (username + password)

```text
Server=tcp:myserver.database.windows.net,1433;Database=mydb;User Id=sqladmin;Password=YourStrong!Passw0rd;Encrypt=True;TrustServerCertificate=False;
```

### Windows Integrated Authentication

On Windows, `Integrated Security=True` uses the running process's Windows credentials:

```text
Server=myserver;Database=mydb;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;
```

This does not work from the self-contained Linux/macOS npm binary (no SSPI). For cross-platform, use SQL authentication.

### Microsoft Entra ID — no longer supported

The application no longer includes `Microsoft.Data.SqlClient.Extensions.Azure`.
Its supported versions pull in `Microsoft.Identity.Client.NativeInterop`, whose
packaged license prohibits redistribution. Removing that integration avoids
shipping the restricted component without downgrading SqlClient security fixes.

Connection strings using `Authentication=Active Directory ...` no longer work,
including Default, Managed Identity, Service Principal, Interactive, and Device
Code Flow. Configure SQL authentication instead, or Windows Integrated
Authentication on Windows. The application does not acquire Entra tokens or
provide a replacement credential chain.

## Configuration

All runtime parameters are configurable via environment variable. Precedence: CLI flag (if present) > env var > hardcoded default. The single exception is `MSSQL_CONNECTION_STRING`, which takes precedence over `--connection-string` because secrets live in env, not argv.

| Env var | Default | CLI flag | Purpose |
|---|---|---|---|
| `MSSQL_CONNECTION_STRING` | (none — required) | `--connection-string` (env wins) | SQL Server connection string |
| `MSSQL_ACCESS_MODE` | `restricted` | `--access-mode` | `restricted` or `unrestricted` |
| `MSSQL_QUERY_TIMEOUT` | `30` (restricted), `0` (unrestricted) | `--query-timeout` | Per-query command timeout in seconds; `0` = unlimited |
| `MSSQL_LOG_LEVEL` | `info` | `--log-level` | `trace` / `debug` / `info` / `warning` / `error` / `critical` |
| `MSSQL_LOG_FILE` | (stderr only) | (none) | Optional file path for log output |
| `MSSQL_LOG_FILE_MAX_BYTES` | `52428800` (50 MB) | (none) | Byte threshold for active file rotation per ADR-0030; `0` disables rotation |
| `MSSQL_LOG_FILE_MAX_ROLLS` | `3` | (none) | Number of archived files (`<path>.1`..`<path>.{n}`) retained per ADR-0030 |
| `MSSQL_MAX_RESULT_BYTES` | `10485760` (10 MB) | (none) | Result byte-size safety net; `0` disables |
| `MSSQL_RETRY_COUNT` | `3` | (none) | Transient-failure retry count (after first attempt), for connections and read-only queries |
| `MSSQL_RETRY_WRITES` | `false` | `--retry-writes` | Also repeat batches that write after a transient failure such as a deadlock. Statements that already committed run again |
| `MSSQL_RETRY_INTERVAL` | `2` seconds | (none) | Min backoff for transient retries |
| `MSSQL_RETRY_INTERVAL_MAX` | `10` seconds | (none) | Max backoff for transient retries |

> **Connection pooling:** The server does not override SqlClient pool settings. Each operation owns and disposes its reader, command, and pooled connection; concurrent MCP requests can use separate connections. Set `Max Pool Size` and `Connection Lifetime` in `MSSQL_CONNECTION_STRING` when needed. The query timeout is a command timeout, not a bound on total request duration, pool waits, or retries. SHOWPLAN session cleanup has an independent five-second cooperative cancellation budget, including when the query timeout is unlimited; failed cleanup discards the affected pool.

Invalid values fail fast at startup with a clear `[startup]` error naming the var, the invalid value, and the accepted range. Unknown env vars are ignored (forward compatibility).

### CLI reference

`mssql-mcp --help` prints the full usage block:

```text
Usage: mssql-mcp [options]
  (no args)              Start the MCP stdio server (default)
  --version              Print version and exit
  --help, -h             Print this help and exit
  --validate             Test the SQL Server connection and exit
  --connection-string    SQL Server connection string (env: MSSQL_CONNECTION_STRING)
  --access-mode          restricted | unrestricted (default: restricted, env: MSSQL_ACCESS_MODE)
  --query-timeout        Per-query timeout in seconds (default: 30, env: MSSQL_QUERY_TIMEOUT)
  --log-level            trace | debug | info | warning | error | critical (default: info, env: MSSQL_LOG_LEVEL)
  --retry-writes         Repeat a write batch after a transient failure; can write twice (default: false, env: MSSQL_RETRY_WRITES)

To update mssql-mcp:
  npm install -g @codegiveness/mssql-mcp@latest
  # or
  dotnet tool update -g codegiveness.mssql-mcp
```

## Troubleshooting

### Agent can't see the server

Symptom: your harness (Claude Desktop, Cursor, etc.) doesn't list `mssql-mcp` in its tools, or the agent says it can't find the server.

Diagnosis steps:

1. **Check the config file path.** Each harness looks for config in a specific location — see the examples under [Supported clients](#supported-clients) and confirm against your installed client's documentation. A wrong path means the harness never reads your config.
2. **Check JSON syntax.** A missing comma, trailing comma, or unescaped quote silently breaks the config. Paste your JSON into a linter (e.g. `python -m json.tool config.json`) to check.
3. **Restart the harness.** Most harnesses read config only at startup. Fully quit (not just minimize) and reopen.
4. **Check that `npx` is on the harness's PATH.** Some harnesses don't inherit your shell's PATH. If `npx` isn't found, use the absolute path (run `which npx` to find it) or switch to `dotnet tool install` and use `"command": "mssql-mcp"`.
5. **Check harness logs** — see [Per-harness log locations](#per-harness-log-locations) below.

### Server stops at startup on an old or virtual CPU

Symptom: the server exits at once with `The current CPU is missing one or more of the baseline instruction sets`.

The x64 builds need x86-64-v2 (SSE4.2 and POPCNT). In a virtual machine, choose a CPU model that exposes these instructions, for example the host CPU model instead of a generic one. A physical processor without them cannot run this version.

### Connection failed / login failed

Symptom: `--validate` prints `[startup] Connection validation failed [connection]: ...` or `[startup] Connection validation failed [auth]: ...`.

Common fixes:

- **`Encrypt=True` is required.** Modern SqlClient defaults to `Encrypt=True`. If your server uses a self-signed certificate (common for on-prem SQL Server), also add `TrustServerCertificate=True`. Without it you'll see a `certificate` tag error:
  ```text
  [startup] Connection validation failed [certificate]: The certificate chain was issued by an authority that is not trusted.
  ```
  Fix: add `TrustServerCertificate=True` to the connection string. For production Azure SQL, use `TrustServerCertificate=False` with a valid server certificate.

- **Login failed (`auth` tag).** Verify the `User Id` and `Password`. For Azure SQL, the username is usually `admin@server` (not `domain\user`). For on-prem SQL Server, check that SQL Server Authentication is enabled (it's off by default — enable it in SSMS > Server Properties > Security).

- **Connection refused (`connection` tag).** Check that:
  - The `Server` hostname is correct and resolvable.
  - SQL Server is running and accepts TCP connections (check `SQL Server Configuration Manager` > `Protocols for <instance>` > `TCP/IP` = Enabled).
  - Port 1433 (or your custom port) is reachable: `telnet <server> 1433` or `nc -zv <server> 1433`.
  - Firewall rules allow the connection.

- **Timeout (`timeout` tag).** The default connection timeout is 15 seconds. If your server is slow or far away, add `Connect Timeout=30` to the connection string.

### npm self-heal download failed

Symptom: The npm package's optional dependency for your platform wasn't installed (corporate mirror, `--no-optional`, etc.), and the shim's fallback download from GitHub Releases failed.

The shim prints the RID, the GitHub Releases URL, and the fallback command. Manual fix:

1. Download the archive for your platform from the [GitHub Releases page](https://github.com/codegiveness/mssql-mcp/releases) (look for `mssql-mcp-<version>-<rid>.tar.gz` or `.zip`).
2. Extract it and note the path to the `mssql-mcp` (or `mssql-mcp.exe`) binary.
3. Option A — cache it where the shim expects:
   ```bash
   mkdir -p ~/.mssql-mcp/bin/<version>/<rid>
   # Copy the extracted binary there, then:
   npx -y @codegiveness/mssql-mcp --version
   ```
   Replace `<rid>` with your platform RID from the [platform matrix](#platform-matrix) (e.g. `linux-x64`, `osx-arm64`).
4. Option B — use `dotnet tool install -g codegiveness.mssql-mcp` as the fallback (cross-platform, no download needed from GitHub Releases).
5. To skip the download attempt entirely, set `MSSQL_MCP_NO_DOWNLOAD=1` in the environment. The shim will fail immediately instead of trying to download.

### Per-harness log locations

When a harness fails to start the server, check its logs. The locations below are troubleshooting examples, not collected manual-verification records; paths and UI labels may vary by client version and operating system:

| Harness | Log location |
|---|---|
| Claude Desktop | macOS: `~/Library/Logs/Claude/mcp*.log`. Windows: `%APPDATA%\Claude\logs\mcp*.log` |
| Claude Code | `~/.claude/logs/` (or run `claude --mcp-debug`) |
| Cursor | `~/.cursor/logs/` or Developer Tools (Help > Open Developer Tools) |
| VS Code / Copilot | Output panel (View > Output > select "MCP" or "GitHub Copilot") |
| Windsurf | `~/.codeium/windsurf/logs/` |
| Cline / Roo Code | VS Code Output panel (select "Cline" or "Roo Code") |
| Continue | `~/.continue/logs/` |
| opencode | `~/.local/share/opencode/log/` |
| Codex CLI | `~/.codex/log/` |
| Gemini CLI | `~/.gemini/logs/` or run with `GEMINI_LOG=debug` |
| Antigravity IDE | `~/.gemini/antigravity/logs/` |
| Hermes Agent | `~/.hermes/logs/` |
| Kiro | `~/.kiro/logs/` |
| Zed | `~/.local/share/zed/logs/` (or `~/.cache/zed/logs/`) |

> **Tip:** The server writes all its own logging to **stderr**. stdout is reserved for the MCP JSON-RPC protocol. If a harness captures stderr, you'll see `[startup]` messages and `[tool]` execution logs there. You can also set `MSSQL_LOG_FILE=/tmp/mssql-mcp.log` to write logs to a file for easier debugging.

## Security

### Default is read-only

In Restricted mode (the default), every `execute_sql` call is wrapped in `BEGIN TRAN ... ROLLBACK`. Even if an agent crafts a destructive statement, the Guard rejects it before it reaches SQL Server, and even if the Guard allowed it, the transaction would roll back. Defense in depth.

### Guard layers

The Guard applies four layers of validation in Restricted mode:

1. **AST allowlist** — ScriptDom parses T-SQL; a visitor rejects non-SELECT statements and targeted dangerous constructs including `INTO`, `NEXT VALUE FOR`, `OPENROWSET(BULK)`, `EXECUTE`, DDL and DML.
2. **Rollback wrapper** — accepted queries run inside `BEGIN TRAN ... ROLLBACK`. This defends against transactional effects, not arbitrary nontransactional/external effects or a Guard bypass. SQL grants remain the authorization boundary.
3. **Command timeout** — default 30s in Restricted mode; limits command execution, not total request duration or resource usage.
4. **Byte-size safety net** — results over 10 MB (configurable) are truncated with a notice appended, so an agent's context window isn't blown out.

### Transaction rollback

In Unrestricted mode, the transaction wrapper is removed — that's what makes DML/DDL work. `explain_query` is still Guarded in both modes because it uses `SET SHOWPLAN_XML ON` and never executes the query.

### Reporting vulnerabilities

See [SECURITY.md](./SECURITY.md). Do not open a public issue for security vulnerabilities — use GitHub's private vulnerability reporting.

## Development

### Prerequisites

- [.NET SDK 11.0.101](https://dotnet.microsoft.com/download/dotnet/11.0), pinned by `global.json`; stable patch roll-forward only, no previews
- Git
- (Optional) Docker — for integration tests against SQL Server
- Node 24 LTS or a compatible current release — for the locked Inspector/coverage tooling; the npm distribution shim itself supports Node 18+

### Build and test

```bash
git clone https://github.com/codegiveness/mssql-mcp.git
cd mssql-mcp
dotnet restore mssql-mcp.slnx
dotnet build mssql-mcp.slnx
dotnet test --solution mssql-mcp.slnx -- --filter-not-trait Category=Integration
```

Unit tests exclude the opt-in SQL integration cases. Load `.env` before local tests or `--validate`; keep it untracked.

### Integration tests (requires live SQL Server)

```bash
# Start an isolated SQL Server container
docker run -e "ACCEPT_EULA=1" -e 'MSSQL_SA_PASSWORD=YourStrong!Passw0rd' \
  -p 1433:1433 --name mssql-test -d mcr.microsoft.com/mssql/server:2022-latest

# Wait about 30 seconds for the server, then create a user database
docker exec mssql-test /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P 'YourStrong!Passw0rd' -C -b -Q 'CREATE DATABASE McpTest;'

# Run integration tests
INTEGRATION=true MSSQL_CONNECTION_STRING='Server=localhost;Database=McpTest;User Id=sa;Password=YourStrong!Passw0rd;Encrypt=True;TrustServerCertificate=True;' dotnet test --solution mssql-mcp.slnx
```

Integration tests are tagged `[Trait("Category", "Integration")]` and skipped by default.

### npm smoke test

```bash
node npm/test.js
```

Verifies the shim (`bin/mssql-mcp.js`) parses, the RID mapping returns expected values for known platforms, and the checksum parser handles bare and `sha256sum`-formatted sidecar files. The real integration test is `npm pack && npm install --ignore-scripts` on each platform.

### Release policy checks

```bash
dotnet run --project tools/MssqlMcp.RepoTool -- check-release-policy --manifest
dotnet run --project tools/MssqlMcp.RepoTool -- check-version-consistency
dotnet test --project tests/MssqlMcp.RepoTool.Tests
```

The first command admits only a canonical 0.x version. The deterministic tests exercise valid 0.x tags, blocked majors (including v1 RCs), malformed tags, and the real manual-dispatch/manifest entrypoints without creating a release. CI applies the same guard to release PRs, automatic release-please releases, tag pushes, and manual dispatch before artifact publication.

Version consistency includes the main npm package's optional dependencies **and all five platform package manifests**, as well as the csproj and server.json. After a canonical manifest change, `dotnet run --project tools/MssqlMcp.RepoTool -- sync-all-stamps` synchronizes all these derivatives before release builds or preparing committed stamps. A stale platform version can otherwise make a local npm package install resolve a different registry version.

### .NET baseline and tooling boundaries

The server, SQL execution, Guard, configuration, logging, and serialization run in
C# 15 on `net11.0`. SDK 11.0.101 / runtime 11.0.1 are the latest stable .NET 11
releases verified against [Microsoft's release metadata](https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json).
Package versions are centralized in `Directory.Packages.props`; committed lockfiles
cover portable builds and all six publish profiles. CI reads the same `global.json`,
and Docker pins both SDK and runtime-dependency images by digest.
**Redistribution guard:** the Azure authentication extension and its restricted
`Microsoft.Identity.Client.NativeInterop` graph were removed with owner approval.
Entra authentication is no longer supported; SQL password and Windows Integrated
remain. `dotnet run --project tools/MssqlMcp.RepoTool -- check-redistribution` admits the broker-free graph
and continues to fail closed if that dependency is reintroduced.
Release runs the guard before producing/publishing artifacts; CI applies it
before NuGet/npm uploads. Native Windows SNI assets are explicitly excluded too.
See [Third-Party Notices](THIRD-PARTY-NOTICES.md). This guard does not establish
general license compliance.


Repository-owned release checks, version stamping, README validation, coverage reporting,
content-pinned tool installation, security scanning, Inspector smoke orchestration, and fuzz
coordination are C# in `tools/MssqlMcp.RepoTool`. This nonshipping console project has no
application-project dependency, so release stamps can be synchronized before server builds.
Its behavioral regressions live in `tests/MssqlMcp.RepoTool.Tests`.

Node remains necessary for the npm/npx launcher, its JavaScript consumer tests, the official
MCP Inspector, and upstream npm publishing. Security auditors and native fuzz engines remain
independent external tools; C# coordinates them rather than replacing their verification.
Workflow YAML, JSON manifests, project XML, Docker instructions, and SQL fuzz inputs retain
their native formats. There are no repository-owned Python or standalone Bash scripts.

```bash
dotnet run --project tools/MssqlMcp.RepoTool -- --help
dotnet run --project tools/MssqlMcp.RepoTool -- install-security-tools gitleaks zizmor actionlint shellcheck trivy
dotnet run --project tools/MssqlMcp.RepoTool -- install-npm-cli
dotnet run --project tools/MssqlMcp.RepoTool -- security-scan verify-detectors --reports artifacts/security/detectors
dotnet run --project tools/MssqlMcp.RepoTool -- security-scan workflows --reports artifacts/security/workflows
dotnet run --project tools/MssqlMcp.RepoTool -- run-fuzz /tmp/mssql-mcp-fuzz-proof 60
```

Scanner installation retains reviewed Linux x64 binaries and SHA-256 pins. npm installation
uses native cache storage for symlinks and preserves the locked production dependency tree
with lifecycle scripts disabled. Set `TMPDIR` to a private native-disk directory if the host's
temporary filesystem is quota-constrained. Fuzzing still requires clang++/libFuzzer and curl.
The smoke loads ordinary `.env` assignments without executing shell expressions; an exported
`MSSQL_CONNECTION_STRING` takes precedence.

```bash
# Build first so the smoke exercises current source, not an older local executable.
dotnet build mssql-mcp.slnx
dotnet run --project tools/MssqlMcp.RepoTool -- mcp-smoke
```

The smoke checks a real stdio handshake, nine-tool discovery, a successful
`list_databases` result, and idempotency annotations. Detailed modernization measurements
and verification limits are recorded in [the engineering evidence](docs/security-quality-follow-up.md).

### Project layout

```
mssql-mcp.slnx
src/
  mssql-mcp.Core/       # Guard, SqlExecutor, Options — no MCP deps
  mssql-mcp.Tools/      # 9 tool classes with [McpServerTool]
  mssql-mcp/            # App: Program.cs, DI, stdio, CLI, npm entrypoint
tests/
  mssql-mcp.Core.Tests/ # Guard AST validation, type coercion, etc.
  MssqlMcp.RepoTool.Tests/ # Release, archive, scanner, smoke-response, and corpus boundaries
  mssql-mcp.Tools.Tests/ # Tool attribute wiring, schema tests
tools/MssqlMcp.RepoTool/ # Nonshipping C# repository tooling; no application references
fuzz/mssql-mcp.Fuzz/    # SharpFuzz target for ScriptDom and Guard
npm/                    # npm package: bin shim + per-platform packages + smoke test
docs/adr/               # Architectural Decision Records
```

See [CONTRIBUTING.md](./CONTRIBUTING.md) for coding standards, ADR workflow, and the PR process.

## Trademarks & licensing

- **License:** MIT. See [LICENSE](./LICENSE) and [NOTICE](./NOTICE).
- **Third-party notices:** See [THIRD-PARTY-NOTICES.md](./THIRD-PARTY-NOTICES.md) for distributed components and the excluded Azure/native SNI dependencies.
- **Not affiliated with Microsoft Corporation.** "Microsoft SQL Server", "Windows", "Azure", "Microsoft Entra ID", and related marks are trademarks of Microsoft Corporation. This project is an independent MCP server that connects to SQL Server using the public `Microsoft.Data.SqlClient` ADO.NET provider.
- **Client Access License (CAL) / multiplexing.** Using mssql-mcp does not reduce or eliminate SQL Server licensing requirements. Each end user or device that indirectly accesses SQL Server through mssql-mcp may require a CAL or a Core-based license, exactly as if they were connecting directly. You are responsible for ensuring your SQL Server deployment is properly licensed.

## Contributing

See [CONTRIBUTING.md](./CONTRIBUTING.md). PRs welcome — please open an issue first to discuss the scope of any non-trivial change.

## Stability

mssql-mcp continues releasing in the `0.x` series. There is **no scheduled v1 release, RC promotion, or 30-day graduation requirement**. Automatic and manual release workflows reject major versions >= 1 before publishing artifacts; see [ADR-0036](./docs/adr/0036-continue-zero-major-releases.md).

The tool surface remains stable (tool names, parameter names, and parameter types don't break within `0.x`); CLI flags, env var names, error response shapes, and return value formats may change between minor versions. The former launch milestones (#1, #11, #20, #22, #34) are retired under the revised policy, **not certified as passing their original tests**. Guard, security, distribution, CI, and pre-push controls remain in force.

## Architecture & decisions

Architectural Decision Records (ADRs) document every significant design choice. They live in [`docs/adr/`](./docs/adr/). See the [ADR index](./docs/adr/README.md) for all 36 ADRs. Key decisions:

- [ADR-0006](./docs/adr/0006-guard-ast-allowlist.md) — Guard AST allowlist
- [ADR-0015](./docs/adr/0015-configuration-via-env-vars.md) — Configuration via env vars (secrets in env, not argv)
- [ADR-0028](./docs/adr/0028-binary-delivery-via-optional-dependencies-and-shim-self-heal.md) — Binary delivery via optional dependencies and shim self-heal
- [ADR-0033](./docs/adr/0033-branch-protection-posture-for-solo-maintained-project.md) — Branch protection posture for solo-maintained project
- [ADR-0036](./docs/adr/0036-continue-zero-major-releases.md) — Continue 0.x releases; distinguish production reports, stdio proof, and harness examples

For the consolidated security posture (OpenSSF Scorecard, SBOM, supply-chain attestation, branch protection), see [docs/security-posture.md](./docs/security-posture.md).
