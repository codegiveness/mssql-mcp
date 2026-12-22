using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using mssql_mcp.Core;
using mssql_mcp.Core.Configuration;
using mssql_mcp.Core.Guard;

namespace mssql_mcp.Tools.Tests;

/// <summary>Wrong-name errors against a real SQL Server: the added names, and the cases that must add nothing.</summary>
[Trait("Category", "Integration")]
public class NameSuggestionIntegrationTests
{
    private const string SkipReason = "Requires INTEGRATION=true and MSSQL_CONNECTION_STRING.";
    private static string ConnectionString => Environment.GetEnvironmentVariable("MSSQL_CONNECTION_STRING")!;

    private readonly string _id = Guid.NewGuid().ToString("N")[..12];
    private string Feature => $"hint_{_id}_feature";
    private string Owner => $"hint_{_id}_owner";
    private string Procedure => $"hint_{_id}_proc";

    [Fact(Skip = SkipReason, SkipUnless = nameof(mssql_mcp.Tests.IntegrationEnvironment.Enabled), SkipType = typeof(mssql_mcp.Tests.IntegrationEnvironment))]
    public async Task WrongNames_ReturnRealNames()
    {
        await WithTables(async (database, ct) =>
        {
            string columns = $$"""{"schema":"dbo","table":"{{Feature}}","columns":["feature_id","title"],"truncated":false}""";
            string only = $$"""{"tables":[{{columns}}],"truncated":false}""";

            // owner has "id", so only the feature reference is wrong although the server names just 'id'.
            string join = $"SELECT o.id, f.id FROM dbo.{Feature} f JOIN dbo.{Owner} o ON o.feature_id = f.feature_id";
            foreach (AccessMode mode in new[] { AccessMode.Restricted, AccessMode.Unrestricted })
            {
                JsonElement error = Error(await Sql(mode).ExecuteSql(join, ct));
                Assert.Equal("SQL207", error.GetProperty("code").GetString());
                Assert.Equal(only, error.GetProperty("available_columns").GetRawText());
                Assert.False(error.TryGetProperty("similar_relations", out _));
            }
            Assert.Equal(only, Error(await Plan().ExplainQuery(join, null, ct)).GetProperty("available_columns").GetRawText());

            // Cross-database name, two spellings of one table, and two wrong columns in one statement.
            Assert.Equal(only, Error(await Sql().ExecuteSql($"SELECT nope, nada FROM {SqlHelpers.QuoteIdentifier(database)}.dbo.{Feature}", ct))
                .GetProperty("available_columns").GetRawText());
            Assert.Equal(only, Error(await Sql().ExecuteSql($"SELECT nope FROM {Feature} UNION ALL SELECT nope FROM dbo.{Feature}", ct))
                .GetProperty("available_columns").GetRawText());

            // Unrestricted DML goes through the non-query path.
            Assert.Equal(only, Error(await Sql(AccessMode.Unrestricted).ExecuteSql($"UPDATE dbo.{Feature} SET nope = 1", ct))
                .GetProperty("available_columns").GetRawText());

            // System views.
            Assert.Contains("\"object_id\"", Error(await Sql().ExecuteSql("SELECT nope FROM sys.tables", ct))
                .GetProperty("available_columns").GetRawText(), StringComparison.Ordinal);

            JsonElement wrongTable = Error(await Sql().ExecuteSql($"SELECT * FROM dbo.{Feature}s", ct));
            Assert.Equal("SQL208", wrongTable.GetProperty("code").GetString());
            Assert.Equal($$"""{"schema":"dbo","name":"{{Feature}}"}""", wrongTable.GetProperty("similar_relations").GetProperty("relations")[0].GetRawText());
            Assert.False(wrongTable.TryGetProperty("available_columns", out _));
            Assert.Equal(Feature, Error(await Plan().ExplainQuery($"SELECT * FROM {SqlHelpers.QuoteIdentifier(database)}.dbo.{Feature}s", null, ct))
                .GetProperty("similar_relations").GetProperty("relations")[0].GetProperty("name").GetString());
            Assert.Equal("dm_exec_sessions", Error(await Sql().ExecuteSql("SELECT * FROM sys.dm_exec_session", ct))
                .GetProperty("similar_relations").GetProperty("relations")[0].GetProperty("name").GetString());
        });
    }

    [Fact(Skip = SkipReason, SkipUnless = nameof(mssql_mcp.Tests.IntegrationEnvironment.Enabled), SkipType = typeof(mssql_mcp.Tests.IntegrationEnvironment))]
    public async Task UncertainOrForeignErrors_AddNothing()
    {
        await WithTables(async (_, ct) =>
        {
            foreach (string sql in new[]
            {
                $"WITH c AS (SELECT title FROM dbo.{Feature}) SELECT nope FROM c",
                $"SELECT nope FROM dbo.{Feature} f CROSS JOIN (SELECT 1 AS x) d",
                $"EXEC dbo.{Procedure}; SELECT nope FROM #missing",
                $"SELECT zz.title FROM dbo.{Feature} f",
                "SELECT * FROM no_such_database_here.dbo.t",
                "SELECT 1/0",
            })
            {
                JsonElement error = Error(await Sql(AccessMode.Unrestricted).ExecuteSql(sql, ct));
                Assert.Equal("SQL", error.GetProperty("error").GetString());
                Assert.False(error.TryGetProperty("available_columns", out JsonElement _), sql);
                Assert.False(error.TryGetProperty("similar_relations", out JsonElement _), sql);
            }
        });
    }

    [Fact(Skip = SkipReason, SkipUnless = nameof(mssql_mcp.Tests.IntegrationEnvironment.Enabled), SkipType = typeof(mssql_mcp.Tests.IntegrationEnvironment))]
    public async Task CanceledLookup_ReturnsNull()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using SqlConnection connection = new(ConnectionString);
        await connection.OpenAsync(ct);
        await using SqlCommand command = new("SELECT nope FROM sys.tables", connection);
        SqlException failure = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteReaderAsync(ct));
        Assert.NotNull(await Executor().FindNameSuggestionsAsync(failure, command.CommandText, ct));
        Assert.Null(await Executor().FindNameSuggestionsAsync(failure, command.CommandText, new CancellationToken(canceled: true)));
    }

    private async Task WithTables(Func<string, CancellationToken, Task> test)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using SqlConnection connection = new(ConnectionString);
        await connection.OpenAsync(ct);
        try
        {
            await Run(connection, $"CREATE TABLE dbo.{Feature} (feature_id int NOT NULL, title nvarchar(50) NULL)", ct);
            await Run(connection, $"CREATE TABLE dbo.{Owner} (id int NOT NULL, feature_id int NOT NULL)", ct);
            await Run(connection, $"CREATE PROCEDURE dbo.{Procedure} AS SELECT * FROM dbo.{Feature}s", ct);
            await test(connection.Database, ct);
        }
        finally
        {
            await Run(connection, $"DROP PROCEDURE IF EXISTS dbo.{Procedure}; DROP TABLE IF EXISTS dbo.{Feature}, dbo.{Owner}", CancellationToken.None);
        }
    }

    private static async Task Run(SqlConnection connection, string sql, CancellationToken ct)
    {
        await using SqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static JsonElement Error(CallToolResult result)
    {
        Assert.True(result.IsError);
        using JsonDocument document = JsonDocument.Parse(Assert.IsType<TextContentBlock>(result.Content[0]).Text);
        return document.RootElement.Clone();
    }

    private static MssqlMcpOptions BuildOptions(AccessMode mode) => new()
    {
        ConnectionString = ConnectionString,
        AccessMode = mode,
        QueryTimeout = 30,
        LogLevel = "info",
        MaxResultBytes = 10 * 1024 * 1024,
        RetryCount = 0,
        RetryIntervalMin = 2,
        RetryIntervalMax = 10,
    };

    private static SqlExecutor Executor() => new(ConnectionString, 30, 0, 2, 10, NullLogger<SqlExecutor>.Instance);

    private static SqlTools Sql(AccessMode mode = AccessMode.Restricted)
    {
        MssqlMcpOptions options = BuildOptions(mode);
        return new SqlTools(Executor(), new SqlGuard(options, NullLogger<SqlGuard>.Instance), Options.Create(options), NullLogger<SqlTools>.Instance);
    }

    private static PlanTools Plan()
    {
        MssqlMcpOptions options = BuildOptions(AccessMode.Restricted);
        return new PlanTools(Executor(), new SqlGuard(options, NullLogger<SqlGuard>.Instance), Options.Create(options), NullLogger<PlanTools>.Instance);
    }
}
