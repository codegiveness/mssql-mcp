using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using mssql_mcp.Core;
using mssql_mcp.Core.Configuration;
using mssql_mcp.Core.Logging;
using mssql_mcp.Tools;

// Pre-Parse dispatch: --version / --help / -h handled before any DB or env access (ADR-0031).
// Help takes precedence over version; everything else falls through to RunServer.
CliDispatchResult dispatch = CliDispatch.Dispatch(args);
switch (dispatch)
{
    case CliDispatchResult.Version:
        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0";
        Console.WriteLine("mssql-mcp " + version);
        return 0;
    case CliDispatchResult.Help:
        Console.WriteLine(CliDispatch.UsageText);
        return 0;
    case CliDispatchResult.UnknownArgument unknown:
        Console.Error.WriteLine($"mssql-mcp: unknown argument '{unknown.Argument}'.");
        Console.Error.WriteLine();
        Console.Error.WriteLine(CliDispatch.UsageText);
        return 1;
}

// CRITICAL: stdout is the MCP JSON-RPC transport — all logging MUST go to stderr.
// Libraries write stray text to Console.Out (SqlClient warns there about old TLS versions),
// so it goes to stderr. The stdio transport opens the raw stdout stream and is not affected.
Console.SetOut(Console.Error);

// Configuration is parsed below from CLI args and environment variables; default host
// configuration would only add unused appsettings file watchers and logging providers.
HostApplicationBuilder builder = Host.CreateApplicationBuilder(
    new HostApplicationBuilderSettings { DisableDefaults = true });

// A warning, not an error: a client setup with such a flag has always started.
if (MssqlMcpOptions.FindFlagWithoutValue(args) is { } ignoredFlag)
{
    Console.Error.WriteLine($"[startup] {ignoredFlag} has no value and is ignored.");
}

// Parse options (env + CLI precedence per ADR-0015). Fail fast on invalid config.
MssqlMcpOptions options;
try
{
    options = MssqlMcpOptions.Parse(args, Environment.GetEnvironmentVariables());
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

// Parse log level (CLI > env > default "info"). Fail fast on invalid value per ADR-0015.
// Before --validate, so that a setup which validates can also start.
LogLevel logLevel;
try
{
    logLevel = LogLevelParser.Parse(options.LogLevel);
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

// --validate: pre-flight connection check — open, SELECT 1, close, exit 0/1.
// Does NOT start the MCP stdio server (stdout stays clean for the protocol).
if (options.Validate)
{
    using CancellationTokenSource validateCts = new(TimeSpan.FromMinutes(2));
    (bool ok, string message) = await ConnectionValidator.ValidateAsync(options, validateCts.Token);
    Console.Error.WriteLine(message);
    return ok ? 0 : 1;
}

LoggingSetup.Configure(builder.Logging, logLevel, options.LogFile, options.LogFileMaxBytes, options.LogFileMaxRolls);

builder.Services.AddMssqlMcpServer(options).WithStdioServerTransport();

IHost host;
try
{
    host = builder.Build();
}
catch (InvalidOperationException ex)
{
    // The log file is opened here, when the host creates its logger providers.
    Console.Error.WriteLine(ex.Message);
    return 1;
}

try
{
    await host.RunAsync();
}
catch (Exception ex) when (ex is not OutOfMemoryException)
{
    // RunAsync throws when the transport fails, for example when stdin cannot be read.
    Console.Error.WriteLine("mssql-mcp: the server stopped after an error: " + PasswordObfuscator.Obfuscate(ex.Message));
    return 1;
}
return 0;
