using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using mssql_mcp.Core;
using mssql_mcp.Core.Configuration;

namespace mssql_mcp.Tools.Tests;

/// <summary>list_objects search and get_object_details sections against a real SQL Server.</summary>
[Trait("Category", "Integration")]
public class ObjectSectionIntegrationTests
{
    private const string SkipReason = "Requires INTEGRATION=true and MSSQL_CONNECTION_STRING.";
    private static string ConnectionString => Environment.GetEnvironmentVariable("MSSQL_CONNECTION_STRING")!;

    private readonly string _id = Guid.NewGuid().ToString("N")[..12];
    private string Parent => $"sec_{_id}_[par%ent]";
    private string Child => $"sec_{_id}_child";
    private string View => $"sec_{_id}_view";
    private string Hidden => $"sec_{_id}_hidden";

    [Fact(Skip = SkipReason, SkipUnless = nameof(mssql_mcp.Tests.IntegrationEnvironment.Enabled), SkipType = typeof(mssql_mcp.Tests.IntegrationEnvironment))]
    public async Task SearchAndSections_ReturnTheObjects()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using SqlConnection connection = new(ConnectionString);
        await connection.OpenAsync(ct);
        string parent = SqlHelpers.QuoteIdentifier(Parent);
        try
        {
            await Run(connection, $"""
                CREATE TABLE dbo.{parent} (a int NOT NULL, b int NOT NULL, up_a int NULL, up_b int NULL,
                    CONSTRAINT pk_{_id} PRIMARY KEY (b, a),
                    CONSTRAINT fk_{_id}_self FOREIGN KEY (up_b, up_a) REFERENCES dbo.{parent} (b, a))
                """, ct);
            await Run(connection, $"""
                CREATE TABLE dbo.{Child} (id int NOT NULL CONSTRAINT uq_{_id} UNIQUE, pb int NULL, pa int NULL,
                    qty int NOT NULL CONSTRAINT df_{_id} DEFAULT (7), CONSTRAINT ck_{_id} CHECK (qty > id),
                    CONSTRAINT fk_{_id} FOREIGN KEY (pb, pa) REFERENCES dbo.{parent} (b, a) ON DELETE CASCADE)
                """, ct);
            await Run(connection, $"CREATE VIEW dbo.{View} AS SELECT id FROM dbo.{Child}", ct);
            await Run(connection, $"CREATE PROCEDURE dbo.{Hidden} WITH ENCRYPTION AS SELECT 1", ct);

            // Wildcard characters are literal.
            Assert.Equal(Parent, Assert.Single(Names(await Tools().ListObjects(null, "dbo", "TABLE", null, $"{_id}_[par%", ct))));
            Assert.Empty(Names(await Tools().ListObjects(null, "dbo", "TABLE", null, $"{_id}%child", ct)));
            Assert.Equal(2, Names(await Tools().ListObjects(connection.Database, "dbo", "TABLE", null, _id, ct)).Length);

            string[] outgoing =
            [
                $"fk_{_id}|outgoing|1|{Child}.pb>{Parent}.b|CASCADE",
                $"fk_{_id}|outgoing|2|{Child}.pa>{Parent}.a|CASCADE",
            ];
            string[] self =
            [
                $"fk_{_id}_self|outgoing|1|{Parent}.up_b>{Parent}.b|NO_ACTION",
                $"fk_{_id}_self|outgoing|2|{Parent}.up_a>{Parent}.a|NO_ACTION",
                .. outgoing.Select(key => key.Replace("outgoing", "incoming", StringComparison.Ordinal)),
            ];
            Assert.Equal(outgoing, Keys(await Section(Child, "foreign_keys", ct)));
            Assert.Equal(outgoing, Keys(await Section(Child, "foreign_keys", ct, connection.Database)));
            Assert.Equal(self, Keys(await Section(Parent, "FOREIGN_KEYS", ct)));

            string[] parentConstraints = [$"pk_{_id}|PRIMARY_KEY|b|1|", $"pk_{_id}|PRIMARY_KEY|a|2|"];
            Assert.Equal(parentConstraints, Constraints(await Section(Parent, "constraints", ct)));
            string[] childConstraints = [$"uq_{_id}|UNIQUE|id|1|", $"ck_{_id}|CHECK|||([qty]>[id])", $"df_{_id}|DEFAULT|qty||((7))"];
            Assert.Equal(childConstraints, Constraints(await Section(Child, "constraints", ct)));

            JsonElement view = Assert.Single(Rows(await Section(View, "definition", ct)));
            Assert.Contains("CREATE VIEW", view.GetProperty("definition").GetString(), StringComparison.Ordinal);
            Assert.Equal(JsonValueKind.Null, view.GetProperty("note").ValueKind);
            JsonElement hidden = Assert.Single(Rows(await Section(Hidden, "definition", ct)));
            Assert.Equal(JsonValueKind.Null, hidden.GetProperty("definition").ValueKind);
            Assert.Contains("encrypted", hidden.GetProperty("note").GetString(), StringComparison.Ordinal);

            await Assert.ThrowsAsync<McpException>(() => Section(Child, "definition", ct));
            await Assert.ThrowsAsync<McpException>(() => Section(View, "foreign_keys", ct));
            await Assert.ThrowsAsync<McpException>(() => Section(Child, "nope", ct));
        }
        finally
        {
            await Run(connection, $"DROP PROCEDURE IF EXISTS dbo.{Hidden}; DROP VIEW IF EXISTS dbo.{View}; DROP TABLE IF EXISTS dbo.{Child}; DROP TABLE IF EXISTS dbo.{parent}", CancellationToken.None);
        }
    }

    [Fact(Skip = SkipReason, SkipUnless = nameof(mssql_mcp.Tests.IntegrationEnvironment.Enabled), SkipType = typeof(mssql_mcp.Tests.IntegrationEnvironment))]
    public async Task SchemaThatExistsOnlyInAnotherDatabase_IsResolvedThere()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string database = $"mssql_mcp_sec_{_id}";
        await using SqlConnection connection = new(ConnectionString);
        await connection.OpenAsync(ct);
        await Run(connection, $"CREATE DATABASE {database}", ct);
        try
        {
            await Run(connection, $"EXEC {database}.sys.sp_executesql N'CREATE SCHEMA other'; EXEC {database}.sys.sp_executesql N'CREATE TABLE other.T (x int)'", ct);

            JsonElement table = Assert.Single(Rows(await Tools().ListObjects(database, "other", null, null, ct: ct)));
            Assert.Equal("other", table.GetProperty("schema").GetString());
            CallToolResult details = await Tools().GetObjectDetails(database, "other", "T", null, ct: ct);
            Assert.Equal("x", Rows(details)[0].GetProperty("name").GetString());
        }
        finally
        {
            await Run(connection, $"ALTER DATABASE {database} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {database}", CancellationToken.None);
        }
    }

    private static Task<CallToolResult> Section(string name, string section, CancellationToken ct, string? database = null) =>
        Tools().GetObjectDetails(database, "dbo", name, null, section, ct);

    private static JsonElement[] Rows(CallToolResult result)
    {
        Assert.False(result.IsError ?? false);
        using JsonDocument document = JsonDocument.Parse(Assert.IsType<TextContentBlock>(result.Content[0]).Text);
        return [.. document.RootElement.Clone().EnumerateArray()];
    }

    private static string[] Names(CallToolResult result) => [.. Rows(result).Select(row => row.GetProperty("name").GetString()!)];

    private static string[] Keys(CallToolResult result) => [.. Rows(result).Select(row =>
        $"{Text(row, "name")}|{Text(row, "direction")}|{Text(row, "ordinal")}|{Text(row, "table")}.{Text(row, "column")}>{Text(row, "referenced_table")}.{Text(row, "referenced_column")}|{Text(row, "on_delete")}")];

    private static string[] Constraints(CallToolResult result) => [.. Rows(result).Select(row =>
        $"{Text(row, "name")}|{Text(row, "type")}|{Text(row, "column")}|{Text(row, "ordinal")}|{Text(row, "definition")}")];

    private static string Text(JsonElement row, string property) => row.GetProperty(property).ToString();

    private static async Task Run(SqlConnection connection, string sql, CancellationToken ct)
    {
        await using SqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static DatabaseTools Tools()
    {
        MssqlMcpOptions options = new()
        {
            ConnectionString = ConnectionString,
            AccessMode = AccessMode.Restricted,
            QueryTimeout = 30,
            LogLevel = "info",
            MaxResultBytes = 10 * 1024 * 1024,
            RetryCount = 0,
            RetryIntervalMin = 2,
            RetryIntervalMax = 10,
        };
        return new DatabaseTools(new SqlExecutor(ConnectionString, 30, 0, 2, 10, NullLogger<SqlExecutor>.Instance),
            Options.Create(options), NullLogger<DatabaseTools>.Instance);
    }
}
