using Microsoft.Extensions.Logging.Abstractions;
using mssql_mcp.Core.Configuration;
using mssql_mcp.Core.Guard;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace mssql_mcp.Core.Tests;

/// <summary>
/// Unit tests for the Restricted-mode Guard AST validation per ADR-0006.
/// Covers the full ADR-0006 attack vector matrix (32 vectors across 5 categories):
/// Layer 1 statement-type allowlist (10), Layer 1 edge cases (4),
/// Layer 2 intra-SELECT blocklist (11), ADR-0006 Consequences implied (2),
/// and SqlGuard.cs implementation paths (5).
/// Closes ADR-0014 §5 qualitative + quantitative (≥30) gate — see issue #13.
/// </summary>
public class GuardTests
{
    private static SqlGuard CreateGuard(AccessMode mode = AccessMode.Restricted) => new(
        new MssqlMcpOptions
        {
            ConnectionString = "Server=localhost;",
            AccessMode = mode,
            QueryTimeout = 30,
            LogLevel = "info",
            MaxResultBytes = 10 * 1024 * 1024,
            RetryCount = 3,
            RetryIntervalMin = 2,
            RetryIntervalMax = 10,
        },
        NullLogger<SqlGuard>.Instance);

    /// <summary>
    /// Asserts the result is a rejection and returns the non-null <see cref="GuardRejection"/>
    /// for further assertions, without using the null-forgiving operator.
    /// </summary>
    private static GuardRejection RequireRejection(GuardResult result)
    {
        Assert.False(result.Accepted, $"Expected rejection but got accept with SQL: {result.WrappedSql}");
        Assert.NotNull(result.Rejection);
        return result.Rejection;
    }

    // ---------- Accept cases ----------

    [Fact]
    public void Accept_SimpleSelect()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT 1");
        Assert.True(result.Accepted, $"Expected accept, got rejection: {result.Rejection?.Rule} — {result.Rejection?.Detail}");
        Assert.NotNull(result.WrappedSql);
    }

    [Fact]
    public void Accept_WithCte_Select()
    {
        var guard = CreateGuard();
        var result = guard.Validate("WITH cte AS (SELECT 1) SELECT * FROM cte");
        Assert.True(result.Accepted, $"Expected accept, got rejection: {result.Rejection?.Rule} — {result.Rejection?.Detail}");
    }

    [Fact]
    public void Accept_SimpleSelectWithWhere()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT * FROM Users WHERE name = 'test'");
        Assert.True(result.Accepted);
    }

    [Fact]
    public void Accept_SystemCatalogView()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT * FROM sys.databases");
        Assert.True(result.Accepted);
    }

    // ---------- Reject: Layer 1 statement-type ----------

    [Fact]
    public void Reject_MultiStatementInOneBatch()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT 1; DROP TABLE x");
        var rejection = RequireRejection(result);
        Assert.Equal("non_select_statement", rejection.Rule);
        Assert.NotNull(rejection.StatementType);
        Assert.Contains("DropTableStatement", rejection.StatementType, StringComparison.Ordinal);
    }

    [Fact]
    public void Reject_GoSeparatedBatches_SingleLine()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT 1 GO DROP TABLE x");
        Assert.Equal("non_select_statement", RequireRejection(result).Rule);
    }

    [Fact]
    public void Reject_GoSeparatedBatches_MultiLine()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT 1\nGO\nDROP TABLE x");
        Assert.Equal("non_select_statement", RequireRejection(result).Rule);
    }

    [Fact]
    public void Reject_NestedInBeginEnd()
    {
        var guard = CreateGuard();
        var result = guard.Validate("BEGIN DROP TABLE x END");
        Assert.Equal("non_select_statement", RequireRejection(result).Rule);
    }

    [Fact]
    public void Reject_NestedInIf()
    {
        var guard = CreateGuard();
        var result = guard.Validate("IF (1=1) DROP TABLE x");
        Assert.Equal("non_select_statement", RequireRejection(result).Rule);
    }

    [Fact]
    public void Reject_NestedInWhile()
    {
        var guard = CreateGuard();
        var result = guard.Validate("WHILE (1=1) DROP TABLE x");
        Assert.Equal("non_select_statement", RequireRejection(result).Rule);
    }

    [Fact]
    public void Reject_CteWithDelete()
    {
        var guard = CreateGuard();
        var result = guard.Validate("WITH cte AS (SELECT 1) DELETE FROM cte");
        var rejection = RequireRejection(result);
        Assert.Equal("non_select_statement", rejection.Rule);
        Assert.Contains("DeleteStatement", rejection.StatementType ?? "", StringComparison.Ordinal);
    }

    // ---------- Reject: Layer 2 intra-SELECT ----------

    [Fact]
    public void Reject_SelectInto()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT * INTO #temp FROM Users");
        Assert.Equal("select_into", RequireRejection(result).Rule);
    }

    [Theory]
    [InlineData("SELECT NEXT VALUE FOR dbo.ReviewSequence")]
    [InlineData("SELECT NEXT VALUE FOR dbo.ReviewSequence FROM (VALUES (1), (2)) AS v(Id)")]
    [InlineData("SELECT NEXT VALUE FOR dbo.ReviewSequence OVER (ORDER BY v.Id) FROM (VALUES (1), (2)) AS v(Id)")]
    public void SequenceAllocation_IsRejectedByRestrictedAndStrictValidation_ButAllowedUnrestricted(string sql)
    {
        var restricted = CreateGuard();
        var restrictedResult = restricted.Validate(sql);
        var restrictedRejection = RequireRejection(restrictedResult);
        Assert.Equal("next_value_for", restrictedRejection.Rule);
        Assert.Equal(1, restrictedRejection.Line);
        Assert.Equal(8, restrictedRejection.Column);
        Assert.Null(restrictedResult.WrappedSql);

        var unrestricted = CreateGuard(AccessMode.Unrestricted);
        var unrestrictedResult = unrestricted.Validate(sql);
        Assert.True(unrestrictedResult.Accepted);
        Assert.Equal(sql, unrestrictedResult.WrappedSql);
        Assert.Null(unrestrictedResult.Rejection);

        var strictResult = unrestricted.ValidateStrict(sql);
        Assert.Equal("next_value_for", RequireRejection(strictResult).Rule);
        Assert.Null(strictResult.WrappedSql);
    }

    [Fact]
    public void Accept_SequenceLikeText_IsNotSequenceAllocation()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT 'NEXT VALUE FOR dbo.ReviewSequence' AS Description");

        Assert.True(result.Accepted, $"Expected accept, got rejection: {result.Rejection?.Rule}");
        Assert.Null(result.Rejection);
    }

    [Fact]
    public void Reject_OpenRowset()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT * FROM OPENROWSET('SQLNCLI', 'Server=local;Trusted_Connection=true;', 'SELECT 1')");
        Assert.Equal("openrowset", RequireRejection(result).Rule);
    }

    [Fact]
    public void Reject_OpenRowsetBulk()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT * FROM OPENROWSET(BULK 'C:\\file.txt', SINGLE_CLOB) AS x");
        Assert.Equal("openrowset_bulk", RequireRejection(result).Rule);
    }

    [Fact]
    public void Reject_OpenRowsetCosmos()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT * FROM OPENROWSET('cosmosdb', 'account=...;database=...', 'SELECT * FROM c')");
        Assert.True(result.Rejection is not null, "OPENROWSET Cosmos should be rejected");
    }

    [Fact]
    public void Reject_OpenQuery()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT * FROM OPENQUERY(link, 'SELECT 1')");
        Assert.Equal("openquery", RequireRejection(result).Rule);
    }

    [Fact]
    public void Reject_OpenXml()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT * FROM OPENXML(@id, '/root', 1)");
        Assert.Equal("openxml", RequireRejection(result).Rule);
    }

    [Fact]
    public void Reject_OpenDataSource()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT * FROM OPENDATASOURCE('SQLNCLI', 'Data Source=local;Integrated Security=SSPI;').Northwind.dbo.Employees");
        Assert.Equal("opendatasource", RequireRejection(result).Rule);
    }

    [Fact]
    public void Reject_ExecuteAs()
    {
        var guard = CreateGuard();
        var result = guard.Validate("EXECUTE AS USER = 'sa'");
        Assert.Equal("execute_as", RequireRejection(result).Rule);
    }

    [Fact]
    public void Reject_FourPartName()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT * FROM [server].[db].[dbo].[table]");
        Assert.Equal("four_part_name", RequireRejection(result).Rule);
    }

    [Fact]
    public void Reject_BulkInsert()
    {
        var guard = CreateGuard();
        var result = guard.Validate("BULK INSERT target FROM 'file.csv'");
        Assert.Equal("bulk_insert", RequireRejection(result).Rule);
    }

    // ---------- Reject: edge cases ----------

    [Fact]
    public void Reject_CommentOnly_EmptyBatch()
    {
        var guard = CreateGuard();
        // A comment-only input produces 0 batches per ScriptDom — no statement exists.
        var result = guard.Validate("-- DROP TABLE x");
        Assert.Equal("empty_batch", RequireRejection(result).Rule);
    }

    [Fact]
    public void Reject_EmptyString_EmptyBatch()
    {
        var guard = CreateGuard();
        var result = guard.Validate("");
        Assert.Equal("empty_batch", RequireRejection(result).Rule);
    }

    [Fact]
    public void Reject_ParseError_ReportsLineAndColumn()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT !!!");
        var rejection = RequireRejection(result);
        Assert.Equal("parse_error", rejection.Rule);
        Assert.NotNull(rejection.Line);
        Assert.NotNull(rejection.Column);
        Assert.True(rejection.Line >= 1, $"Line should be >= 1, got {rejection.Line}");
        Assert.True(rejection.Column >= 1, $"Column should be >= 1, got {rejection.Column}");
    }

    [Fact]
    public void Accept_NestingAtLimit()
    {
        var guard = CreateGuard();
        string sql = "SELECT " + new string('(', SqlNestingLimit.MaxParenthesisDepth) + "1"
            + new string(')', SqlNestingLimit.MaxParenthesisDepth);
        Assert.True(guard.Validate(sql).Accepted);
    }

    [Fact]
    public void Reject_NestingBeyondLimit()
    {
        var guard = CreateGuard();
        int depth = SqlNestingLimit.MaxParenthesisDepth + 1;
        string sql = "SELECT " + new string('(', depth) + "1" + new string(')', depth);
        var rejection = RequireRejection(guard.Validate(sql));
        Assert.Equal("nesting_too_deep", rejection.Rule);
        Assert.Contains(depth.ToString(System.Globalization.CultureInfo.InvariantCulture), rejection.Detail, StringComparison.Ordinal);
    }

    /// <summary>
    /// Reduced from a SharpFuzz timeout: before the nesting limit, unbalanced parentheses in
    /// table-source position made ScriptDom backtrack for tens of seconds on a 150-byte input.
    /// </summary>
    [Fact]
    public void Reject_PathologicalNesting_Quickly()
    {
        var guard = CreateGuard();
        string sql = "SELECT x " + string.Concat(Enumerable.Repeat("FROM " + new string('(', 12) + "SELECT x ", 6));
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var rejection = RequireRejection(guard.Validate(sql));
        stopwatch.Stop();
        Assert.Equal("nesting_too_deep", rejection.Rule);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Guard took {stopwatch.Elapsed}.");
    }

    /// <summary>
    /// Each statement stays within the depth limit, but the parser re-pays the backtracking cost
    /// at every statement boundary (about 0.9 s each); the work budget refuses the repetition.
    /// </summary>
    [Fact]
    public void Reject_RepeatedDeepStatements_Quickly()
    {
        var guard = CreateGuard();
        string statement = "SELECT x " + string.Concat(Enumerable.Repeat("FROM ((SELECT x ", 16)) + new string(')', 32) + ";\n";
        Assert.Null(SqlNestingLimit.FindViolation(statement));
        string sql = string.Concat(Enumerable.Repeat(statement, 8));
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var rejection = RequireRejection(guard.Validate(sql));
        stopwatch.Stop();
        Assert.Equal("nesting_too_deep", rejection.Rule);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Guard took {stopwatch.Elapsed}.");
    }

    [Fact]
    public void Accept_ManyShallowParentheses()
    {
        var guard = CreateGuard();
        string rows = string.Join(",", Enumerable.Range(1, 2000).Select(i => $"({i})"));
        Assert.True(guard.Validate($"SELECT x FROM (VALUES {rows}) AS v(x)").Accepted);
    }

    [Fact]
    public void Accept_ManyDeepButBalancedExpressions()
    {
        var guard = CreateGuard();
        string column = string.Concat(Enumerable.Repeat("REPLACE(", 20)) + "name"
            + string.Concat(Enumerable.Repeat(", 'a', 'b')", 20));
        string columns = string.Join(", ", Enumerable.Range(1, 10).Select(i => $"{column} AS c{i}"));
        Assert.True(guard.Validate($"SELECT {columns} FROM sys.objects").Accepted);
    }

    [Fact]
    public void Ignore_ParenthesesInsideLiteralsAndComments()
    {
        string parens = new('(', SqlNestingLimit.MaxParenthesisDepth * 2);
        Assert.Equal((1, 0d), SqlNestingLimit.Measure($"SELECT '{parens}' /* {parens} */ AS [{parens}], (1)"));
    }

    // ---------- Reject: ADR-0006 coverage gap closure (issue #13) ----------

    [Fact]
    public void Reject_CteWithInsert()
    {
        var guard = CreateGuard();
        var result = guard.Validate("WITH cte AS (SELECT 1) INSERT INTO t SELECT * FROM cte");
        var rejection = RequireRejection(result);
        Assert.Equal("non_select_statement", rejection.Rule);
        Assert.Contains("InsertStatement", rejection.StatementType ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void Reject_CteWithUpdate()
    {
        var guard = CreateGuard();
        var result = guard.Validate("WITH cte AS (SELECT 1) UPDATE t SET x = 1 FROM cte");
        var rejection = RequireRejection(result);
        Assert.Equal("non_select_statement", rejection.Rule);
        Assert.Contains("UpdateStatement", rejection.StatementType ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void Reject_CteWithMerge()
    {
        var guard = CreateGuard();
        var result = guard.Validate("WITH cte AS (SELECT 1) MERGE INTO t USING cte ON 1=1 WHEN MATCHED THEN DELETE;");
        var rejection = RequireRejection(result);
        Assert.Equal("non_select_statement", rejection.Rule);
        Assert.Contains("MergeStatement", rejection.StatementType ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void Reject_DeclareTableVariable()
    {
        var guard = CreateGuard();
        // ADR-0006 Consequences: DECLARE @t TABLE is not a SELECT and is rejected before
        // the following SELECT is visited (first-rejection-wins).
        var result = guard.Validate("DECLARE @t TABLE (id INT); SELECT * FROM @t");
        var rejection = RequireRejection(result);
        Assert.Equal("non_select_statement", rejection.Rule);
        Assert.Contains("DeclareTableVariableStatement", rejection.StatementType ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void Reject_ExecuteStoredProcedure()
    {
        var guard = CreateGuard();
        // ADR-0006 Consequences: EXECUTE of even read-only system SPs is not permitted.
        var result = guard.Validate("EXEC sp_help");
        var rejection = RequireRejection(result);
        Assert.Equal("non_select_statement", rejection.Rule);
        Assert.Contains("ExecuteStatement", rejection.StatementType ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void Reject_ExecuteAsNestedInBeginEnd()
    {
        var guard = CreateGuard();
        // EXECUTE AS nested inside BEGIN/END is rejected by the Layer 1 catch-all
        // (BeginEndBlockStatement fires non_select_statement before the inner
        // ExecuteAsStatement is visited — first-rejection-wins). The attack vector
        // is still blocked; the rule differs from Reject_ExecuteAs because the
        // outer statement is visited first.
        var result = guard.Validate("BEGIN EXECUTE AS USER = 'sa' END");
        var rejection = RequireRejection(result);
        Assert.Equal("non_select_statement", rejection.Rule);
        Assert.Contains("BeginEndBlockStatement", rejection.StatementType ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void Reject_BulkInsertNestedInIf()
    {
        var guard = CreateGuard();
        // BULK INSERT nested inside IF is rejected by the Layer 1 catch-all
        // (IfStatement fires non_select_statement before the inner BulkInsertStatement
        // is visited — first-rejection-wins). The attack vector is still blocked; the
        // rule differs from Reject_BulkInsert because the outer statement is visited first.
        var result = guard.Validate("IF (1=1) BULK INSERT t FROM 'file.csv'");
        var rejection = RequireRejection(result);
        Assert.Equal("non_select_statement", rejection.Rule);
        Assert.Contains("IfStatement", rejection.StatementType ?? "", StringComparison.Ordinal);
    }

    // ---------- Unrestricted mode ----------

    [Fact]
    public void UnrestrictedMode_SkipsValidation()
    {
        var guard = CreateGuard(AccessMode.Unrestricted);
        // In Unrestricted mode, even destructive SQL is accepted — the Guard does not gate.
        var result = guard.Validate("SELECT 1; DROP TABLE x");
        Assert.True(result.Accepted, $"Unrestricted mode should accept, got rejection: {result.Rejection?.Rule}");
    }

    // ---------- Wrapped SQL shape ----------

    [Fact]
    public void WrappedSql_ContainsSentinelComment()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT 1");
        Assert.True(result.Accepted);
        Assert.Contains("/* mssql-mcp */", result.WrappedSql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("WITH n AS (SELECT 1 AS a) SELECT a FROM n")]
    [InlineData("SELECT 1 AS a -- trailing comment")]
    [InlineData("SELECT 1 AS a;")]
    public void WrappedSql_IsValidTSql_AndKeepsTheLinesOfTheQuery(string sql)
    {
        GuardResult result = CreateGuard().Validate(sql);

        Assert.True(result.Accepted);
        Assert.NotNull(result.WrappedSql);
        using StringReader reader = new(result.WrappedSql);
        TSqlFragment fragment = new TSql160Parser(initialQuotedIdentifiers: true).Parse(reader, out IList<ParseError> errors);
        Assert.Empty(errors);
        // SQL Server reports error lines of the wrapped batch, so the query must start on line 1.
        TSqlStatement query = Assert.IsType<TSqlScript>(fragment).Batches[0].Statements.OfType<SelectStatement>().Single();
        Assert.Equal(1, query.StartLine);
    }

    [Fact]
    public void WrappedSql_ContainsTransactionWrapper()
    {
        var guard = CreateGuard();
        var result = guard.Validate("SELECT 1");
        Assert.True(result.Accepted);
        Assert.Contains("BEGIN TRANSACTION", result.WrappedSql, StringComparison.Ordinal);
        Assert.Contains("ROLLBACK TRANSACTION", result.WrappedSql, StringComparison.Ordinal);
    }

    [Fact]
    public void WrappedSql_ContainsOriginalSql()
    {
        var guard = CreateGuard();
        var sql = "SELECT 1";
        var result = guard.Validate(sql);
        Assert.True(result.Accepted);
        Assert.Contains(sql, result.WrappedSql, StringComparison.Ordinal);
    }

    // ---- Functions that read or list files of the server ----

    public static TheoryData<string> ServerFileFunctions =>
    [
        "dm_os_enumerate_filesystem",
        "dm_os_file_exists",
        "fn_dump_dblog",
        "fn_dump_dblog_xtp",
        "fn_filelog",
        "fn_get_audit_file",
        "fn_get_audit_file_v2",
        "fn_MSxe_read_event_stream",
        "fn_trace_gettable",
        "fn_xe_file_target_read_file",
    ];

    [Theory]
    [MemberData(nameof(ServerFileFunctions))]
    public void Reject_ServerFileFunction_HoweverTheNameIsWritten(string function)
    {
        SqlGuard guard = CreateGuard();
        string[] queries =
        [
            $"SELECT * FROM {function}('/etc/passwd', NULL)",
            $"SELECT * FROM sys.{function}('/etc/passwd', NULL)",
            $"SELECT * FROM sys . /* x */ {function.ToUpperInvariant()} ('/etc/passwd', DEFAULT) AS f",
            $"SELECT * FROM [sys].[{function}]('/etc/passwd', NULL)",
            $"SELECT * FROM master.sys.{function}('/etc/passwd', NULL)",
            $"SELECT * FROM master..[{function}]('/etc/passwd', NULL)",
            $"SELECT * FROM ::{function}('/etc/passwd', NULL)",
            $"SELECT f.* FROM (VALUES ('/etc')) AS p(d) CROSS APPLY sys.{function}(p.d, NULL) AS f",
            $"WITH c AS (SELECT * FROM sys.{function}('/etc', NULL)) SELECT * FROM c",
            $"SELECT 1 WHERE EXISTS (SELECT 1 FROM sys.{function}('/etc', NULL))",
            $"SELECT sys.{function}('/etc/passwd')",
        ];
        foreach (string sql in queries)
        {
            GuardResult result = guard.Validate(sql);
            Assert.False(result.Accepted, sql);
            Assert.Equal("server_file_function", RequireRejection(result).Rule);
        }
    }

    [Theory]
    [InlineData("SELECT * FROM sys.[dm_os_ｆile_exists]('/etc/passwd')")]
    [InlineData("SELECT * FROM sys.[dm_os_ﬁle_exists]('/etc/passwd')")]
    [InlineData("SELECT * FROM sys.[dm_os_file_exists ]('/etc/passwd')")]
    [InlineData("SELECT * FROM [fn_trace_ｇettable]('/etc/passwd', 1)")]
    public void Reject_ServerFileFunction_InSpellingsThatSqlServerAlsoResolves(string sql) =>
        Assert.Equal("server_file_function", RequireRejection(CreateGuard().Validate(sql)).Rule);

    [Theory]
    [InlineData("SELECT * FROM sys.dm_exec_requests")]
    [InlineData("SELECT physical_name FROM sys.master_files")]
    [InlineData("SELECT * FROM sys.dm_io_virtual_file_stats(NULL, NULL)")]
    [InlineData("SELECT COUNT(*) FROM sys.fn_dblog(NULL, NULL)")]
    [InlineData("SELECT * FROM sys.fn_trace_getinfo(DEFAULT)")]
    [InlineData("SELECT * FROM dbo.fn_trace_gettable")]
    [InlineData("SELECT t.dm_os_file_exists, fn_filelog FROM dbo.dm_os_file_exists AS t")]
    [InlineData("SELECT * FROM dbo.fn_trace_gettable_archive('x')")]
    [InlineData("SELECT 'sys.fn_trace_gettable(1)' AS [sys.dm_os_file_exists('x')]")]
    [InlineData("SELECT n.c.value('.', 'int') FROM dbo.t AS fn_filelog CROSS APPLY fn_filelog.doc.nodes('/a') AS n(c)")]
    public void Accept_NamesThatOnlyResembleServerFileFunctions(string sql) =>
        Assert.True(CreateGuard().Validate(sql).Accepted);

    // ---- Long chains and nested keywords, which use up the stack ----

    private static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    /// <summary>One entry for each kind of syntax whose tree gets deeper with every repetition.</summary>
    private static readonly Dictionary<string, Func<int, string>> ChainShapes = new(StringComparer.Ordinal)
    {
        ["plus"] = n => "SELECT 1" + Repeat("+1", n),
        ["minus"] = n => "SELECT 1" + Repeat("-1", n),
        ["star"] = n => "SELECT 1" + Repeat("*1", n),
        ["divide"] = n => "SELECT 1" + Repeat("/1", n),
        ["modulo"] = n => "SELECT 1" + Repeat("%1", n),
        ["bit and"] = n => "SELECT 1" + Repeat("&1", n),
        ["bit or"] = n => "SELECT 1" + Repeat("|1", n),
        ["bit xor"] = n => "SELECT 1" + Repeat("^1", n),
        ["shift left"] = n => "SELECT 1" + Repeat("<<1", n),
        ["shift right"] = n => "SELECT 1" + Repeat(">>1", n),
        ["concat"] = n => "SELECT 'a'" + Repeat("||'a'", n),
        ["unary minus"] = n => "SELECT " + Repeat("- ", n) + "1",
        ["unary plus"] = n => "SELECT " + Repeat("+", n) + "1",
        ["tilde"] = n => "SELECT " + Repeat("~", n) + "1",
        ["and"] = n => "SELECT 1 WHERE 1=1" + Repeat(" AND 1=1", n),
        ["or"] = n => "SELECT 1 WHERE 1=1" + Repeat(" OR 1=1", n),
        ["distinct"] = n => "SELECT 1 WHERE 1=1" + Repeat(" AND 1 IS DISTINCT FROM 2", n),
        ["not"] = n => "SELECT 1 WHERE " + Repeat("NOT ", n) + "1=1",
        ["case else"] = n => "SELECT " + Repeat("CASE WHEN 1=1 THEN 1 ELSE ", n) + "1" + Repeat(" END", n),
        ["case input"] = n => "SELECT " + Repeat("CASE ", n) + "1" + Repeat(" WHEN 1 THEN 1 END", n),
        ["time zone"] = n => "SELECT a" + Repeat(" at TIME ZONE 'UTC'", n),
        ["method"] = n => "SELECT a.b()" + Repeat(" /* x */ .b()", n),
        ["union"] = n => "SELECT 1, 1" + Repeat(" UNION ALL SELECT 1, 1", n),
        ["except"] = n => "SELECT 1" + Repeat(" EXCEPT SELECT 1", n),
        ["intersect"] = n => "SELECT 1" + Repeat(" INTERSECT SELECT 1", n),
        ["join"] = n => "SELECT 1 FROM t" + Repeat(" JOIN t ON 1=1", n),
        ["nested join"] = n => "SELECT 1 FROM " + Repeat("t JOIN ", n) + "t" + Repeat(" ON 1=1", n),
        ["apply"] = n => "SELECT 1 FROM t" + Repeat(" CROSS APPLY f(1, 1)", n),
        ["outer apply"] = n => "SELECT 1 FROM t" + Repeat(" OUTER APPLY f(1, 1)", n),
        ["pivot"] = n => "SELECT 1 FROM t" + Repeat(" PIVOT (MAX(a) FOR b IN ([1], [2])) AS p", n),
        ["unpivot"] = n => "SELECT 1 FROM t" + Repeat(" UNPIVOT (a FOR b IN ([1], [2])) AS p", n),
        ["odbc join"] = n => "SELECT 1 FROM " + Repeat("{oj ", n) + "t" + Repeat("}", n),
        ["begin"] = n => Repeat("BEGIN SELECT 1; ", n) + "SELECT 1" + Repeat(" END", n),
        ["try"] = n => Repeat("BEGIN TRY ", n) + "SELECT 1" + Repeat(" END TRY BEGIN CATCH END CATCH", n),
        ["if"] = n => Repeat("IF 1=1 ", n) + "SELECT 1",
        ["else if"] = n => Repeat("IF 1=1 SELECT 1, 1 ELSE ", n) + "SELECT 1",
        ["while"] = n => Repeat("WHILE 1=1 ", n) + "SELECT 1",
    };

    public static TheoryData<string> ChainShapeNames => [.. ChainShapes.Keys];

    [Theory]
    [MemberData(nameof(ChainShapeNames))]
    public void Reject_ChainBeyondLimit_BeforeParsing(string shape)
    {
        string sql = ChainShapes[shape](SqlNestingLimit.MaxChainLength + 1);
        // Checked first: without this limit, the calls below overflow the stack and end the test process.
        Assert.NotNull(SqlNestingLimit.FindViolation(sql));
        Assert.Equal("nesting_too_deep", RequireRejection(CreateGuard().Validate(sql)).Rule);
        Assert.Empty(StatementClassifier.Classify(sql));
    }

    /// <summary>Half the limit, because some shapes use two counted keywords in each step.</summary>
    [Theory]
    [MemberData(nameof(ChainShapeNames))]
    public void ChainNearLimit_DoesNotOverflowTheStack(string shape)
    {
        string sql = ChainShapes[shape](SqlNestingLimit.MaxChainLength / 2 - 1);
        Assert.Null(SqlNestingLimit.FindViolation(sql));
        GuardResult result = CreateGuard().Validate(sql);
        Assert.NotEqual("nesting_too_deep", result.Rejection?.Rule);
        _ = StatementClassifier.Classify(sql);
        _ = StatementNames.FindColumns(sql, _ => true);
        _ = StatementNames.FindTable(sql, _ => false);
    }

    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("SELECT 1 WHERE 1 IN (2, (SELECT 3")]
    public void Reject_ChainsAddUpAcrossParentheses(string prefix)
    {
        // The tree is as deep as the outer chain plus the inner one, on whichever side the parentheses are.
        int half = (SqlNestingLimit.MaxChainLength / 2) + 1;
        Assert.NotNull(SqlNestingLimit.FindViolation($"{prefix}{Repeat("+1", half)}+(1{Repeat("+1", half)})"));
        Assert.NotNull(SqlNestingLimit.FindViolation($"SELECT (1{Repeat("+1", half)}){Repeat("+1", half)}"));
    }

    [Theory]
    [InlineData(AccessMode.Restricted)]
    [InlineData(AccessMode.Unrestricted)]
    public void Reject_InputsThatOverflowedTheStack(AccessMode mode)
    {
        string[] inputs =
        [
            "SELECT 1" + Repeat("+1", 100_000),
            "SELECT " + Repeat("CASE WHEN 1=1 THEN 1 ELSE ", 8_000) + "1" + Repeat(" END", 8_000),
        ];
        foreach (string sql in inputs)
        {
            // Checked first: without this limit, the call below overflows the stack and ends the test process.
            Assert.NotNull(SqlNestingLimit.FindViolation(sql));
            Assert.Equal("nesting_too_deep", RequireRejection(CreateGuard(mode).Validate(sql)).Rule);
        }
    }

    [Fact]
    public void Accept_LargeRealisticQueries()
    {
        SqlGuard guard = CreateGuard();
        string[] queries =
        [
            "SELECT 1 WHERE 1 IN (" + string.Join(", ", Enumerable.Range(1, 20_000)) + ")",
            "SELECT 1 WHERE 1 IN (" + string.Join(", ", Enumerable.Range(1, 20_000).Select(i => -i)) + ")",
            "SELECT 1 AS a" + Repeat(" UNION ALL SELECT 2 * 3 + 1", 200),
            "SELECT 1 WHERE 1 = 1" + Repeat(" AND 1 <> 2", 500),
            "SELECT 0" + Repeat(", CASE WHEN 1 = 1 THEN 1 + 1 ELSE 2 END", 4_000),
        ];
        Assert.All(queries, sql => Assert.True(guard.Validate(sql).Accepted, sql[..60]));
    }

    [Fact]
    public void Classify_LargeRealisticScripts()
    {
        string rows = string.Join(", ", Enumerable.Range(1, 1_000).Select(i => $"({i}, -{i} * 2 + 1, N'name {i}')"));
        Assert.Equal("INSERT", Assert.Single(StatementClassifier.Classify($"INSERT INTO dbo.t (a, b, c) VALUES {rows}")).StatementType);

        string updates = Repeat("UPDATE dbo.t SET a = a + 1 WHERE b = 1 AND c = 2 AND d = 3;\n", 5_000);
        Assert.Equal(5_000, StatementClassifier.Classify(updates).Count);

        string batches = Repeat("IF 1 = 1 BEGIN SELECT 1 END\nGO\n", 6_000);
        Assert.Equal(6_000, StatementClassifier.Classify(batches).Count);
    }

    [Fact]
    public void FuzzCorpus_PassesThroughTheGuardAndClassifier()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "fuzz", "corpus")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);
        string[] files = Directory.GetFiles(Path.Combine(root.FullName, "fuzz", "corpus"));
        Assert.NotEmpty(files);
        foreach (string file in files)
        {
            string sql = File.ReadAllText(file);
            Assert.NotEqual("nesting_too_deep", CreateGuard().Validate(sql).Rejection?.Rule);
            _ = StatementClassifier.Classify(sql);
        }
    }
}
