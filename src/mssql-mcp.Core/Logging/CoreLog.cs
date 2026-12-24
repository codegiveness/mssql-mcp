using Microsoft.Extensions.Logging;

namespace mssql_mcp.Core.Logging;

/// <summary>Source-generated log messages of the core project.</summary>
internal static partial class CoreLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "[guard] Parser threw unexpected exception")]
    public static partial void ParserFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "[retry] Transient error {Number}, attempt {Attempt} of {Max}, waiting {DelayMs}ms")]
    public static partial void Retrying(this ILogger logger, int number, int attempt, int max, int delayMs);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "[names] Name lookup failed: {Type}")]
    public static partial void NameLookupFailed(this ILogger logger, string type);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "[showplan] SET SHOWPLAN_XML OFF failed; discarding connection pool")]
    public static partial void ShowplanOffFailed(this ILogger logger, Exception exception);
}
