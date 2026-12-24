# Error handling: tiered by error class

Tool execution errors surface as `CallToolResult` with `isError: true` and `TextContent` whose text is structured JSON (or plain text for human-readable classes). Every error carries an `error` discriminator field so agents can branch programmatically. SQL errors additionally carry `code`/`severity` for recovery logic.

## Error classes and shapes

All errors follow a consistent JSON envelope: `{"error": "<DISCRIMINATOR>", ...details}`. This replaces the earlier bracketed-prefix convention — agents now parse a single structured shape rather than regex-matching prefixes.

| Class | Discriminator | Trigger | Shape |
|---|---|---|---|
| Guard | `"GUARD_REJECTION"` | AST rejection (non-SELECT/WITH statement, SELECT INTO, OPENROWSET, etc.), AST Layer-2 intra-SELECT rejection, empty batch, parse error | `{"error": "GUARD_REJECTION", "rule": "non_select_statement", "detail": "Statement type 'DeleteStatement' is not allowed in Restricted mode", "statement_type": "DELETE", "position": {"line": 1, "column": 1}}` |
| Timeout | `"TIMEOUT"` | `OperationCanceledException` from command timeout | `{"error": "TIMEOUT", "timeout_ms": 30000, "detail": "Query exceeded 30s command timeout"}` |
| Connection | `"CONNECTION"` | `SqlException` classified as transient after retries exhausted, or `InvalidOperationException` on broken pool | `{"error": "CONNECTION", "detail": "{message}. Retries exhausted."}` |
| SQL | `"SQL"` | Non-transient `SqlException` | `{"error": "SQL", "code": "SQL208", "message": "Invalid object name 'users'.", "severity": 16, "line": 1, "procedure": null}` |
| Internal | `"INTERNAL"` | Any other unhandled exception | `{"error": "INTERNAL", "exception_type": "InvalidOperationException", "detail": "{Message}"}` — never stack traces |
| Object not found | `"OBJECT_NOT_FOUND"` | `get_object_details` returns zero rows | `{"error": "OBJECT_NOT_FOUND", "schema": "dbo", "name": "Orders", "type": "TABLE", "database": "SalesDB"}` |
| Plan too large | `"PLAN_TOO_LARGE"` | Raw `explain_query` XML crosses a positive UTF-8 byte limit while being read | `{"error": "PLAN_TOO_LARGE", "max_bytes": 10485760, "detail": "SHOWPLAN_XML exceeds 10485760 bytes. Use format=summary instead."}` |

All seven classes return `isError: true`. Agents branch on the `error` discriminator field; `SQL` errors additionally let agents parse `code`/`severity` to decide recovery (≤10 warning, 11-16 fixable SQL error, 17-25 server/resource). `PLAN_TOO_LARGE` returns no partial XML; request summary format, narrow the query, or change the byte budget. Zero disables raw XML refusal; summary format does not cap its underlying XML. Cleanup preserves session usability on refusal/cancellation/error paths (ADR-0003).

### Real names in wrong-name errors (v0.6.4)

An agent that guesses a column or table name otherwise needs a separate metadata call and often guesses again. For SQL submitted to `execute_sql` and `explain_query`, the `SQL` shape therefore gains one optional field, omitted (not `null`) when there is nothing certain to add:

- `SQL207` (invalid column): `available_columns: {"tables": [{"schema", "table", "columns", "truncated"}], "truncated"}`
- `SQL208` (invalid object): `similar_relations: {"relations": [{"schema", "name"}], "truncated"}`

The field names match the sibling `postgresql-sharp-mcp`. SQL Server reports the wrong name and a line but no position, and reports only `id` for `f.id`. ScriptDom therefore resolves every use of that name to its tables, and the catalog decides: a use whose table has the column is valid and is dropped. A use with an uncertain table (CTE, derived table, function, table variable, temporary table, linked server, `MERGE`) adds nothing, and neither does an error raised inside a module or SQL that contains `USE`.

The lookup runs only after such an error, on a separate connection without retries, with a 1-second lock timeout and a 1.5-second deadline. It returns identifiers only, limited by SQL Server metadata visibility for the login, the same names `get_object_details` shows: tables without any permission are left out, but a column-level grant also makes the table's other column names visible. Its failure never replaces the original error.

### Amendment 2026-12-24: one mapping, checked against SqlClient

All tools use `ToolErrors.FromException`. It corrects cases where the class differed from the table above:

- SqlClient reports a command timeout as `SqlException` number -2, not as `OperationCanceledException`. Both are now `TIMEOUT`.
- When the retries are exhausted, SqlClient throws an `AggregateException`. It is now `CONNECTION` with the message of the last attempt, not `INTERNAL`.
- A server that does not answer is `CONNECTION`, not `SQL`. "Retries exhausted." is added only when there were retries.
- A failure while the `database` argument is checked has the same classes. Before, the agent got only a generic message.
- A blank `database` argument returns a message that explains the argument.

## Severity 25 (fatal SQL Server errors)

Surface the error, do **not** exit the process. The agent ran a query that hit a fatal server state — it didn't cause one. Process exit would kill the MCP server for all subsequent calls. Process exit is reserved for `--validate` failures and startup config errors (handled before the MCP loop starts), not tool runtime.

## Considered Options

- **C. Tiered by error class** ✅ — chosen
- A. Plain text only — rejected: loses SQL severity/code the agent uses to self-correct
- B. Structured JSON for every error — rejected: overkill for `[timeout]` and `[connection]`; adds tokens without agent value
- D. Always structured JSON envelope — rejected: same problem as B, plus inconsistent with the `[guard]`/`[timeout]` prefix convention which is already structured by prefix

## Consequences

- Stack traces never reach the Agent. Full detail (including stack) goes to logs at `Debug`/`Error` level — see logging decision (ADR-0011).
- Guard rejections carry a `rule` field naming the rejecting rule (e.g. `non_select_statement`, `select_into`, `openrowset`, `parse_error`, `empty_batch`) so agents can self-correct precisely.
- Empty result set is NOT an error for rowset tools — returns `[]` per ADR-0009. Exception: `get_object_details` returns `OBJECT_NOT_FOUND` on zero rows, because object lookup is never ambiguous (if it's not there, it's an error).
- Severity-25 errors are surfaced to the agent, not fatal to the process.
- Transient errors only reach `CONNECTION` after `SqlRetryLogicOption` (ADR-0004) exhausts retries — our code never sees the first-attempt transient error.

## DTO-based error envelopes (v0.4.0)

Error payloads are explicit `record` DTOs and production serialization uses `McpJsonContext` source-generated metadata under `PublishTrimmed=true` (issue #44). This is landed, not deferred. The DTOs are in `src/mssql-mcp.Tools/Json/DtoRecords.cs`:

- `GuardRejectionPayload` (with nested `PositionDto`)
- `TimeoutPayload`
- `SqlErrorPayload`
- `InternalErrorPayload`
- `ConnectionErrorPayload`
- `ObjectNotFoundPayload`
- `PlanTooLargePayload`

Each DTO has `[JsonPropertyName]` attributes matching the snake_case JSON keys of the original anonymous types, ensuring **byte-for-byte identical JSON output** (verified by `DtoJsonEqualityTests`). The JSON shape documented in the table above is unchanged.
