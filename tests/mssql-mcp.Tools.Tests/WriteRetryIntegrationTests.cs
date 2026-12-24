using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using mssql_mcp.Core;
using mssql_mcp.Core.Configuration;
using mssql_mcp.Core.Guard;

namespace mssql_mcp.Tools.Tests;

/// <summary>
/// Makes execute_sql the victim of a real deadlock and counts how often its batch ran.
/// </summary>
[Trait("Category", "Integration")]
public class WriteRetryIntegrationTests
{
    [Theory(Skip = "Requires INTEGRATION=true and MSSQL_CONNECTION_STRING.", SkipUnless = nameof(mssql_mcp.Tests.IntegrationEnvironment.Enabled), SkipType = typeof(mssql_mcp.Tests.IntegrationEnvironment))]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task WriteBatch_ChosenAsDeadlockVictim_RunsAgainOnlyWhenConfigured(bool retryWrites, int expectedRuns)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string connectionString = Environment.GetEnvironmentVariable("MSSQL_CONNECTION_STRING")!;
        string name = $"mssql_mcp_retry_{Guid.NewGuid():N}";
        await using SqlConnection rival = new(connectionString);
        await rival.OpenAsync(ct);
        await RunAsync(rival,
            $"""
            CREATE TABLE dbo.{name}_log (Id int NOT NULL);
            CREATE TABLE dbo.{name}_a (Id int NOT NULL); INSERT dbo.{name}_a VALUES (0);
            CREATE TABLE dbo.{name}_b (Id int NOT NULL); INSERT dbo.{name}_b VALUES (0);
            """, ct);
        try
        {
            // The rival holds b. The batch commits one log row, takes a, and then waits for b.
            await RunAsync(rival, $"SET DEADLOCK_PRIORITY HIGH; BEGIN TRANSACTION; UPDATE dbo.{name}_b SET Id = 1;", ct);
            Task<CallToolResult> batch = CreateTools(connectionString, retryWrites).ExecuteSql(
                $"""
                INSERT dbo.{name}_log VALUES (1);
                BEGIN TRANSACTION;
                UPDATE dbo.{name}_a SET Id = 2;
                UPDATE dbo.{name}_b SET Id = 2;
                COMMIT;
                """, ct);
            while (await RunAsync(rival, "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @@SPID;", ct) == 0)
            {
                Assert.False(batch.IsCompleted, "The batch ended before it waited for the rival.");
                await Task.Delay(50, ct);
            }

            // Asking for a closes the circle; the lower priority makes the batch the victim.
            await RunAsync(rival, $"UPDATE dbo.{name}_a SET Id = 1; COMMIT;", ct);
            CallToolResult result = await batch;

            Assert.Equal(expectedRuns, await RunAsync(rival, $"SELECT COUNT(*) FROM dbo.{name}_log;", ct));
            Assert.Equal(!retryWrites, result.IsError ?? false);
            if (!retryWrites)
            {
                Assert.Contains("SQL1205", Assert.IsType<TextContentBlock>(result.Content[0]).Text, StringComparison.Ordinal);
            }
        }
        finally
        {
            await RunAsync(rival, $"IF @@TRANCOUNT > 0 ROLLBACK; DROP TABLE dbo.{name}_log, dbo.{name}_a, dbo.{name}_b;", CancellationToken.None);
        }
    }

    private static async Task<int> RunAsync(SqlConnection connection, string sql, CancellationToken ct)
    {
        await using SqlCommand command = new(sql, connection);
        return await command.ExecuteScalarAsync(ct) is int value ? value : 0;
    }

    private static SqlTools CreateTools(string connectionString, bool retryWrites)
    {
        MssqlMcpOptions options = new() { ConnectionString = connectionString, AccessMode = AccessMode.Unrestricted, QueryTimeout = 60 };
        SqlExecutor executor = new(connectionString, options.QueryTimeout, retryCount: 2, retryIntervalMin: 1, retryIntervalMax: 2,
            NullLogger<SqlExecutor>.Instance, retryWrites);
        return new SqlTools(executor, new SqlGuard(options, NullLogger<SqlGuard>.Instance), Options.Create(options), NullLogger<SqlTools>.Instance);
    }
}
