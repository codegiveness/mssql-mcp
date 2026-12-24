using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using mssql_mcp.Core;
using mssql_mcp.Core.Configuration;

namespace mssql_mcp.Tools.Tests;

/// <summary>
/// Integration tests for analyze_indexes, get_top_queries, and analyze_db_health against
/// a real SQL Server. Tagged Category=Integration — skipped in CI via --filter Category!=Integration.
/// Requires MSSQL_CONNECTION_STRING env var pointing at a real SQL Server.
/// </summary>
[Trait("Category", "Integration")]
public class OpsIntegrationTests
{
    private static string? ConnectionString => Environment.GetEnvironmentVariable("MSSQL_CONNECTION_STRING");

    private static MssqlMcpOptions CreateOptions()
    {
        return new MssqlMcpOptions
        {
            ConnectionString = ConnectionString!,
            AccessMode = AccessMode.Restricted,
            QueryTimeout = 30,
            LogLevel = "info",
            MaxResultBytes = 10 * 1024 * 1024,
            RetryCount = 3,
            RetryIntervalMin = 2,
            RetryIntervalMax = 10,
        };
    }

    private static OpsTools CreateTools()
    {
        MssqlMcpOptions options = CreateOptions();
        ISqlExecutor executor = new SqlExecutor(options.ConnectionString, options.QueryTimeout,
            options.RetryCount, options.RetryIntervalMin, options.RetryIntervalMax,
            NullLogger<SqlExecutor>.Instance);
        return new OpsTools(executor, Options.Create(options), NullLogger<OpsTools>.Instance);
    }

    private static string GetJson(CallToolResult result)
    {
        Assert.NotNull(result.Content);
        Assert.True(result.Content.Count >= 1);
        return Assert.IsType<TextContentBlock>(result.Content[0]).Text;
    }

    [Fact(Skip = "Requires INTEGRATION=true and MSSQL_CONNECTION_STRING.", SkipUnless = nameof(mssql_mcp.Tests.IntegrationEnvironment.Enabled), SkipType = typeof(mssql_mcp.Tests.IntegrationEnvironment))]
    public async Task AnalyzeIndexes_RealDb_ReturnsIndexesOrEmpty()
    {


        OpsTools tools = CreateTools();
        CallToolResult result = await tools.AnalyzeIndexes(database: null, query: null, CancellationToken.None);

        Assert.False(result.IsError ?? false);
        string json = GetJson(result);
        using JsonDocument doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        // Empty array is valid (no missing indexes) — but must be an array, not an error.
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using SqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private static string TableSetupSql(string table) => $"""
        CREATE TABLE dbo.[{table}] (Id int IDENTITY PRIMARY KEY, Value int NOT NULL, Filler char(200) NOT NULL);
        INSERT dbo.[{table}] (Value, Filler)
        SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 'x' FROM sys.all_columns a CROSS JOIN sys.all_columns b;
        """;

    // GROUP BY avoids a trivial plan, which records no missing index.
    private static string MissingIndexQuery(string table) =>
        $"SELECT Filler, COUNT(*) FROM dbo.{table} WHERE Value = 42 GROUP BY Filler";

    private static async Task<string[]> AnalyzeObjectsAsync(string? database, string? query)
    {
        CallToolResult result = await CreateTools().AnalyzeIndexes(database, query, CancellationToken.None);
        Assert.False(result.IsError ?? false, GetJson(result));
        using JsonDocument doc = JsonDocument.Parse(GetJson(result));
        return [.. doc.RootElement.EnumerateArray().Select(r => r.GetProperty("object").GetString()!)];
    }

    // The missing-index DMVs can lag shortly behind the query that filled them.
    private static async Task<string[]> WaitForObjectsAsync(string query, int count)
    {
        string[] objects = await AnalyzeObjectsAsync(database: null, query);
        for (int attempt = 0; objects.Length < count && attempt < 50; attempt++)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
            objects = await AnalyzeObjectsAsync(database: null, query);
        }
        return objects;
    }

    [Fact(Skip = "Requires INTEGRATION=true and MSSQL_CONNECTION_STRING.", SkipUnless = nameof(mssql_mcp.Tests.IntegrationEnvironment.Enabled), SkipType = typeof(mssql_mcp.Tests.IntegrationEnvironment))]
    public async Task AnalyzeIndexes_RealDb_MatchesQueryTextLiterally()
    {
        string table = "Literal_" + Guid.NewGuid().ToString("N");
        await using SqlConnection connection = new(ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        try
        {
            await ExecuteAsync(connection, TableSetupSql(table));
            string query = $"SELECT [Filler], COUNT(*) FROM dbo.[{table}] WHERE [Value] = 42 GROUP BY [Filler] /* 100% */";
            await ExecuteAsync(connection, query);
            await ExecuteAsync(connection, query);

            Assert.NotEmpty(await WaitForObjectsAsync($"dbo.[{table}] WHERE [Value]", 1));
            Assert.NotEmpty(await AnalyzeObjectsAsync(database: null, $"{table}] WHERE [Value] = 42 GROUP BY [Filler] /* 100%"));
            Assert.Empty(await AnalyzeObjectsAsync(database: null, $"{table}%42"));
            Assert.Empty(await AnalyzeObjectsAsync(database: null, $"{table}] WHERE _Value"));
        }
        finally
        {
            await ExecuteAsync(connection, $"DROP TABLE IF EXISTS dbo.[{table}];");
        }
    }

    [Fact(Skip = "Requires INTEGRATION=true and MSSQL_CONNECTION_STRING.", SkipUnless = nameof(mssql_mcp.Tests.IntegrationEnvironment.Enabled), SkipType = typeof(mssql_mcp.Tests.IntegrationEnvironment))]
    public async Task AnalyzeIndexes_RealDb_WithDatabase_ReturnsOnlyThatDatabase()
    {
        string first = "IndexScopeA_" + Guid.NewGuid().ToString("N");
        string second = "IndexScopeB_" + Guid.NewGuid().ToString("N");
        string table = "Scoped_" + Guid.NewGuid().ToString("N");
        string query = MissingIndexQuery(table);
        await using SqlConnection connection = new(ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        string original = connection.Database;
        try
        {
            foreach (string database in (string[])[first, second])
            {
                await ExecuteAsync(connection, $"CREATE DATABASE [{database}];");
                await connection.ChangeDatabaseAsync(database, TestContext.Current.CancellationToken);
                await ExecuteAsync(connection, TableSetupSql(table));
                await ExecuteAsync(connection, query);
                await ExecuteAsync(connection, query);
            }

            // Without a database the result still spans the server.
            string[] all = await WaitForObjectsAsync(query, 2);
            Assert.Contains($"[{first}].[dbo].[{table}]", all);
            Assert.Contains($"[{second}].[dbo].[{table}]", all);

            string[] perQuery = await AnalyzeObjectsAsync(first, query);
            Assert.NotEmpty(perQuery);
            Assert.All(perQuery, o => Assert.Equal($"[{first}].[dbo].[{table}]", o));

            string[] workload = await AnalyzeObjectsAsync(first, query: null);
            Assert.NotEmpty(workload);
            Assert.All(workload, o => Assert.StartsWith($"[{first}].", o, StringComparison.Ordinal));
        }
        finally
        {
            await connection.ChangeDatabaseAsync(original, CancellationToken.None);
            foreach (string database in (string[])[first, second])
            {
                await ExecuteAsync(connection, $"""
                    IF DB_ID(N'{database}') IS NOT NULL
                    BEGIN
                        ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                        DROP DATABASE [{database}];
                    END
                    """);
            }
        }
    }

    [Fact(Skip = "Requires INTEGRATION=true and MSSQL_CONNECTION_STRING.", SkipUnless = nameof(mssql_mcp.Tests.IntegrationEnvironment.Enabled), SkipType = typeof(mssql_mcp.Tests.IntegrationEnvironment))]
    public async Task GetTopQueries_RealDb_ReturnsQueries()
    {


        OpsTools tools = CreateTools();
        CallToolResult result = await tools.GetTopQueries(
            database: null, order_by: null, limit: null, CancellationToken.None);

        Assert.False(result.IsError ?? false);
        string json = GetJson(result);
        using JsonDocument doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        // May be empty if there's no workload — but must be an array, not an error.
    }

    [Fact(Skip = "Requires INTEGRATION=true and MSSQL_CONNECTION_STRING.", SkipUnless = nameof(mssql_mcp.Tests.IntegrationEnvironment.Enabled), SkipType = typeof(mssql_mcp.Tests.IntegrationEnvironment))]
    public async Task AnalyzeDbHealth_RealDb_ReturnsFiveChecks()
    {


        OpsTools tools = CreateTools();
        CallToolResult result = await tools.AnalyzeDbHealth(database: null, CancellationToken.None);

        Assert.False(result.IsError ?? false, GetJson(result));
        string json = GetJson(result);
        using JsonDocument doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(5, doc.RootElement.GetArrayLength());

        string[] checks = [.. doc.RootElement.EnumerateArray()
            .Select(r => r.GetProperty("check").GetString() ?? string.Empty)];
        Assert.Contains("database_size", checks);
        Assert.Contains("vlf_count", checks);
        Assert.Contains("index_fragmentation", checks);
        Assert.Contains("stats_staleness", checks);
        Assert.Contains("blocking", checks);
    }
}
