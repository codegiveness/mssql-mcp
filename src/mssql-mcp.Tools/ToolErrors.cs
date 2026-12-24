using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using mssql_mcp.Core;
using mssql_mcp.Core.Guard;
using mssql_mcp.Core.Logging;
using mssql_mcp.Tools.Json;

namespace mssql_mcp.Tools;

/// <summary>
/// Shared error-response helpers for all MCP tools. Produces <see cref="CallToolResult"/>
/// with structured JSON per ADR-0010. Used by <see cref="SqlTools"/>, <see cref="DatabaseTools"/>,
/// and future tool classes to avoid drift.
/// </summary>
internal static class ToolErrors
{
    /// <summary>
    /// Transient SQL Server error numbers per Microsoft's documented list. Transient
    /// <see cref="SqlException"/> after retries exhausted returns CONNECTION; non-transient
    /// returns SQL. Retry logic itself is ticket 08d — this classification only routes
    /// the final error to the right ADR-0010 class.
    /// </summary>
    /// <remarks>
    /// Source: <see href="https://learn.microsoft.com/azure/azure-sql/database/troubleshoot-common-errors-issues#transient-errors">SQL Server / SQL DB transient errors</see>.
    /// </remarks>
    private static readonly HashSet<int> TransientErrorNumbers =
    [
        4060, 40197, 40501, 40613, 41839, 49918, 49919, 49920, 11001,
    ];

    /// <summary>SqlClient's own number for a timeout, of a command or of a connection attempt.</summary>
    private const int CommandTimeoutNumber = -2;

    /// <summary>
    /// Shared JSON serializer options. Does NOT use <see cref="JsonIgnoreCondition.WhenWritingNull"/>
    /// because ADR-0009 requires SQL NULL to appear as JSON <c>null</c> in row objects, not be omitted.
    /// Error payloads with null fields (e.g. <c>procedure</c>) are also serialized as <c>null</c>
    /// per ADR-0010.
    /// </summary>
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    private static CallToolResult Text(string json, bool isError)
    {
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = json }],
            IsError = isError,
        };
    }

    // ---------- Success ----------

    /// <summary>Wraps a JSON string as a non-error CallToolResult with a single TextContentBlock.</summary>
    public static CallToolResult Success(string json) => Text(json, isError: false);

    /// <summary>
    /// Serializes <paramref name="items"/> as a JSON array, stopping when the accumulated UTF-8
    /// byte count crosses <paramref name="maxBytes"/> (ADR-0003 transport safety net). When
    /// truncated, returns TWO <see cref="TextContentBlock"/> items: the JSON array first
    /// (closed at the point of truncation), then a truncation notice. <paramref name="maxBytes"/>
    /// of <c>0</c> disables the cap and serializes all items. Accepts a covariant list so
    /// both <see cref="List{Dictionary{string,object}}"/> (rowsets) and <see cref="List{Object}"/>
    /// (mixed payloads like <c>list_objects</c>) work without copy or overload selection.
    /// </summary>
    /// <param name="items">Payload elements per ADR-0009 (rows or status objects).</param>
    /// <param name="maxBytes">Byte threshold. <c>0</c> disables (no truncation).</param>
    /// <param name="logger">Optional logger for the truncation event.</param>
    /// <returns>
    /// A <see cref="CallToolResult"/> with one <see cref="TextContentBlock"/> (no truncation)
    /// or two (data + notice). The data block is always a valid JSON array.
    /// </returns>
    public static CallToolResult SuccessWithByteCap(
        IReadOnlyList<object> items,
        long maxBytes,
        ILogger? logger = null,
        bool isTruncated = false)
    {
        ArgumentNullException.ThrowIfNull(items);

        if (maxBytes <= 0)
        {
            string allJson = JsonSerializer.Serialize(items, typeof(IReadOnlyList<object>), McpJsonContext.Default);
            return Success(allJson);
        }

        // Build the array incrementally so we can stop at the threshold without re-serializing.
        // Each item is a complete JSON value (object, string, number) — keep it whole so the
        // outer array is valid JSON. Prefix with comma for all but the first element.
        StringBuilder buffer = new();
        buffer.Append('[');

        long totalBytes = 2; // Include the closing bracket before accepting any item.
        int returned = 0;
        bool truncated = isTruncated;

        for (int i = 0; i < items.Count; i++)
        {
            string itemJson = JsonSerializer.Serialize(items[i], typeof(object), McpJsonContext.Default);
            int itemBytes = Encoding.UTF8.GetByteCount(itemJson);
            long segmentBytes = (long)itemBytes + (returned == 0 ? 0 : 1);
            if (totalBytes > maxBytes || segmentBytes > maxBytes - totalBytes)
            {
                truncated = true;
                break;
            }

            if (returned != 0) buffer.Append(',');
            buffer.Append(itemJson);
            totalBytes += segmentBytes;
            returned++;
        }

        buffer.Append(']');

        if (!truncated)
        {
            return Success(buffer.ToString());
        }

        string notice = $"[truncated] Result exceeded {maxBytes} bytes. {returned} rows returned, more exist. Narrow with WHERE, TOP, or OFFSET/FETCH.";
        logger?.LogWarning("[byte-cap] Truncated at {Bytes} bytes, {Rows} rows returned (threshold {Threshold})", totalBytes, returned, maxBytes);

        // Two TextContent items: data array first, truncation notice second.
        return new CallToolResult
        {
            Content =
            [
                new TextContentBlock { Text = buffer.ToString() },
                new TextContentBlock { Text = notice },
            ],
            IsError = false,
        };
    }

    public static CallToolResult PlanTooLarge(long maxBytes)
    {
        PlanTooLargePayload payload = new()
        {
            Error = "PLAN_TOO_LARGE",
            MaxBytes = maxBytes,
            Detail = $"SHOWPLAN_XML exceeds {maxBytes} bytes. Use format=summary instead.",
        };
        return Text(JsonSerializer.Serialize(payload, McpJsonContext.Default.PlanTooLargePayload), isError: true);
    }

    // ---------- Exception mapping ----------

    /// <summary>
    /// True for exceptions a tool must not turn into a result: the client canceled the request,
    /// or the message is already written for the agent.
    /// </summary>
    public static bool Propagates(Exception ex, CancellationToken ct) =>
        ex is McpException || (ex is OperationCanceledException && ct.IsCancellationRequested);

    /// <summary>Logs <paramref name="ex"/> and maps it to its ADR-0010 error class.</summary>
    public static CallToolResult FromException(
        Exception ex, string tool, int timeoutSeconds, ILogger logger, NameSuggestions? names = null)
    {
        // The retry provider wraps the failures of all attempts; the last one is the current state.
        bool retried = ex is AggregateException;
        SqlException? sql = ex as SqlException
            ?? (ex as AggregateException)?.InnerExceptions.OfType<SqlException>().LastOrDefault();

        if (ex is OperationCanceledException || (sql is { Number: CommandTimeoutNumber } && !IsUnreachable(sql)))
        {
            logger.LogError("[timeout] {Tool} exceeded {Timeout}s command timeout", tool, timeoutSeconds);
            return Timeout(timeoutSeconds);
        }
        if (sql is not null)
        {
            logger.LogError("[sql] {Tool} failed: {Message} (code {Number}, severity {Severity})", tool, sql.Message, sql.Number, sql.Class);
            if (retried)
            {
                return ConnectionError($"{sql.Message} Retries exhausted.");
            }
            return IsUnreachable(sql) ? ConnectionError(sql.Message) : SqlErrorOrConnection(sql, names);
        }

        logger.LogError(ex, "[internal] {Tool} unhandled exception: {Type}: {Message}", tool, ex.GetType().Name, ex.Message);
        return Internal(ex);
    }

    /// <summary>
    /// Like <see cref="FromException"/>, for tools that run SQL written by the agent: a wrong
    /// table or column name gets the real names added.
    /// </summary>
    public static async Task<CallToolResult> FromQueryExceptionAsync(
        Exception ex, string tool, string query, ISqlExecutor executor, int timeoutSeconds, ILogger logger, CancellationToken ct)
    {
        NameSuggestions? names = ex is SqlException sql
            ? await executor.FindNameSuggestionsAsync(sql, query, ct).ConfigureAwait(false)
            : null;
        return FromException(ex, tool, timeoutSeconds, logger, names);
    }

    /// <summary>
    /// Checks the optional <c>database</c> argument of a tool. Returns the error to send, or
    /// <see langword="null"/> when the database can be used or none was given.
    /// </summary>
    public static async Task<CallToolResult?> CheckDatabaseAsync(
        ISqlExecutor executor, string? database, string tool, int timeoutSeconds, ILogger logger, CancellationToken ct)
    {
        if (database is null)
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(database))
        {
            throw new McpException("The database name is blank. Give a name, or omit database to use the current one.");
        }

        try
        {
            DatabaseValidationResult validation = await SqlHelpers.ValidateDatabaseAsync(executor, database, ct).ConfigureAwait(false);
            return validation.Error is null ? null : ConnectionError(validation.Error);
        }
        catch (Exception ex) when (!Propagates(ex, ct))
        {
            return FromException(ex, tool, timeoutSeconds, logger);
        }
    }

    /// <summary>
    /// True when connecting failed in the network, with the operating system error as inner
    /// exception. An answer from SQL Server, such as a failed login, has no such error.
    /// </summary>
    private static bool IsUnreachable(SqlException ex) =>
        SqlExecutor.FailedToConnect(ex) && ex.InnerException is Win32Exception;

    // ---------- ADR-0010 error classes ----------

    /// <summary>
    /// ADR-0010 GUARD_REJECTION class. Includes <see cref="GuardRejection.Rule"/> so agents
    /// can self-correct precisely (e.g. <c>non_select_statement</c>, <c>select_into</c>,
    /// <c>openrowset</c>, <c>parse_error</c>, <c>empty_batch</c>).
    /// </summary>
    public static CallToolResult GuardRejection(GuardRejection rejection)
    {
        // statement_type is "" when unknown (e.g. parse_error, empty_batch) per ADR-0010.
        // position is null when both Line and Column are null; otherwise {line, column}.
        GuardRejectionPayload payload = new()
        {
            Error = "GUARD_REJECTION",
            Rule = rejection.Rule,
            Detail = rejection.Detail,
            StatementType = rejection.StatementType ?? string.Empty,
            Position = rejection.Line is null && rejection.Column is null
                ? null
                : new GuardRejectionPayload.PositionDto { Line = rejection.Line, Column = rejection.Column },
        };
        return Text(JsonSerializer.Serialize(payload, McpJsonContext.Default.GuardRejectionPayload), isError: true);
    }

    public static CallToolResult Timeout(int timeoutSeconds)
    {
        long timeoutMs = timeoutSeconds * 1000L;
        TimeoutPayload payload = new()
        {
            Error = "TIMEOUT",
            TimeoutMs = timeoutMs,
            Detail = $"Query exceeded {timeoutSeconds}s command timeout",
        };
        return Text(JsonSerializer.Serialize(payload, McpJsonContext.Default.TimeoutPayload), isError: true);
    }

    public static CallToolResult SqlError(SqlException ex, NameSuggestions? names = null)
    {
        // ADR-0010 SQL shape. SqlException may carry multiple errors — the first is the most actionable.
        SqlError? first = ex.Errors.Count > 0 ? ex.Errors[0] : null;
        int number = first?.Number ?? ex.Number;
        byte severity = first?.Class ?? ex.Class;
        int line = first?.LineNumber ?? ex.LineNumber;
        string? procedure = first?.Procedure ?? ex.Procedure;
        SqlErrorPayload payload = new()
        {
            Error = "SQL",
            Code = $"SQL{number}",
            Message = PasswordObfuscator.Obfuscate(first?.Message ?? ex.Message),
            Severity = severity,
            Line = line,
            Procedure = procedure,
            AvailableColumns = names?.AvailableColumns,
            SimilarRelations = names?.SimilarRelations,
        };
        return Text(JsonSerializer.Serialize(payload, McpJsonContext.Default.SqlErrorPayload), isError: true);
    }

    /// <summary>
    /// Classifies a <see cref="SqlException"/> and routes to the right ADR-0010 error class:
    /// transient errors → <see cref="ConnectionError(string)"/> (retries exhausted per ADR-0010),
    /// non-transient → <see cref="SqlError(SqlException, NameSuggestions)"/>. Severity-25 errors are surfaced
    /// as SQL, never fatal to the process.
    /// </summary>
    public static CallToolResult SqlErrorOrConnection(SqlException ex, NameSuggestions? names = null)
    {
        if (IsTransient(ex))
        {
            return ConnectionError($"{ex.Message} Retries exhausted.");
        }
        return SqlError(ex, names);
    }

    /// <summary>
    /// True when <paramref name="ex"/> carries a documented transient error number.
    /// After SqlRetryLogicOption exhausts retries (ADR-0004), our code sees the final
    /// SqlException — we classify it here to decide CONNECTION vs SQL.
    /// </summary>
    public static bool IsTransient(SqlException ex)
    {
        // Check every error in the collection — SqlException can carry multiple.
        // ex.Number delegates to ex.Errors[0].Number, so the loop covers the populated case.
        // When ex.Errors is empty, ex.Number returns 0 (non-transient) — correct.
        foreach (SqlError err in ex.Errors)
        {
            if (TransientErrorNumbers.Contains(err.Number))
            {
                return true;
            }
        }
        return false;
    }

    public static CallToolResult Internal(Exception ex)
    {
        // ADR-0010 INTERNAL shape: {"error":"INTERNAL","exception_type":"...","detail":"..."}
        // Never include stack traces — those go to logs per ADR-0011.
        // Defense-in-depth: obfuscate at the boundary (same pattern as ConnectionError).
        InternalErrorPayload payload = new()
        {
            Error = "INTERNAL",
            ExceptionType = ex.GetType().Name,
            Detail = PasswordObfuscator.Obfuscate(ex.Message),
        };
        return Text(JsonSerializer.Serialize(payload, McpJsonContext.Default.InternalErrorPayload), isError: true);
    }

    /// <summary>
    /// ADR-0010 CONNECTION class. Used for cross-DB validation failures (database not found,
    /// not online, not multi-user) and transient connection errors after retries exhausted.
    /// </summary>
    public static CallToolResult ConnectionError(string detail)
    {
        // Defense-in-depth: obfuscate at the boundary so all callers are uniformly protected,
        // even if a future validation message contains a connection-string fragment.
        ConnectionErrorPayload payload = new()
        {
            Error = "CONNECTION",
            Detail = PasswordObfuscator.Obfuscate(detail),
        };
        return Text(JsonSerializer.Serialize(payload, McpJsonContext.Default.ConnectionErrorPayload), isError: true);
    }

    /// <summary>
    /// ADR-0010 OBJECT_NOT_FOUND class. Returned by <c>get_object_details</c> when the
    /// lookup returns zero rows — object lookup is never ambiguous, so absence is an error.
    /// </summary>
    public static CallToolResult ObjectNotFoundError(string? database, string schema, string name, string? type)
    {
        ObjectNotFoundPayload payload = new()
        {
            Error = "OBJECT_NOT_FOUND",
            Schema = schema,
            Name = name,
            Type = type ?? "UNKNOWN",
            Database = database ?? string.Empty,
        };
        return Text(JsonSerializer.Serialize(payload, McpJsonContext.Default.ObjectNotFoundPayload), isError: true);
    }
}
