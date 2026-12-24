using MssqlMcp.Core.Configuration;

namespace MssqlMcp.Core.Tests;

/// <summary>
/// Tests for <see cref="CliDispatch.Dispatch"/> — the pure pre-Parse arg dispatcher.
/// Verifies --version, --help/-h, and RunServer routing per ADR-0031.
/// </summary>
public class CliDispatchTests
{
    [Fact]
    public void DispatchVersionFlagReturnsVersion()
    {
        CliDispatchResult result = CliDispatch.Dispatch(["--version"]);
        Assert.IsType<CliDispatchResult.Version>(result);
    }

    [Fact]
    public void DispatchHelpFlagReturnsHelp()
    {
        CliDispatchResult result = CliDispatch.Dispatch(["--help"]);
        Assert.IsType<CliDispatchResult.Help>(result);
    }

    [Fact]
    public void DispatchShortHelpFlagReturnsHelp()
    {
        CliDispatchResult result = CliDispatch.Dispatch(["-h"]);
        Assert.IsType<CliDispatchResult.Help>(result);
    }

    [Fact]
    public void DispatchHelpWithOtherFlagsReturnsHelp()
    {
        CliDispatchResult result = CliDispatch.Dispatch(["--help", "--connection-string", "x"]);
        Assert.IsType<CliDispatchResult.Help>(result);
    }

    [Fact]
    public void DispatchVersionWithHelpReturnsHelp()
    {
        // Help takes precedence over version per ADR-0031.
        CliDispatchResult result = CliDispatch.Dispatch(["--version", "--help"]);
        Assert.IsType<CliDispatchResult.Help>(result);
    }

    [Fact]
    public void DispatchNoArgsReturnsRunServer()
    {
        CliDispatchResult result = CliDispatch.Dispatch([]);
        Assert.IsType<CliDispatchResult.RunServer>(result);
    }

    [Fact]
    public void DispatchConnectionStringReturnsRunServer()
    {
        CliDispatchResult result = CliDispatch.Dispatch(["--connection-string", "Server=x;"]);
        Assert.IsType<CliDispatchResult.RunServer>(result);
    }

    [Fact]
    public void DispatchConnectionStringConsumesNextTokenAsValue()
    {
        // --connection-string consumes the next token as its value,
        // so "upgrade" is not treated as an unknown flag here (that's #59).
        CliDispatchResult result = CliDispatch.Dispatch(["--connection-string", "upgrade"]);
        Assert.IsType<CliDispatchResult.RunServer>(result);
    }

    [Fact]
    public void DispatchValidateFlagReturnsRunServer()
    {
        CliDispatchResult result = CliDispatch.Dispatch(["--validate"]);
        Assert.IsType<CliDispatchResult.RunServer>(result);
    }

    [Fact]
    public void DispatchConnectionStringEqualsFormDoesNotConsumeNextToken()
    {
        // --connection-string=x is self-contained; the next token is a real flag.
        CliDispatchResult result = CliDispatch.Dispatch(["--connection-string=x", "--help"]);
        Assert.IsType<CliDispatchResult.Help>(result);
    }

    [Fact]
    public void DispatchConnectionStringConsumesVersionAsValue()
    {
        // --connection-string --version: --version is the connection string value,
        // not a version flag. Should return RunServer.
        CliDispatchResult result = CliDispatch.Dispatch(["--connection-string", "--version"]);
        Assert.IsType<CliDispatchResult.RunServer>(result);
    }

    [Fact]
    public void DispatchHelpAfterConnectionStringValueReturnsHelp()
    {
        // --connection-string x --help: --help comes after the consumed value.
        CliDispatchResult result = CliDispatch.Dispatch(["--connection-string", "x", "--help"]);
        Assert.IsType<CliDispatchResult.Help>(result);
    }

    [Fact]
    public void UsageTextContainsUpdateSection()
    {
        Assert.Contains("To update", CliDispatch.UsageText);
        Assert.Contains("npm install -g @codegiveness/mssql-mcp@latest", CliDispatch.UsageText);
        Assert.Contains("dotnet tool update -g codegiveness.mssql-mcp", CliDispatch.UsageText);
    }

    [Fact]
    public void UsageTextContainsAllRecognizedFlags()
    {
        Assert.Contains("--version", CliDispatch.UsageText);
        Assert.Contains("--help", CliDispatch.UsageText);
        Assert.Contains("-h", CliDispatch.UsageText);
        Assert.Contains("--validate", CliDispatch.UsageText);
        Assert.Contains("--connection-string", CliDispatch.UsageText);
        Assert.Contains("--access-mode", CliDispatch.UsageText);
        Assert.Contains("--query-timeout", CliDispatch.UsageText);
        Assert.Contains("--log-level", CliDispatch.UsageText);
        Assert.Contains("--retry-writes", CliDispatch.UsageText);
    }

    [Theory]
    [InlineData("--retry-writes")]
    [InlineData("--retry-writes=false")]
    public void DispatchRetryWritesStartsTheServer(string flag)
    {
        Assert.IsType<CliDispatchResult.RunServer>(CliDispatch.Dispatch([flag]));
        // The bare flag takes no value, so the next token is still checked.
        Assert.IsType<CliDispatchResult.UnknownArgument>(CliDispatch.Dispatch([flag, "upgrade"]));
    }

    [Fact]
    public void UsageTextContainsEnvVarHints()
    {
        Assert.Contains(MssqlMcpOptions.EnvConnectionString, CliDispatch.UsageText);
        Assert.Contains(MssqlMcpOptions.EnvAccessMode, CliDispatch.UsageText);
        Assert.Contains(MssqlMcpOptions.EnvQueryTimeout, CliDispatch.UsageText);
        Assert.Contains(MssqlMcpOptions.EnvLogLevel, CliDispatch.UsageText);
    }

    [Fact]
    public void UsageTextContainsDefaults()
    {
        Assert.Contains("restricted", CliDispatch.UsageText);
        Assert.Contains("30", CliDispatch.UsageText);
        Assert.Contains("info", CliDispatch.UsageText);
    }

    [Fact]
    public void DispatchNullArgsThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => CliDispatch.Dispatch(null!));
    }

    [Fact]
    public void DispatchBareUnknownArgReturnsUnknownArgument()
    {
        CliDispatchResult result = CliDispatch.Dispatch(["upgrade"]);
        CliDispatchResult.UnknownArgument unknown = Assert.IsType<CliDispatchResult.UnknownArgument>(result);
        Assert.Equal("upgrade", unknown.Argument);
    }

    [Fact]
    public void DispatchUnknownFlagReturnsUnknownArgument()
    {
        CliDispatchResult result = CliDispatch.Dispatch(["--bogus"]);
        CliDispatchResult.UnknownArgument unknown = Assert.IsType<CliDispatchResult.UnknownArgument>(result);
        Assert.Equal("--bogus", unknown.Argument);
    }

    [Fact]
    public void DispatchVersionTakesPrecedenceOverUnknownArg()
    {
        CliDispatchResult result = CliDispatch.Dispatch(["--version", "upgrade"]);
        Assert.IsType<CliDispatchResult.Version>(result);
    }

    [Fact]
    public void DispatchConnectionStringEqualsUpgradeReturnsRunServer()
    {
        CliDispatchResult result = CliDispatch.Dispatch(["--connection-string=upgrade"]);
        Assert.IsType<CliDispatchResult.RunServer>(result);
    }

    [Fact]
    public void DispatchConnectionStringNoValueLastArgReturnsRunServer()
    {
        CliDispatchResult result = CliDispatch.Dispatch(["--connection-string"]);
        Assert.IsType<CliDispatchResult.RunServer>(result);
    }

    [Fact]
    public void DispatchHelpTakesPrecedenceOverUnknownArg()
    {
        CliDispatchResult result = CliDispatch.Dispatch(["upgrade", "--help"]);
        Assert.IsType<CliDispatchResult.Help>(result);
    }

    [Fact]
    public void DispatchUnknownArgBeforeHelpHelpStillWins()
    {
        CliDispatchResult result = CliDispatch.Dispatch(["--help", "upgrade"]);
        Assert.IsType<CliDispatchResult.Help>(result);
    }

    [Fact]
    public void DispatchUnknownFlagEqualsValueReportsFlagPartOnly()
    {
        CliDispatchResult result = CliDispatch.Dispatch(["--bogus=foo"]);
        CliDispatchResult.UnknownArgument unknown = Assert.IsType<CliDispatchResult.UnknownArgument>(result);
        Assert.Equal("--bogus", unknown.Argument);
    }
}
