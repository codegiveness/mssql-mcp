using System.Collections;
using mssql_mcp.Core.Configuration;

namespace mssql_mcp.Core.Tests;

/// <summary>
/// Tests for MssqlMcpOptions.Parse — env+CLI precedence and validation per ADR-0015.
/// </summary>
public class OptionsTests
{
    private static IDictionary EmptyEnv => new Hashtable();

    private static IDictionary Env(params (string key, string value)[] pairs)
    {
        var dict = new Hashtable(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, string value) in pairs)
        {
            dict[key] = value;
        }
        return dict;
    }

    [Fact]
    public void Parse_MissingConnectionString_ThrowsWithClearMessage()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MssqlMcpOptions.Parse([], EmptyEnv));
        Assert.Contains("[startup]", ex.Message);
        Assert.Contains("connection string", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_CliConnectionString_UsedWhenEnvNotSet()
    {
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=localhost;Database=Test;"],
            EmptyEnv);
        Assert.Equal("Server=localhost;Database=Test;", options.ConnectionString);
    }

    [Fact]
    public void Parse_EnvConnectionString_WinsOverCli()
    {
        var env = Env(("MSSQL_CONNECTION_STRING", "Server=env;Database=Env;"));
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=cli;Database=Cli;"],
            env);
        Assert.Equal("Server=env;Database=Env;", options.ConnectionString);
    }

    [Fact]
    public void Parse_ConnectionString_EqualsForm_Parsed()
    {
        var options = MssqlMcpOptions.Parse(
            ["--connection-string=Server=eq;Database=Eq;"],
            EmptyEnv);
        Assert.Equal("Server=eq;Database=Eq;", options.ConnectionString);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(null, "true", true)]
    [InlineData("--retry-writes", null, true)]
    [InlineData("--retry-writes=false", "true", false)]
    public void Parse_RetryWrites_CliWinsOverEnv_AndDefaultsToOff(string? flag, string? env, bool expected)
    {
        var variables = new Dictionary<string, string>();
        if (env is not null)
        {
            variables["MSSQL_RETRY_WRITES"] = env;
        }

        MssqlMcpOptions options = MssqlMcpOptions.Parse(
            flag is null ? ["--connection-string", "Server=x;"] : ["--connection-string", "Server=x;", flag],
            variables);

        Assert.Equal(expected, options.RetryWrites);
    }

    [Fact]
    public void Parse_RetryWrites_RejectsOtherValues()
    {
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;", "--retry-writes=maybe"], new Dictionary<string, string>()));
        Assert.StartsWith("[startup] Invalid retry writes value 'maybe'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_Defaults_Applied()
    {
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;"],
            EmptyEnv);
        Assert.Equal(AccessMode.Restricted, options.AccessMode);
        Assert.Equal(30, options.QueryTimeout);
        Assert.Equal("info", options.LogLevel);
        Assert.Null(options.LogFile);
        Assert.Equal(10 * 1024 * 1024L, options.MaxResultBytes);
        Assert.Equal(3, options.RetryCount);
        Assert.Equal(2, options.RetryIntervalMin);
        Assert.Equal(10, options.RetryIntervalMax);
        Assert.Equal(50 * 1024 * 1024L, options.LogFileMaxBytes);
        Assert.Equal(3, options.LogFileMaxRolls);
    }

    [Fact]
    public void Parse_EnvLogFileMaxBytes_Applied()
    {
        var env = Env(("MSSQL_LOG_FILE_MAX_BYTES", "1024"));
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;"],
            env);
        Assert.Equal(1024L, options.LogFileMaxBytes);
    }

    [Fact]
    public void Parse_EnvLogFileMaxBytes_Zero_DisablesRotation()
    {
        var env = Env(("MSSQL_LOG_FILE_MAX_BYTES", "0"));
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;"],
            env);
        Assert.Equal(0L, options.LogFileMaxBytes);
    }

    [Fact]
    public void Parse_EnvLogFileMaxBytes_Negative_Throws()
    {
        var env = Env(("MSSQL_LOG_FILE_MAX_BYTES", "-1"));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MssqlMcpOptions.Parse(
                ["--connection-string", "Server=x;"],
                env));
        Assert.Contains("[startup]", ex.Message);
        Assert.Contains("log file max bytes", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("-1", ex.Message);
    }

    [Fact]
    public void Parse_EnvLogFileMaxBytes_InvalidValue_Throws()
    {
        var env = Env(("MSSQL_LOG_FILE_MAX_BYTES", "abc"));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MssqlMcpOptions.Parse(
                ["--connection-string", "Server=x;"],
                env));
        Assert.Contains("log file max bytes", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("abc", ex.Message);
    }

    [Fact]
    public void Parse_EnvLogFileMaxRolls_Applied()
    {
        var env = Env(("MSSQL_LOG_FILE_MAX_ROLLS", "5"));
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;"],
            env);
        Assert.Equal(5, options.LogFileMaxRolls);
    }

    [Fact]
    public void Parse_EnvLogFileMaxRolls_Negative_Throws()
    {
        var env = Env(("MSSQL_LOG_FILE_MAX_ROLLS", "-1"));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MssqlMcpOptions.Parse(
                ["--connection-string", "Server=x;"],
                env));
        Assert.Contains("[startup]", ex.Message);
        Assert.Contains("log file max rolls", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("-1", ex.Message);
    }

    [Fact]
    public void Parse_EnvLogFileMaxRolls_InvalidValue_Throws()
    {
        var env = Env(("MSSQL_LOG_FILE_MAX_ROLLS", "abc"));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MssqlMcpOptions.Parse(
                ["--connection-string", "Server=x;"],
                env));
        Assert.Contains("log file max rolls", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("abc", ex.Message);
    }

    [Fact]
    public void Parse_CliAccessMode_WinsOverEnv()
    {
        var env = Env(("MSSQL_ACCESS_MODE", "restricted"));
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;", "--access-mode", "unrestricted"],
            env);
        Assert.Equal(AccessMode.Unrestricted, options.AccessMode);
    }

    [Fact]
    public void Parse_EnvAccessMode_Applied()
    {
        var env = Env(("MSSQL_ACCESS_MODE", "unrestricted"));
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;"],
            env);
        Assert.Equal(AccessMode.Unrestricted, options.AccessMode);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("-1")]
    [InlineData("Restricted, Unrestricted")]
    public void Parse_AccessModeRejectsNumericAndCombinedValues(string mode)
    {
        Assert.Throws<InvalidOperationException>(() => MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;", "--access-mode", mode], EmptyEnv));
        Assert.Throws<InvalidOperationException>(() => MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;"], Env(("MSSQL_ACCESS_MODE", mode))));
    }

    [Theory]
    [InlineData("  ReStRiCtEd  ", AccessMode.Restricted)]
    [InlineData("  UnReStRiCtEd  ", AccessMode.Unrestricted)]
    public void Parse_AccessModeAcceptsNamesWithWhitespaceAndCase(string mode, AccessMode expected)
    {
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;", "--access-mode", mode], EmptyEnv);
        Assert.Equal(expected, options.AccessMode);
    }

    [Fact]
    public void Parse_CliQueryTimeout_WinsOverEnv()
    {
        var env = Env(("MSSQL_QUERY_TIMEOUT", "60"));
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;", "--query-timeout", "90"],
            env);
        Assert.Equal(90, options.QueryTimeout);
    }

    [Fact]
    public void Parse_UnrestrictedMode_DefaultTimeoutIsZero()
    {
        var env = Env(("MSSQL_ACCESS_MODE", "unrestricted"));
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;"],
            env);
        Assert.Equal(0, options.QueryTimeout);
    }

    [Fact]
    public void Parse_InvalidAccessMode_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MssqlMcpOptions.Parse(
                ["--connection-string", "Server=x;", "--access-mode", "bogus"],
                EmptyEnv));
        Assert.Contains("[startup]", ex.Message);
        Assert.Contains("access mode", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("bogus", ex.Message);
        Assert.Contains("restricted", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_InvalidEnvAccessMode_Throws()
    {
        var env = Env(("MSSQL_ACCESS_MODE", "nonsense"));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MssqlMcpOptions.Parse(
                ["--connection-string", "Server=x;"],
                env));
        Assert.Contains("[startup]", ex.Message);
        Assert.Contains("nonsense", ex.Message);
    }

    [Fact]
    public void Parse_InvalidQueryTimeout_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MssqlMcpOptions.Parse(
                ["--connection-string", "Server=x;", "--query-timeout", "abc"],
                EmptyEnv));
        Assert.Contains("query timeout", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("abc", ex.Message);
    }

    [Fact]
    public void Parse_NegativeQueryTimeout_Throws()
    {
        Assert.Throws<InvalidOperationException>(() =>
            MssqlMcpOptions.Parse(
                ["--connection-string", "Server=x;", "--query-timeout", "-5"],
                EmptyEnv));
    }

    [Fact]
    public void Parse_CliLogLevel_WinsOverEnv()
    {
        var env = Env(("MSSQL_LOG_LEVEL", "info"));
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;", "--log-level", "debug"],
            env);
        Assert.Equal("debug", options.LogLevel);
    }

    [Fact]
    public void Parse_EnvLogFile_Applied()
    {
        var env = Env(("MSSQL_LOG_FILE", "/var/log/mssql-mcp.log"));
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;"],
            env);
        Assert.Equal("/var/log/mssql-mcp.log", options.LogFile);
    }

    [Fact]
    public void Parse_EnvMaxResultBytes_Applied()
    {
        var env = Env(("MSSQL_MAX_RESULT_BYTES", "5242880"));
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;"],
            env);
        Assert.Equal(5_242_880L, options.MaxResultBytes);
    }

    [Fact]
    public void Parse_EnvRetryCount_Applied()
    {
        var env = Env(("MSSQL_RETRY_COUNT", "5"));
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;"],
            env);
        Assert.Equal(5, options.RetryCount);
    }

    [Fact]
    public void Parse_EnvRetryInterval_Applied()
    {
        var env = Env(("MSSQL_RETRY_INTERVAL", "5"));
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;"],
            env);
        Assert.Equal(5, options.RetryIntervalMin);
    }

    [Fact]
    public void Parse_EnvRetryIntervalMax_Applied()
    {
        var env = Env(("MSSQL_RETRY_INTERVAL", "3"), ("MSSQL_RETRY_INTERVAL_MAX", "20"));
        var options = MssqlMcpOptions.Parse(
            ["--connection-string", "Server=x;"],
            env);
        Assert.Equal(3, options.RetryIntervalMin);
        Assert.Equal(20, options.RetryIntervalMax);
    }

    [Fact]
    public void Parse_EnvRetryIntervalMax_InvalidValue_Throws()
    {
        var env = Env(("MSSQL_RETRY_INTERVAL_MAX", "abc"));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MssqlMcpOptions.Parse(
                ["--connection-string", "Server=x;"],
                env));
        Assert.Contains("retry interval max", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_EnvVarNames_CaseInsensitive()
    {
        var env = Env(("mssql_connection_string", "Server=lower;"));
        var options = MssqlMcpOptions.Parse([], env);
        Assert.Equal("Server=lower;", options.ConnectionString);
    }

    [Theory]
    [InlineData("--connection-string")]
    [InlineData("--access-mode")]
    [InlineData("--query-timeout")]
    [InlineData("--log-level")]
    public void FindFlagWithoutValue_ValueFlagAtTheEnd_NamesTheFlag_AndParseIgnoresIt(string flag)
    {
        var options = MssqlMcpOptions.Parse([flag], Env(("MSSQL_CONNECTION_STRING", "Server=x;")));

        Assert.Equal("Server=x;", options.ConnectionString);
        Assert.Equal(flag, MssqlMcpOptions.FindFlagWithoutValue([flag]));
        Assert.Null(MssqlMcpOptions.FindFlagWithoutValue([flag, "value"]));
        Assert.Null(MssqlMcpOptions.FindFlagWithoutValue([flag + "="]));
    }

    [Theory]
    [InlineData("Server=x;Authentication=Active Directory Default")]
    [InlineData("Server=x;authentication = ActiveDirectoryManagedIdentity")]
    [InlineData("Server=x;Authentication=\"active directory integrated\"")]
    public void Parse_EntraAuthentication_IsRefusedWithoutRepeatingTheConnectionString(string connectionString)
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => MssqlMcpOptions.Parse([], Env(("MSSQL_CONNECTION_STRING", connectionString))));
        Assert.StartsWith("[startup] Unsupported authentication method", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Server=x", ex.Message);
    }

    [Theory]
    [InlineData("Server=x;Authentication=SqlPassword")]
    [InlineData("Server=x;Integrated Security=True")]
    [InlineData("not a connection string")]
    public void Parse_KeepsConnectionStringsWithoutEntraAuthentication(string connectionString)
    {
        var options = MssqlMcpOptions.Parse([], Env(("MSSQL_CONNECTION_STRING", connectionString)));
        Assert.Equal(connectionString, options.ConnectionString);
    }

    [Fact]
    public void Parse_UnknownEnvVars_Ignored()
    {
        var env = Env(("MSSQL_UNKNOWN_VAR", "ignored"), ("MSSQL_CONNECTION_STRING", "Server=x;"));
        var options = MssqlMcpOptions.Parse([], env);
        Assert.Equal("Server=x;", options.ConnectionString);
    }
}
