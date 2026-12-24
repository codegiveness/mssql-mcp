using Microsoft.Extensions.Logging;

namespace mssql_mcp.Core.Tests;

/// <summary>Source-generated log messages that the logging tests write.</summary>
internal static partial class TestLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "{Text}")]
    public static partial void Line(this ILogger logger, string text);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "host lifecycle {Restart}")]
    public static partial void Lifecycle(this ILogger logger, int restart);

    [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "failed")]
    public static partial void Failed(this ILogger logger, Exception exception);
}
