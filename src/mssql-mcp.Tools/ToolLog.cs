using Microsoft.Extensions.Logging;

namespace mssql_mcp.Tools;

/// <summary>Source-generated log messages of the tools.</summary>
internal static partial class ToolLog
{
    [LoggerMessage(EventId = 100, Level = LogLevel.Information, Message = "[tool] list_databases invoked")]
    public static partial void ListDatabasesInvoked(this ILogger logger);

    [LoggerMessage(EventId = 101, Level = LogLevel.Information, Message = "[tool] list_databases returned {Count} databases")]
    public static partial void ListDatabasesReturned(this ILogger logger, int count);

    [LoggerMessage(EventId = 102, Level = LogLevel.Information, Message = "[tool] list_schemas invoked (database={Database})")]
    public static partial void ListSchemasInvoked(this ILogger logger, string database);

    [LoggerMessage(EventId = 103, Level = LogLevel.Information, Message = "[tool] list_schemas returned {Count} schemas")]
    public static partial void ListSchemasReturned(this ILogger logger, int count);

    [LoggerMessage(EventId = 104, Level = LogLevel.Information, Message = "[tool] list_objects invoked (database={Database}, schema={Schema}, type={Type}, limit={Limit})")]
    public static partial void ListObjectsInvoked(this ILogger logger, string database, string schema, string type, int? limit);

    [LoggerMessage(EventId = 105, Level = LogLevel.Information, Message = "[tool] list_objects returned {Count} objects (truncated={Truncated})")]
    public static partial void ListObjectsReturned(this ILogger logger, int count, bool truncated);

    [LoggerMessage(EventId = 106, Level = LogLevel.Information, Message = "[tool] get_object_details invoked (database={Database}, schema={Schema}, name={Name}, type={Type}, section={Section})")]
    public static partial void GetObjectDetailsInvoked(this ILogger logger, string database, string? schema, string name, string type, string section);

    [LoggerMessage(EventId = 107, Level = LogLevel.Information, Message = "[tool] get_object_details returned {Count} section rows")]
    public static partial void GetObjectDetailsReturnedSection(this ILogger logger, int count);

    [LoggerMessage(EventId = 108, Level = LogLevel.Information, Message = "[tool] get_object_details returned {Count} detail rows")]
    public static partial void GetObjectDetailsReturnedDetails(this ILogger logger, int count);

    [LoggerMessage(EventId = 109, Level = LogLevel.Information, Message = "[tool] analyze_indexes invoked (database={Database}, query={Query})")]
    public static partial void AnalyzeIndexesInvoked(this ILogger logger, string database, string query);

    [LoggerMessage(EventId = 110, Level = LogLevel.Information, Message = "[tool] analyze_indexes returned {Count} missing indexes")]
    public static partial void AnalyzeIndexesReturned(this ILogger logger, int count);

    [LoggerMessage(EventId = 111, Level = LogLevel.Information, Message = "[tool] get_top_queries invoked (database={Database}, order_by={OrderBy}, limit={Limit})")]
    public static partial void GetTopQueriesInvoked(this ILogger logger, string database, string orderBy, int? limit);

    [LoggerMessage(EventId = 112, Level = LogLevel.Information, Message = "[tool] get_top_queries returned {Count} queries")]
    public static partial void GetTopQueriesReturned(this ILogger logger, int count);

    [LoggerMessage(EventId = 113, Level = LogLevel.Information, Message = "[tool] analyze_db_health invoked (database={Database})")]
    public static partial void AnalyzeDbHealthInvoked(this ILogger logger, string database);

    [LoggerMessage(EventId = 114, Level = LogLevel.Information, Message = "[tool] analyze_db_health returned {Count} checks")]
    public static partial void AnalyzeDbHealthReturned(this ILogger logger, int count);

    [LoggerMessage(EventId = 115, Level = LogLevel.Information, Message = "[tool] explain_query invoked (format={Format})")]
    public static partial void ExplainQueryInvoked(this ILogger logger, string format);

    [LoggerMessage(EventId = 116, Level = LogLevel.Information, Message = "[tool] explain_query returned xml plan ({Bytes} bytes)")]
    public static partial void ExplainQueryReturnedXml(this ILogger logger, int bytes);

    [LoggerMessage(EventId = 117, Level = LogLevel.Information, Message = "[tool] explain_query returned summary")]
    public static partial void ExplainQueryReturnedSummary(this ILogger logger);

    [LoggerMessage(EventId = 118, Level = LogLevel.Information, Message = "[tool] execute_sql invoked")]
    public static partial void ExecuteSqlInvoked(this ILogger logger);

    [LoggerMessage(EventId = 119, Level = LogLevel.Information, Message = "[tool] execute_sql returned {Count} rows")]
    public static partial void ExecuteSqlReturnedRows(this ILogger logger, int count);

    [LoggerMessage(EventId = 120, Level = LogLevel.Information, Message = "[tool] execute_sql (unrestricted) returned {Count} status objects")]
    public static partial void ExecuteSqlReturnedStatus(this ILogger logger, int count);

    [LoggerMessage(EventId = 200, Level = LogLevel.Warning, Message = "[byte-cap] Truncated at {Bytes} bytes, {Rows} rows returned (threshold {Threshold})")]
    public static partial void ResultTruncated(this ILogger logger, long bytes, int rows, long threshold);

    [LoggerMessage(EventId = 201, Level = LogLevel.Error, Message = "[timeout] {Tool} exceeded {Timeout}s command timeout")]
    public static partial void ToolTimedOut(this ILogger logger, string tool, int timeout);

    [LoggerMessage(EventId = 202, Level = LogLevel.Error, Message = "[sql] {Tool} failed: {Message} (code {Number}, severity {Severity})")]
    public static partial void ToolSqlFailed(this ILogger logger, string tool, string message, int number, byte severity);

    [LoggerMessage(EventId = 203, Level = LogLevel.Error, Message = "[internal] {Tool} unhandled exception: {Type}: {Message}")]
    public static partial void ToolFailed(this ILogger logger, Exception exception, string tool, string type, string message);
}
