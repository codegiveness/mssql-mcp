using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using mssql_mcp.Core;
using mssql_mcp.Core.Configuration;
using mssql_mcp.Core.Guard;

namespace mssql_mcp.Tools.Tests;

/// <summary>
/// Checks the ADR-0010 error classes with a real executor, so SqlClient itself creates the exceptions.
/// </summary>
public class ErrorMappingTests
{
    [Fact(Skip = "Requires INTEGRATION=true and MSSQL_CONNECTION_STRING.", SkipUnless = nameof(mssql_mcp.Tests.IntegrationEnvironment.Enabled), SkipType = typeof(mssql_mcp.Tests.IntegrationEnvironment))]
    [Trait("Category", "Integration")]
    public async Task CommandTimeout_IsReportedAsTimeout()
    {
        MssqlMcpOptions options = new()
        {
            ConnectionString = Environment.GetEnvironmentVariable("MSSQL_CONNECTION_STRING")!,
            AccessMode = AccessMode.Unrestricted,
            QueryTimeout = 1,
        };

        CallToolResult result = await CreateSqlTools(options).ExecuteSql("WAITFOR DELAY '00:00:20'", TestContext.Current.CancellationToken);

        using JsonDocument error = ReadError(result);
        Assert.Equal("TIMEOUT", error.RootElement.GetProperty("error").GetString());
        Assert.Equal(1000, error.RootElement.GetProperty("timeout_ms").GetInt64());
    }

    [Fact(Skip = "Requires INTEGRATION=true and MSSQL_CONNECTION_STRING.", SkipUnless = nameof(mssql_mcp.Tests.IntegrationEnvironment.Enabled), SkipType = typeof(mssql_mcp.Tests.IntegrationEnvironment))]
    [Trait("Category", "Integration")]
    public async Task ExhaustedRetries_AreReportedAsConnection()
    {
        // SQL Server answers with error 4060, which SqlClient retries and then wraps in an AggregateException.
        SqlConnectionStringBuilder connection = new(Environment.GetEnvironmentVariable("MSSQL_CONNECTION_STRING")!)
        {
            InitialCatalog = $"missing_{Guid.NewGuid():N}",
        };
        MssqlMcpOptions options = new() { ConnectionString = connection.ConnectionString };

        CallToolResult result = await CreateSqlTools(options).ExecuteSql("SELECT 1 AS a", TestContext.Current.CancellationToken);

        using JsonDocument error = ReadError(result);
        Assert.Equal("CONNECTION", error.RootElement.GetProperty("error").GetString());
        string detail = error.RootElement.GetProperty("detail").GetString()!;
        Assert.Contains(connection.InitialCatalog, detail, StringComparison.Ordinal);
        Assert.EndsWith("Retries exhausted.", detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("SalesDb")]
    public async Task ServerNotListening_IsReportedAsConnection(string? database)
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        CallToolResult result = await CreateDatabaseTools(port).ListSchemas(database, TestContext.Current.CancellationToken);

        AssertConnectionError(result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("SalesDb")]
    public async Task ServerNotAnswering_IsReportedAsConnection(string? database)
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();

        CallToolResult result = await CreateDatabaseTools(((IPEndPoint)listener.LocalEndpoint).Port)
            .ListSchemas(database, TestContext.Current.CancellationToken);

        AssertConnectionError(result);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task BlankDatabase_ExplainsTheArgument(string database)
    {
        McpException error = await Assert.ThrowsAsync<McpException>(
            () => CreateDatabaseTools(port: 1).ListSchemas(database, TestContext.Current.CancellationToken));

        Assert.Contains("database", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LargeTimeout_IsNotReportedAsANegativeNumber()
    {
        using JsonDocument error = ReadError(ToolErrors.Timeout(int.MaxValue));

        Assert.Equal(int.MaxValue * 1000L, error.RootElement.GetProperty("timeout_ms").GetInt64());
    }

    private static void AssertConnectionError(CallToolResult result)
    {
        using JsonDocument error = ReadError(result);
        Assert.Equal("CONNECTION", error.RootElement.GetProperty("error").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.RootElement.GetProperty("detail").GetString()));
    }

    private static JsonDocument ReadError(CallToolResult result)
    {
        Assert.True(result.IsError);
        return JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    private static DatabaseTools CreateDatabaseTools(int port)
    {
        MssqlMcpOptions options = new()
        {
            ConnectionString = $"Server=127.0.0.1,{port};User Id=test;Password=test;Encrypt=false;Connect Timeout=1;ConnectRetryCount=0;Pooling=false",
        };
        return new DatabaseTools(CreateExecutor(options), Options.Create(options), NullLogger<DatabaseTools>.Instance);
    }

    private static SqlTools CreateSqlTools(MssqlMcpOptions options) =>
        new(CreateExecutor(options), new SqlGuard(options, NullLogger<SqlGuard>.Instance), Options.Create(options), NullLogger<SqlTools>.Instance);

    private static SqlExecutor CreateExecutor(MssqlMcpOptions options) =>
        new(options.ConnectionString, options.QueryTimeout, retryCount: 1, retryIntervalMin: 1, retryIntervalMax: 2, NullLogger<SqlExecutor>.Instance);
}
