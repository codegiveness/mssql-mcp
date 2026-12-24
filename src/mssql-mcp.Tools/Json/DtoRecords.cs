using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using mssql_mcp.Core;

namespace mssql_mcp.Tools.Json;

/// <summary>
/// DTO records for every anonymous-type payload in the serialization/error layer.
/// Each record carries <c>[JsonPropertyName]</c> on every property so that source-generated
/// serialization produces byte-for-byte identical JSON to the existing reflection-based path
/// (which uses <see cref="System.Text.Json.JsonSerializerDefaults.Web"/> with snake_case
/// property names in the anonymous types).
/// </summary>

// ---------- ADR-0010 error payloads (ToolErrors.cs) ----------

/// <summary>
/// GUARD_REJECTION error payload (ADR-0010). Position is null when both Line and Column
/// are null; otherwise carries the 1-based token position.
/// </summary>
public sealed record GuardRejectionPayload
{
    [JsonPropertyName("error")]
    public string Error { get; init; } = string.Empty;

    [JsonPropertyName("rule")]
    public string Rule { get; init; } = string.Empty;

    [JsonPropertyName("detail")]
    public string Detail { get; init; } = string.Empty;

    [JsonPropertyName("statement_type")]
    public string StatementType { get; init; } = string.Empty;

    [JsonPropertyName("position")]
    public PositionDto? Position { get; init; }

    /// <summary>Nested position object: null when both line and column are null.</summary>
    public sealed record PositionDto
    {
        [JsonPropertyName("line")]
        public int? Line { get; init; }

        [JsonPropertyName("column")]
        public int? Column { get; init; }
    }
}

/// <summary>TIMEOUT error payload (ADR-0010).</summary>
public sealed record TimeoutPayload
{
    [JsonPropertyName("error")]
    public string Error { get; init; } = string.Empty;

    [JsonPropertyName("timeout_ms")]
    public long TimeoutMs { get; init; }

    [JsonPropertyName("detail")]
    public string Detail { get; init; } = string.Empty;
}

/// <summary>Raw SHOWPLAN_XML exceeded the configured UTF-8 budget.</summary>
public sealed record PlanTooLargePayload
{
    [JsonPropertyName("error")]
    public string Error { get; init; } = string.Empty;

    [JsonPropertyName("max_bytes")]
    public long MaxBytes { get; init; }

    [JsonPropertyName("detail")]
    public string Detail { get; init; } = string.Empty;
}

/// <summary>SQL error payload (ADR-0010). Severity is a T-SQL severity class (byte).</summary>
public sealed record SqlErrorPayload
{
    [JsonPropertyName("error")]
    public string Error { get; init; } = string.Empty;

    [JsonPropertyName("code")]
    public string Code { get; init; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; init; } = string.Empty;

    [JsonPropertyName("severity")]
    public byte Severity { get; init; }

    [JsonPropertyName("line")]
    public int Line { get; init; }

    [JsonPropertyName("procedure")]
    public string? Procedure { get; init; }

    /// <summary>Real columns for a wrong column name (SQL207). Omitted, not null, when there is nothing to add.</summary>
    [JsonPropertyName("available_columns")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AvailableColumns? AvailableColumns { get; init; }

    /// <summary>Similar existing names for a wrong object name (SQL208). Omitted, not null, when there is nothing to add.</summary>
    [JsonPropertyName("similar_relations")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SimilarRelations? SimilarRelations { get; init; }
}

/// <summary>INTERNAL error payload (ADR-0010). Never includes stack traces.</summary>
public sealed record InternalErrorPayload
{
    [JsonPropertyName("error")]
    public string Error { get; init; } = string.Empty;

    [JsonPropertyName("exception_type")]
    public string ExceptionType { get; init; } = string.Empty;

    [JsonPropertyName("detail")]
    public string Detail { get; init; } = string.Empty;
}

/// <summary>CONNECTION error payload (ADR-0010).</summary>
public sealed record ConnectionErrorPayload
{
    [JsonPropertyName("error")]
    public string Error { get; init; } = string.Empty;

    [JsonPropertyName("detail")]
    public string Detail { get; init; } = string.Empty;
}

/// <summary>OBJECT_NOT_FOUND error payload (ADR-0010).</summary>
public sealed record ObjectNotFoundPayload
{
    [JsonPropertyName("error")]
    public string Error { get; init; } = string.Empty;

    [JsonPropertyName("schema")]
    public string Schema { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; init; } = string.Empty;

    [JsonPropertyName("database")]
    public string Database { get; init; } = string.Empty;
}

// ---------- Query plan payloads (PlanTools.cs) ----------

/// <summary>
/// explain_query summary payload (ADR-0016). Carries estimated total cost, missing indexes,
/// warnings, and the top 5 operations by estimated cost.
/// </summary>
public sealed record QueryPlanSummary
{
    [JsonPropertyName("estimated_total_cost")]
    public double EstimatedTotalCost { get; init; }

    [JsonPropertyName("missing_indexes")]
    public List<MissingIndexPayload> MissingIndexes { get; init; } = [];

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; init; } = [];

    [JsonPropertyName("top_operations")]
    public List<QueryPlanOperation> TopOperations { get; init; } = [];
}

/// <summary>Single top operation in a query plan summary.</summary>
public sealed record QueryPlanOperation
{
    [JsonPropertyName("operation")]
    public string Operation { get; init; } = string.Empty;

    [JsonPropertyName("estimated_cost")]
    public double EstimatedCost { get; init; }

    [JsonPropertyName("estimated_rows")]
    public double EstimatedRows { get; init; }

    [JsonPropertyName("object")]
    [SuppressMessage("Naming", "CA1720:IdentifiersShouldNotMatchTypeNames", Justification = "Matches the anonymous-type property name in PlanTools.BuildSummary (@object) for wire compatibility.")]
    public string? Object { get; init; }
}

/// <summary>Missing index recommendation extracted from SHOWPLAN_XML.</summary>
public sealed record MissingIndexPayload
{
    [JsonPropertyName("impact")]
    public double Impact { get; init; }

    [JsonPropertyName("database")]
    public string Database { get; init; } = string.Empty;

    [JsonPropertyName("schema")]
    public string Schema { get; init; } = string.Empty;

    [JsonPropertyName("table")]
    public string Table { get; init; } = string.Empty;

    [JsonPropertyName("equality_columns")]
    public string? EqualityColumns { get; init; }

    [JsonPropertyName("inequality_columns")]
    public string? InequalityColumns { get; init; }

    [JsonPropertyName("included_columns")]
    public string? IncludedColumns { get; init; }
}

// ---------- Discovery notice payloads ----------

/// <summary>Row-limit notice appended when a discovery result hits its row cap.</summary>
public sealed record RowLimitNotice
{
    [JsonPropertyName("notice")]
    public string Notice { get; init; } = string.Empty;

    [JsonPropertyName("limit")]
    public int Limit { get; init; }
}

/// <summary>DML status object for execute_sql non-query results (ADR-0009).</summary>
public sealed record DmlStatusPayload
{
    [JsonPropertyName("result")]
    public string Result { get; init; } = string.Empty;

    [JsonPropertyName("statement_type")]
    public string StatementType { get; init; } = string.Empty;

    [JsonPropertyName("rows_affected")]
    public int RowsAffected { get; init; }
}

/// <summary>DDL status object for execute_sql non-query results (ADR-0009).</summary>
public sealed record DdlStatusPayload
{
    [JsonPropertyName("result")]
    public string Result { get; init; } = string.Empty;

    [JsonPropertyName("statement_type")]
    public string StatementType { get; init; } = string.Empty;

    [JsonPropertyName("object")]
    [SuppressMessage("Naming", "CA1720:IdentifiersShouldNotMatchTypeNames", Justification = "Matches the anonymous-type property name in SqlTools.BuildStatusObject (@object) for wire compatibility.")]
    public string? Object { get; init; }
}

/// <summary>Truncation notice prepended to a list_objects payload when the row cap is hit.</summary>
public sealed record TruncationNotice
{
    [JsonPropertyName("truncated")]
    public bool Truncated { get; init; }

    [JsonPropertyName("returned")]
    public int Returned { get; init; }

    [JsonPropertyName("note")]
    public string Note { get; init; } = string.Empty;
}

// ---------- analyze_db_health summary payloads (OpsTools.cs) ----------

/// <summary>Database size health check summary.</summary>
public sealed record DbHealthSizeSummary
{
    [JsonPropertyName("check")]
    public string Check { get; init; } = "database_size";

    [JsonPropertyName("size_mb")]
    public long SizeMb { get; init; }

    [JsonPropertyName("log_mb")]
    public long LogMb { get; init; }
}

/// <summary>VLF count health check summary.</summary>
public sealed record DbHealthVlfSummary
{
    [JsonPropertyName("check")]
    public string Check { get; init; } = "vlf_count";

    [JsonPropertyName("count")]
    public int Count { get; init; }

    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;
}

/// <summary>Index fragmentation health check summary.</summary>
public sealed record DbHealthFragmentationSummary
{
    [JsonPropertyName("check")]
    public string Check { get; init; } = "index_fragmentation";

    [JsonPropertyName("total_indexes")]
    public long TotalIndexes { get; init; }

    [JsonPropertyName("fragmented_gt_30pct")]
    public long FragmentedGt30Pct { get; init; }

    [JsonPropertyName("max_fragmentation")]
    public double MaxFragmentation { get; init; }

    [JsonPropertyName("worst")]
    public string? Worst { get; init; }
}

/// <summary>Statistics staleness health check summary.</summary>
public sealed record DbHealthStatsSummary
{
    [JsonPropertyName("check")]
    public string Check { get; init; } = "stats_staleness";

    [JsonPropertyName("total_stats")]
    public long TotalStats { get; init; }

    [JsonPropertyName("stale_gt_7d")]
    public long StaleGt7D { get; init; }

    [JsonPropertyName("oldest_days")]
    public int OldestDays { get; init; }
}

/// <summary>Active blocking health check summary.</summary>
public sealed record DbHealthBlockingSummary
{
    [JsonPropertyName("check")]
    public string Check { get; init; } = "blocking";

    [JsonPropertyName("blocked_sessions")]
    public int BlockedSessions { get; init; }
}
